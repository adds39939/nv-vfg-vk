using NvVfgVk.Core.Frames;
using NvVfgVk.Cuda;
using NvVfgVk.Vfx;

namespace NvVfgVk.Generation;

/// <summary>
/// VFG for one swapchain: one effect instance on one CUDA stream, loaded for the swapchain's size and format and the
/// quality asked for. Loading (and the destruction of the instance before it) synchronises the whole CUDA context and
/// takes from tens of milliseconds to seconds, so it runs on a thread of its own; meanwhile <see cref="TryPrepare"/>
/// says "not ready" and the pacing thread calls nothing in CUDA, showing the game's frames alone. Everything else is
/// called on the pacing thread only.
/// </summary>
internal sealed class VfgHost : IDisposable
{
    private readonly CudaContext _cuda;
    private readonly CudaStream _stream;
    private readonly CudaSpanTimerRing _timer;
    private readonly int _width;
    private readonly int _height;
    private readonly PixelFormat _format;
    private readonly Action<string>? _log;
    private VfgEffect? _effect;
    private bool _effectShotChange;
    private Task<VfgEffect>? _loading;
    private VfgInstanceKey _loadingKey;
    private bool _loadingShotChange;
    private long _loadStartedNs;
    private VfgInstanceKey _failedKey;
    private bool _failedShotChange;
    private string? _failure;

    private VfgHost(CudaContext cuda, CudaStream stream, CudaSpanTimerRing timer, int width, int height, PixelFormat format, Action<string>? log)
    {
        _cuda = cuda;
        _stream = stream;
        _timer = timer;
        _width = width;
        _height = height;
        _format = format;
        _log = log;
    }

    /// <summary>The stream every run is enqueued on.</summary>
    public CudaStream Stream => _stream;

    /// <summary>What VFG is doing, for the menu: null when an instance is loaded and running.</summary>
    public string? State { get; private set; } = "starting";

    /// <summary>Counts the instances that have become the one run: GPU times measured before the last change are another's.</summary>
    public int Instance { get; private set; }

    /// <summary>Why VFG cannot be used with what is asked; null when it can, or is loading.</summary>
    public string? Failure => _failure;

    public static VfgHost Create(CudaContext cuda, int width, int height, PixelFormat format, Action<string>? log)
    {
        ArgumentNullException.ThrowIfNull(cuda);
        cuda.EnsureCurrent();
        var stream = CudaStream.Create(cuda, CudaStreamPriority.High);
        try
        {
            return new VfgHost(cuda, stream, CudaSpanTimerRing.Create(cuda, 32), width, height, format, log);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// True when an instance for <paramref name="mode"/> and <paramref name="shotChange"/> is loaded and may be run now.
    /// Otherwise starts loading one (unless one is loading, or loading one failed before) and returns false.
    /// </summary>
    public bool TryPrepare(VfgMode mode, bool shotChange, long nowNs)
    {
        var key = new VfgInstanceKey(_width, _height, _format, mode);
        if (_loading is not null)
        {
            if (!_loading.IsCompleted)
            {
                State = "loading VFG";
                return false;
            }

            FinishLoading(nowNs);
        }

        if (_effect is { IsFaulted: false } effect && effect.Key == key && _effectShotChange == shotChange)
        {
            State = null;
            return true;
        }

        if (_failure is not null && _failedKey == key && _failedShotChange == shotChange)
        {
            State = _failure;
            return false;
        }

        StartLoading(key, shotChange, nowNs);
        State = "loading VFG";
        return false;
    }

    /// <summary>
    /// Enqueues the frames between <paramref name="previous"/> and <paramref name="current"/> at
    /// <paramref name="timesteps"/> into <paramref name="outputs"/>, after the stream has waited for
    /// <paramref name="input"/> to reach <paramref name="inputValue"/> (the current frame is copied) and
    /// <paramref name="consumed"/> to reach <paramref name="outputsFreeValue"/> (the outputs' last frames are shown).
    /// Output <c>i</c> is done when <paramref name="generated"/> reaches <paramref name="firstGeneratedValue"/> + i, so
    /// each can be shown as soon as it is made. Returns false, having marked the instance faulted, when the SDK
    /// refused: nothing more is run on it, and the last value is still signalled.
    /// </summary>
    public bool Enqueue(
        InteropBuffer previous,
        InteropBuffer current,
        ReadOnlySpan<InteropBuffer> outputs,
        ReadOnlySpan<float> timesteps,
        InteropTimeline input,
        ulong inputValue,
        InteropTimeline consumed,
        ulong outputsFreeValue,
        InteropTimeline generated,
        ulong firstGeneratedValue)
    {
        var effect = _effect ?? throw new InvalidOperationException("VFG is not loaded.");
        _cuda.EnsureCurrent();
        input.Cuda.Wait(_stream, inputValue);
        if (outputsFreeValue > 0)
        {
            consumed.Cuda.Wait(_stream, outputsFreeValue);
        }

        var ok = true;
        var lastValue = firstGeneratedValue + (ulong)outputs.Length - 1;
        var signalled = firstGeneratedValue - 1;
        _timer.Begin(_stream);
        try
        {
            effect.Bind(VfgEffect.Previous, previous.Frame);
            effect.Bind(VfgEffect.Current, current.Frame);
            for (var i = 0; i < outputs.Length; i++)
            {
                effect.Bind(VfgEffect.Output, outputs[i].Frame);
                effect.Run(timesteps[i], shotChange: false);
                if (i == outputs.Length - 1)
                {
                    _timer.End(_stream);
                }

                generated.Cuda.Signal(_stream, firstGeneratedValue + (ulong)i);
                signalled = firstGeneratedValue + (ulong)i;
            }
        }
        catch (VfxException e)
        {
            effect.IsFaulted = true;
            ok = false;
            _log?.Invoke($"VFG failed and is not run again on this swapchain: {e.Message}");
        }
        finally
        {
            // Whatever was not made is still said to be done: buffers wait for these values before they are reused.
            if (signalled != lastValue)
            {
                _timer.End(_stream);
                generated.Cuda.Signal(_stream, lastValue);
            }
        }

        return ok;
    }

    /// <summary>The GPU time of one enqueued frame's runs, oldest first; false when none has finished since.</summary>
    public bool TryReadGpuTime(out long nanoseconds) => _timer.TryRead(out nanoseconds);

    /// <summary>Waits for the stream and for any load, then frees the instance and the stream. Synchronises the context.</summary>
    public void Dispose()
    {
        try
        {
            _loading?.Wait(TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
        }

        if (_loading is { IsCompletedSuccessfully: true })
        {
            _loading.Result.Dispose();
        }

        _loading = null;
        try
        {
            _cuda.EnsureCurrent();
            _stream.Synchronize();
        }
        catch (CudaException)
        {
        }

        _effect?.Dispose();
        _effect = null;
        _timer.Dispose();
        _stream.Dispose();
    }

    private void StartLoading(VfgInstanceKey key, bool shotChange, long nowNs)
    {
        // The instance before is destroyed on the loading thread, before the new one is loaded: the pacing thread no
        // longer uses it from here on, and two instances of VFG need not fit in memory at once.
        var before = _effect;
        _effect = null;
        _failure = null;
        _loadingKey = key;
        _loadingShotChange = shotChange;
        _loadStartedNs = nowNs;
        var stream = _stream;
        _loading = Task.Factory.StartNew(
            () =>
            {
                before?.Dispose();
                var effect = VfgEffect.Create(stream, key, shotChange);
                try
                {
                    effect.Load();
                    return effect;
                }
                catch
                {
                    effect.Dispose();
                    throw;
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void FinishLoading(long nowNs)
    {
        var loading = _loading!;
        _loading = null;
        var ms = (nowNs - _loadStartedNs) / 1e6;
        if (loading.IsCompletedSuccessfully)
        {
            _effect = loading.Result;
            _effectShotChange = _loadingShotChange;
            Instance++;
            _log?.Invoke($"VFG loaded for {_loadingKey}, shot-change detection {(_loadingShotChange ? "on" : "off")}, in {ms:F0} ms");
            return;
        }

        var error = loading.Exception?.GetBaseException();
        _failure = $"VFG could not be loaded: {error?.Message ?? "cancelled"}";
        _failedKey = _loadingKey;
        _failedShotChange = _loadingShotChange;
        _log?.Invoke($"{_failure} ({_loadingKey})");
    }
}
