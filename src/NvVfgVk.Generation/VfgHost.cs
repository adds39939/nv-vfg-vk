using NvVfgVk.Core.Frames;
using NvVfgVk.Cuda;
using NvVfgVk.Cuda.Kernels;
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
    private readonly HalfStage? _half;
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

    private VfgHost(CudaContext cuda, CudaStream stream, CudaSpanTimerRing timer, int width, int height, PixelFormat format, HalfStage? half, Action<string>? log)
    {
        _cuda = cuda;
        _stream = stream;
        _timer = timer;
        _width = width;
        _height = height;
        _format = format;
        _half = half;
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

    /// <summary>
    /// A host for frames of <paramref name="format"/>: for half floats, with what turns them into the ten bits VFG is
    /// given and its frames back.
    /// </summary>
    public static VfgHost Create(CudaContext cuda, int width, int height, GenerationFormat format, Action<string>? log)
    {
        ArgumentNullException.ThrowIfNull(cuda);
        cuda.EnsureCurrent();
        var stream = CudaStream.Create(cuda, CudaStreamPriority.High);
        CudaSpanTimerRing? timer = null;
        HalfStage? half = null;
        try
        {
            timer = CudaSpanTimerRing.Create(cuda, 32);
            half = format.Half == HalfEncoding.None ? null : HalfStage.Create(cuda, stream, width, height, format.Half);
            return new VfgHost(cuda, stream, timer, width, height, format.Vfg, half, log);
        }
        catch
        {
            half?.Dispose();
            timer?.Dispose();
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
    /// Enqueues the frames between <paramref name="previous"/> (which held the frame of input value
    /// <paramref name="previousValue"/>) and <paramref name="current"/> at
    /// <paramref name="timesteps"/> into <paramref name="outputs"/>, after the stream has waited for
    /// <paramref name="input"/> to reach <paramref name="inputValue"/> (the current frame is copied) and
    /// <paramref name="consumed"/> to reach <paramref name="outputsFreeValue"/> (the outputs' last frames are shown).
    /// Output <c>i</c> is done when <paramref name="generated"/> reaches <paramref name="firstGeneratedValue"/> + i, so
    /// each can be shown as soon as it is made. Returns false, having marked the instance faulted, when the SDK
    /// refused: nothing more is run on it, and the last value is still signalled.
    /// </summary>
    public bool Enqueue(
        InteropBuffer previous,
        ulong previousValue,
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
            if (_half is { } half)
            {
                // Half floats: VFG is given both frames in ten bits, and each frame it makes is turned back into the
                // output buffer before it is said to be done. The GPU time measured includes the turning.
                effect.Bind(VfgEffect.Previous, half.Given(_stream, previous, previousValue, -1, out var slot));
                effect.Bind(VfgEffect.Current, half.Given(_stream, current, inputValue, slot, out _));
            }
            else
            {
                effect.Bind(VfgEffect.Previous, previous.Frame);
                effect.Bind(VfgEffect.Current, current.Frame);
            }

            for (var i = 0; i < outputs.Length; i++)
            {
                effect.Bind(VfgEffect.Output, _half is null ? outputs[i].Frame : _half.Made);
                effect.Run(timesteps[i], shotChange: false);
                _half?.Return(_stream, outputs[i]);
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
        _half?.Dispose();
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

    /// <summary>
    /// What VFG needs for a swapchain of half floats, all enqueued on its stream: the kernels, the conversion's tables
    /// on the GPU, two frames of ten bits for the frames it is given, and one for the frame it is making, which is
    /// turned back into half floats in the output buffer before the next is made. A frame given is turned into ten bits
    /// once: the frame before is nearly always the one given as the current frame the time before.
    /// </summary>
    private sealed unsafe class HalfStage : IDisposable
    {
        private readonly ImageKernels _kernels;
        private readonly CudaDeviceBuffer _tables;
        private readonly HalfMatrix _toVfg;
        private readonly HalfMatrix _fromVfg;
        private readonly CudaDeviceBuffer[] _given;
        private readonly InteropBuffer?[] _givenFrom = new InteropBuffer?[2];
        private readonly ulong[] _givenValue = new ulong[2];
        private readonly CudaDeviceBuffer _made;

        private HalfStage(ImageKernels kernels, CudaDeviceBuffer tables, HalfConversion conversion, CudaDeviceBuffer[] given, CudaDeviceBuffer made)
        {
            _kernels = kernels;
            _tables = tables;
            _toVfg = HalfMatrix.Of(conversion.ToVfg);
            _fromVfg = HalfMatrix.Of(conversion.FromVfg);
            _given = given;
            _made = made;
        }

        /// <summary>The frame VFG writes the frame it makes into.</summary>
        public GpuFrame Made => _made.AsFrame();

        private ulong Thresholds => _tables.Address;

        private ulong Values => _tables.Address + (HalfConversion.Codes * sizeof(long));

        public static HalfStage Create(CudaContext cuda, CudaStream stream, int width, int height, HalfEncoding encoding)
        {
            var conversion = HalfConversion.For(encoding);
            var made = new List<IDisposable>();
            try
            {
                var kernels = ImageKernels.Load(cuda);
                made.Add(kernels);
                var tables = CudaDeviceBuffer.Allocate(cuda, 2L * HalfConversion.Codes * sizeof(long));
                made.Add(tables);
                fixed (long* thresholds = conversion.Thresholds)
                fixed (long* values = conversion.Values)
                {
                    stream.CopyFromHostAsync(tables.Address, thresholds, HalfConversion.Codes * sizeof(long));
                    stream.CopyFromHostAsync(tables.Address + (HalfConversion.Codes * sizeof(long)), values, HalfConversion.Codes * sizeof(long));
                    stream.Synchronize();
                }

                var given = new CudaDeviceBuffer[2];
                for (var i = 0; i < given.Length; i++)
                {
                    given[i] = CudaDeviceBuffer.AllocateImage(cuda, width, height, PixelFormat.Rgb10A2);
                    made.Add(given[i]);
                }

                var output = CudaDeviceBuffer.AllocateImage(cuda, width, height, PixelFormat.Rgb10A2);
                return new HalfStage(kernels, tables, conversion, given, output);
            }
            catch
            {
                foreach (var item in made)
                {
                    item.Dispose();
                }

                throw;
            }
        }

        /// <summary>
        /// The frame <paramref name="buffer"/> holds (input value <paramref name="value"/>) in ten bits: turned now, into
        /// the slot that is not <paramref name="avoid"/>, unless one holds it already. <paramref name="slot"/> says which.
        /// </summary>
        public GpuFrame Given(CudaStream stream, InteropBuffer buffer, ulong value, int avoid, out int slot)
        {
            for (var i = 0; i < _given.Length; i++)
            {
                if (value != 0 && _givenValue[i] == value && ReferenceEquals(_givenFrom[i], buffer))
                {
                    slot = i;
                    return _given[i].AsFrame();
                }
            }

            slot = avoid == 0 ? 1 : 0;
            var frame = _given[slot].AsFrame();
            _kernels.EnqueueHalfToRgb10A2(stream, buffer.CudaAddress, buffer.PitchBytes, frame, _toVfg, Thresholds);
            _givenFrom[slot] = buffer;
            _givenValue[slot] = value;
            return frame;
        }

        /// <summary>The frame VFG made, back into half floats in <paramref name="output"/>.</summary>
        public void Return(CudaStream stream, InteropBuffer output) =>
            _kernels.EnqueueRgb10A2ToHalf(stream, _made.AsFrame(), output.CudaAddress, output.PitchBytes, _fromVfg, Values);

        /// <summary>Frees everything. Nothing enqueued may still be running.</summary>
        public void Dispose()
        {
            _made.Dispose();
            foreach (var buffer in _given)
            {
                buffer.Dispose();
            }

            _tables.Dispose();
            _kernels.Dispose();
        }
    }
}
