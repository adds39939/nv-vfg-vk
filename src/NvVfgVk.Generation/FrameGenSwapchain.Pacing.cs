using NvVfgVk.Core.Frames;
using NvVfgVk.Core.Settings;
using NvVfgVk.Core.Swapchains;
using NvVfgVk.Cuda;
using NvVfgVk.Platform.Time;
using NvVfgVk.Vfx;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>What frame generation is doing on a swapchain, in a word.</summary>
public enum GenerationPhase
{
    /// <summary>Switched off in the settings: the game's frames are shown alone.</summary>
    Off,

    /// <summary>CUDA, the SDK or VFG is being loaded.</summary>
    Starting,

    /// <summary>On and ready, but no frames are being made just now: the frame rate is not steady yet (the first frames, after a pause).</summary>
    Waiting,

    /// <summary>Frames are being made between the game's.</summary>
    Generating,

    /// <summary>Frames cannot be made: <see cref="GenerationStatus.Problem"/> says why.</summary>
    Unavailable,
}

/// <summary>Why frames cannot be made on a swapchain.</summary>
public enum GenerationProblem
{
    None,

    /// <summary>No CUDA driver, or no CUDA device is the GPU the game draws on.</summary>
    NoCuda,

    /// <summary>NVIDIA's VFX SDK was not found, or could not be loaded.</summary>
    NoSdk,

    /// <summary>VFG could not be loaded for the swapchain, or failed while it ran.</summary>
    VfgFailed,

    /// <summary>Something else of the set-up failed (the shared memory, CUDA while frames were being made).</summary>
    SetupFailed,

    /// <summary>The game's frames come faster than VFG can make the frames between them at this quality and multiplier.</summary>
    TooFast,
}

/// <summary>What a frame-generation swapchain is doing, for the menu and <c>nvvfg ctl</c>.</summary>
/// <param name="Phase">What it is doing.</param>
/// <param name="Problem">Why it cannot make frames, when <see cref="Phase"/> is <see cref="GenerationPhase.Unavailable"/>.</param>
/// <param name="Detail">More about a problem: the error, in words; or null.</param>
/// <param name="Multiplier">The multiplier asked for.</param>
/// <param name="GameFps">The game's frames presented in the last second.</param>
/// <param name="OutputFps">Frames shown on the real swapchain in the last second.</param>
/// <param name="GenerationMs">GPU time VFG takes for one frame, on average lately; 0 before it has run.</param>
/// <param name="Generated">Frames VFG made and that were shown, since the swapchain was made.</param>
/// <param name="Skipped">Frames made that were not shown: late, or skipped to catch up with the game.</param>
/// <param name="RefreshMs">The display's refresh duration as the real swapchain tells it (<c>VK_EXT_present_timing</c>); 0 while not known, or without it.</param>
/// <param name="Shortfall">While <see cref="Problem"/> is <see cref="GenerationProblem.TooFast"/>: by how much VFG is too slow, and what a lower quality would reach.</param>
public readonly record struct GenerationStatus(
    GenerationPhase Phase,
    GenerationProblem Problem,
    string? Detail,
    int Multiplier,
    double GameFps,
    double OutputFps,
    double GenerationMs,
    long Generated,
    long Skipped,
    double RefreshMs = 0,
    VfgShortfall? Shortfall = null)
{
    /// <summary>Frames are being made between the game's.</summary>
    public bool Generating => Phase == GenerationPhase.Generating;

    /// <summary>In words: "generating 2x", "off", "loading", "waiting for a steady frame rate", or why frames are not made.</summary>
    public string State => Phase switch
    {
        GenerationPhase.Off => "off",
        GenerationPhase.Starting => "loading",
        GenerationPhase.Waiting => "waiting for a steady frame rate",
        GenerationPhase.Generating => $"generating {Multiplier}x",
        _ => Detail ?? Problem.ToString(),
    };
}

/// <summary>The pacing thread, and the set-up that brings CUDA, the SDK and VFG in.</summary>
public sealed unsafe partial class FrameGenSwapchain
{
    /// <summary>The SDK's libraries are loaded once per process, by whichever swapchain gets there first.</summary>
    private static readonly Lock SdkGate = new();

    private readonly RateMeter _shows = new();
    private readonly RateMeter _gameFrames = new();
    private GenerationStatus _published = new(GenerationPhase.Starting, GenerationProblem.None, null, 2, 0, 0, 0, 0, 0);
    private long _generatedShown;
    private long _generatedSkipped;

    /// <summary>What the swapchain is doing now.</summary>
    public GenerationStatus Generation
    {
        get
        {
            lock (_gate)
            {
                var now = Monotonic.NowNs;
                return _published with { GameFps = _gameFrames.PerSecond(now), OutputFps = _shows.PerSecond(now) };
            }
        }
    }

    private void Start()
    {
        _pacer = new Thread(Pace) { IsBackground = true, Name = "nvvfg-pacer" };
        _pacer.Start();
        _setUp = Task.Factory.StartNew(SetUp, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// On a thread of its own, once: CUDA for this GPU, NVIDIA's VFX SDK, the shared buffers and timelines in CUDA, and
    /// the VFG host. Until it is done the game's frames are shown alone; if it fails they always are, and the menu says
    /// why.
    /// </summary>
    private void SetUp()
    {
        try
        {
            if (!_device.TryGetCuda(out var cuda, out var reason) || cuda is null)
            {
                Fail(GenerationProblem.NoCuda, reason ?? "CUDA is not available");
                return;
            }

            lock (SdkGate)
            {
                var loaded = VfxSdk.IsLoaded
                    || (_settings.Sdk is { } location ? VfxSdk.TryLoad(location, out reason) : VfxSdk.TryLoad(out reason));
                if (!loaded)
                {
                    Fail(GenerationProblem.NoSdk, $"NVIDIA's VFX SDK could not be loaded: {reason}");
                    return;
                }
            }

            cuda.EnsureCurrent();
            foreach (var buffer in _inputs)
            {
                buffer.ImportInto(cuda);
            }

            foreach (var set in _outputs)
            {
                foreach (var buffer in set)
                {
                    buffer.ImportInto(cuda);
                }
            }

            _input!.ImportInto(cuda);
            _consumed!.ImportInto(cuda);
            _generated!.ImportInto(cuda);
            var host = VfgHost.Create(cuda, Width, Height, Encoding, _settings.Log);
            if (_stopping)
            {
                host.Dispose();
                return;
            }

            Volatile.Write(ref _vfg, host);
            var converted = Encoding.Half == HalfEncoding.None ? "" : $", VFG given it as {Encoding.Vfg} ({Encoding.Half})";
            _settings.Log?.Invoke($"frame generation set up for {Width}x{Height} {Format} in {ColorSpace}{converted}, the real swapchain {PresentMode} with {_realImages.Length} images");
        }
#pragma warning disable CA1031 // Whatever went wrong, the game's frames go on being shown; the reason is reported.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Fail(GenerationProblem.SetupFailed, $"frame generation could not be set up: {e.Message}");
        }
    }

    private void Fail(GenerationProblem problem, string reason)
    {
        _setUpProblem = problem;
        _setUpFailure = reason;
        _settings.Log?.Invoke(reason);
    }

    /// <summary>
    /// The pacing thread. For each frame the game presents: its frames between are shown at even steps over the game's
    /// frame time, then it. A frame is prepared (its copy waited for, VFG's frames enqueued) as soon as its copy is
    /// done, even while the frame before is still being shown: VFG works while the frames before are on screen, so
    /// the frames it makes are ready when their turn comes, even when VFG takes longer for one than a step.
    /// </summary>
    private void Pace()
    {
        var pacing = new PacingState();
        try
        {
            while (true)
            {
                // The frame prepared while the one before was shown was taken then.
                if (pacing.Next is { } next)
                {
                    pacing.Next = null;
                    Show(pacing, next);
                    continue;
                }

                PendingFrame frame;
                int backlog;
                lock (_gate)
                {
                    while (_pending.Count == 0 && !_stopping)
                    {
                        Monitor.Wait(_gate, 100);
                    }

                    if (_stopping)
                    {
                        break;
                    }

                    frame = Take();
                    backlog = _pending.Count;
                }

                Show(pacing, Prepare(pacing, frame, backlog, 0));
            }
        }
#pragma warning disable CA1031 // The pacing thread must not take the game down; the swapchain reports itself lost.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _settings.Log?.Invoke($"the pacing thread stopped: {e}");
            lock (_gate)
            {
                if (_status >= 0)
                {
                    _status = VkResult.ErrorSurfaceLostKHR;
                }

                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// A frame's copy is done (at <paramref name="knownReadyNs"/>, or waited for here): its image is free again, and
    /// the frames between it and the one before are enqueued on VFG when they are to be made. Decides when everything
    /// is shown.
    /// </summary>
    private Prepared Prepare(PacingState pacing, PendingFrame frame, int backlog, long knownReadyNs)
    {
        var copied = knownReadyNs > 0 || _input!.Wait(frame.InputValue, CopyTimeoutNs);
        var readyNs = knownReadyNs > 0 ? knownReadyNs : Monotonic.NowNs;
        FreeProxy(frame.Proxy);
        var options = _settings.Options();
        var multiplier = options.ClampedMultiplier;
        if (!copied)
        {
            ReleaseInput(frame.Input);
            return new Prepared(frame, false, readyNs, 0, multiplier, 0, 0, 0, 0, GenerationPhase.Waiting, GenerationProblem.None, "the game's frame did not finish drawing");
        }

        var steady = pacing.Interval.Observe(frame.PresentNs);
        pacing.Own.Observe(frame.PresentNs - frame.HeldNs, steady);
        var vfg = Volatile.Read(ref _vfg);

        // Where the display's refresh is known, the game's frames are spaced by its own frame time (what it takes
        // without being held at acquire), or by multiplier refreshes, whichever is longer: the throttle at acquire
        // holds a faster game to that, as each frame's frames take that long to show. (Its presents, held, come as far
        // apart as its frames are shown, whatever that is: spaced by those, the spacing would keep itself.) Otherwise
        // they are spaced as the game presents them.
        var gameNs = pacing.Interval.MedianNs;
        var periodNs = _refreshNs;
        var anchored = gameNs > 0 && periodNs > 0;
        if (anchored)
        {
            gameNs = Math.Max(pacing.Own.MedianNs, multiplier * periodNs);
        }

        var previous = pacing.LastInput;
        var previousValue = pacing.LastInputValue;
        pacing.LastInput = frame.Input;
        pacing.LastInputValue = frame.InputValue;
        var made = 0;
        var phase = GenerationPhase.Generating;
        var problem = GenerationProblem.None;
        string? detail = null;
        VfgShortfall? shortfall = null;
        var neededNs = (multiplier - 1) * Math.Max(pacing.GenerationNs, 500_000L);
        var budgetNs = gameNs * 9 / 10;
        if (!options.Enabled)
        {
            phase = GenerationPhase.Off;
        }
        else if (_setUpFailure is { } failure)
        {
            (phase, problem, detail) = (GenerationPhase.Unavailable, _setUpProblem, failure);
        }
        else if (vfg is null)
        {
            phase = GenerationPhase.Starting;
        }
        else if (!vfg.TryPrepare(options.Mode, options.ShotChangeDetection, readyNs))
        {
            (phase, problem, detail) = vfg.Failure is { } why ? (GenerationPhase.Unavailable, GenerationProblem.VfgFailed, why) : (GenerationPhase.Starting, GenerationProblem.None, null);
        }
        else if (previous < 0 || !steady || gameNs == 0)
        {
            phase = GenerationPhase.Waiting;
        }
        else if (neededNs > budgetNs)
        {
            // Too fast, as last measured. Tried again now and then, still said to be too fast meanwhile: VFG takes
            // less once the game is held to the display's pace and draws less, which it is only while frames are made.
            (phase, problem, detail) = (GenerationPhase.Unavailable, GenerationProblem.TooFast, TooFastDetail);
            shortfall = VfgShortfall.Of((VfgQuality)(int)options.Mode, multiplier, neededNs / 1e6, budgetNs / 1e6, multiplier * 1e9 / gameNs);
            if (readyNs - pacing.TooFastTriedNs >= TooFastRetryNs)
            {
                pacing.TooFastTriedNs = readyNs;
                pacing.Remeasure = true;
                made = backlog > 0 ? 0 : multiplier - 1;
            }
        }
        else
        {
            made = backlog > 0 ? 0 : multiplier - 1;
        }

        // Another instance (another quality) takes another time: what was measured before is forgotten. The instance
        // before was destroyed, which synchronised the context, so every time left in the ring is its own.
        if (vfg is not null && vfg.Instance != pacing.TimedInstance)
        {
            pacing.TimedInstance = vfg.Instance;
            pacing.GenerationNs = 0;
            pacing.SpanFrames.Clear();
            while (vfg.TryReadGpuTime(out _))
            {
            }
        }

        // VFG makes the frames between the one before and this one, enqueued at once into the set of outputs the last
        // frames made are not in; frame j is done when the generated timeline reaches firstValue + j.
        var firstValue = _generatedValue + 1;
        var set = pacing.Set;
        if (made > 0)
        {
            Span<float> timesteps = stackalloc float[GenerationOptions.MaxMultiplier - 1];
            for (var j = 0; j < made; j++)
            {
                timesteps[j] = (j + 1) / (float)multiplier;
            }

            _generatedValue += (ulong)made;
            lock (_gate)
            {
                _inputGeneratedRead[previous] = _generatedValue;
                _inputGeneratedRead[frame.Input] = _generatedValue;
            }

            try
            {
                if (vfg!.Enqueue(_inputs[previous], previousValue, _inputs[frame.Input], _outputs[set].AsSpan(0, made), timesteps[..made], _input!, frame.InputValue, _consumed!, _outputSetConsumed[set], _generated!, firstValue))
                {
                    pacing.SpanFrames.Enqueue(made);
                }
                else
                {
                    made = 0;
                }
            }
            catch (CudaException e)
            {
                Fail(GenerationProblem.SetupFailed, $"CUDA failed and frame generation is off on this swapchain: {e.Message}");
                made = 0;
            }

            pacing.Set ^= 1;
        }

        // Spaced evenly over the game's frame time, from when the first frame made should be ready. Should VFG take
        // longer for a frame than a step, the start is late enough for the last one to be ready in time.
        var stepNs = gameNs / multiplier;
        var delayNs = 0L;
        if (made > 0)
        {
            var slipNs = (made - 1) * Math.Max(0, pacing.GenerationNs - stepNs);
            delayNs = Math.Clamp(((pacing.GenerationNs + slipNs) * 5 / 4) + 500_000L, 1_000_000L, 25_000_000L);
        }

        // Not before a step after the game's frame before is due: a game whose frames come faster than they are shown
        // has them shown evenly, its frames multiplier steps apart, and is held to that by the throttle at acquire.
        var startNs = readyNs + delayNs;
        if (made > 0 && anchored && pacing.RealDueNs > 0)
        {
            startNs = Math.Max(startNs, pacing.RealDueNs + stepNs);
        }

        return new Prepared(frame, true, readyNs, made, multiplier, firstValue, set, startNs, stepNs, phase, problem, detail, shortfall);
    }

    /// <summary>Shows a prepared frame's frames between, then the frame; prepares the next frame meanwhile when its copy is done.</summary>
    private void Show(PacingState pacing, Prepared p)
    {
        if (!p.Copied)
        {
            Publish(p, pacing);
            return;
        }

        var realDueNs = p.StartNs + (p.Made * p.StepNs);
        pacing.RealDueNs = realDueNs;
        var shown = 0;
        for (var j = 0; j < p.Made; j++)
        {
            WaitShowing(pacing, p, p.StartNs + (j * p.StepNs));

            // Behind (the display held a present back, or the game stalled the GPU): what is left is skipped.
            if (j > 0 && Monotonic.NowNs > realDueNs)
            {
                break;
            }

            // A frame made late is still shown, up to when the game's own frame is due; later, it is skipped.
            var value = p.FirstValue + (ulong)j;
            if (!_generated!.Wait(value, Math.Max(realDueNs - Monotonic.NowNs, 2_000_000L)))
            {
                break;
            }

            // Under FIFO a full queue frees an image at the display's next refresh: waited for, up to the real frame's turn.
            if (ShowBuffer(_outputs[p.Set][j], Math.Max(p.StepNs, realDueNs - Monotonic.NowNs), _generated, value, out var consumed))
            {
                _outputSetConsumed[p.Set] = consumed;
                NoteShow();
                shown++;
            }
        }

        if (p.Made > 0)
        {
            _generatedShown += shown;
            _generatedSkipped += p.Made - shown;
        }

        ReadGpuTimes(pacing);
        WaitShowing(pacing, p, realDueNs);
        if (ShowBuffer(_inputs[p.Frame.Input], RealAcquireTimeoutNs, _input!, p.Frame.InputValue, out var realConsumed))
        {
            NoteShow();
            lock (_gate)
            {
                _inputConsumedRead[p.Frame.Input] = realConsumed;
            }
        }

        lock (_gate)
        {
            if (p.Frame.PresentId > _presentedId)
            {
                _presentedId = p.Frame.PresentId;
            }

            // The frame before is no longer read: not by the frames made before this one (VFG's reads of it are
            // guarded by the generated timeline), not by a show.
            if (pacing.HeldInput >= 0)
            {
                _inputHolds[pacing.HeldInput]--;
            }

            Monitor.PulseAll(_gate);
        }

        pacing.HeldInput = p.Frame.Input;
        Publish(p, pacing);
    }

    /// <summary>
    /// Until <paramref name="deadlineNs"/>: meanwhile, the moment the copy of the frame after <paramref name="p"/> is
    /// done (values rise by one a frame), that frame is prepared, so VFG makes its frames while these are shown.
    /// </summary>
    private void WaitShowing(PacingState pacing, Prepared p, long deadlineNs)
    {
        const long Spin = 300_000;
        while (pacing.Next is null && !_stopping)
        {
            var remaining = deadlineNs - Monotonic.NowNs - Spin;
            if (remaining <= 0 || !_input!.Wait(p.Frame.InputValue + 1, remaining))
            {
                break;
            }

            var readyNs = Monotonic.NowNs;
            PendingFrame next = default;
            var backlog = -1;

            // The copy can be done before the present that submitted it has queued the frame: a moment more.
            for (var tries = 0; tries < 200 && backlog < 0; tries++)
            {
                lock (_gate)
                {
                    if (_pending.Count > 0)
                    {
                        next = _pending.Peek();
                        backlog = _pending.Count - 1;
                    }
                }

                if (backlog < 0)
                {
                    Thread.Sleep(0);
                }
            }

            if (backlog < 0 || next.InputValue != p.Frame.InputValue + 1)
            {
                break;
            }

            // Taken now, not once these are shown: the game draws its next frame meanwhile, which it could not do in
            // the time left otherwise, and is still no more than a frame ahead of the one shown.
            lock (_gate)
            {
                if (_pending.Count == 0 || _pending.Peek().InputValue != next.InputValue)
                {
                    break;
                }

                Take();
            }

            pacing.Next = Prepare(pacing, next, backlog, readyNs);
        }

        pacing.Waiter.WaitUntil(deadlineNs);
    }

    /// <summary>Takes the game's oldest frame from the queue, which lets the game acquire again (under <see cref="_gate"/>).</summary>
    private PendingFrame Take()
    {
        var frame = _pending.Dequeue();
        _gameFrames.Note(frame.PresentNs);
        Monitor.PulseAll(_gate);
        return frame;
    }

    private void ReadGpuTimes(PacingState pacing)
    {
        var vfg = Volatile.Read(ref _vfg);
        while (vfg is not null && pacing.SpanFrames.Count > 0 && vfg.TryReadGpuTime(out var ns))
        {
            var perFrame = ns / pacing.SpanFrames.Dequeue();
            pacing.GenerationNs = pacing.GenerationNs == 0 || pacing.Remeasure ? perFrame : ((pacing.GenerationNs * 7) + perFrame) / 8;
            pacing.Remeasure = false;
        }
    }

    private void FreeProxy(int proxy)
    {
        lock (_gate)
        {
            if (_proxyState[proxy] == ProxyState.Presented)
            {
                _proxyState[proxy] = ProxyState.Free;
                _freeProxies.Enqueue(proxy);
            }

            Monitor.PulseAll(_gate);
        }
    }

    private void ReleaseInput(int input)
    {
        lock (_gate)
        {
            _inputHolds[input]--;
        }
    }

    private void NoteShow()
    {
        var now = Monotonic.NowNs;
        lock (_gate)
        {
            _shows.Note(now);
        }
    }

    private void Publish(Prepared p, PacingState pacing)
    {
        var generationNs = pacing.GenerationNs;
        lock (_gate)
        {
            _published = new GenerationStatus(p.Phase, p.Problem, p.Detail, p.Multiplier, 0, 0, generationNs / 1e6, _generatedShown, _generatedSkipped, _refreshNs / 1e6, p.Shortfall);
        }
    }

    /// <summary>What the pacing thread keeps from frame to frame.</summary>
    private sealed class PacingState
    {
        /// <summary>When frames were last made while the game's came too fast for VFG, to measure it again.</summary>
        public long TooFastTriedNs { get; set; }

        /// <summary>The next time measured replaces the one kept, which was measured before.</summary>
        public bool Remeasure { get; set; }

        /// <summary>When the game's frame being shown, or shown last, is due: the frames of the next start a step later at the soonest.</summary>
        public long RealDueNs { get; set; }

        /// <summary>The game's own frame time: its presents' intervals less the time it was held at acquire.</summary>
        public OwnFrameTime Own { get; } = new();

        public FrameInterval Interval { get; } = new();

        public DeadlineWaiter Waiter { get; } = DeadlineWaiter.Sleep;

        /// <summary>The frames each enqueued generation made, oldest first, for the GPU times read back.</summary>
        public Queue<int> SpanFrames { get; } = new();

        /// <summary>The next frame, prepared while this one was shown.</summary>
        public Prepared? Next { get; set; }

        /// <summary>The input buffer of the frame prepared last: the frame before, for the next frame's generation.</summary>
        public int LastInput { get; set; } = -1;

        /// <summary>The input value of that frame: which of the frames the buffer has held it is.</summary>
        public ulong LastInputValue { get; set; }

        /// <summary>The input buffer of the frame shown last, held until the frame after is shown.</summary>
        public int HeldInput { get; set; } = -1;

        /// <summary>The set of outputs the next generation writes.</summary>
        public int Set { get; set; }

        /// <summary>GPU time of one frame made, averaged; 0 until measured for the instance loaded.</summary>
        public long GenerationNs { get; set; }

        public int TimedInstance { get; set; }
    }

    /// <summary>A frame ready to be shown: copied, its frames between enqueued, and when each is due.</summary>
    private sealed record Prepared(PendingFrame Frame, bool Copied, long ReadyNs, int Made, int Multiplier, ulong FirstValue, int Set, long StartNs, long StepNs, GenerationPhase Phase, GenerationProblem Problem, string? Detail, VfgShortfall? Shortfall = null);

    /// <summary>The detail of <see cref="GenerationProblem.TooFast"/>, for the log and where the figures are not shown.</summary>
    private const string TooFastDetail = "the game's frames come faster than VFG can make the frames between them";
}
