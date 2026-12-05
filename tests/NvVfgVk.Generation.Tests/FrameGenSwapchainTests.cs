using System.Collections.Concurrent;
using System.Diagnostics;
using NvVfgVk.Generation.Tests.Support;
using NvVfgVk.Vfx;
using Vortice.Vulkan;

namespace NvVfgVk.Generation.Tests;

/// <summary>
/// A frame-generation swapchain on a real window, driven the way a game drives one. These need a display, an NVIDIA
/// GPU, CUDA and NVIDIA's VFX SDK with the VFG feature, and skip without them. Run them with the display kept awake
/// (<c>kde-inhibit --power --screenSaver dotnet test ...</c>): a display that sleeps shows nothing, and FIFO then
/// waits.
/// </summary>
public sealed unsafe class FrameGenSwapchainTests : IDisposable
{
    private readonly ConcurrentQueue<string> _log = new();
    private readonly GameRig _rig;
    private readonly TestGame _game;
    private readonly Lock _optionsGate = new();
    private GenerationOptions _options = new(true, 2, VfgMode.Low, false);

    public FrameGenSwapchainTests()
    {
        _rig = GameRig.TryCreate(1280, 720, out var missing) ?? throw SkipException(missing);
        _game = new TestGame(_rig, 4096);
    }

    /// <summary>The settings the swapchain reads for every frame, as the menu would change them.</summary>
    private GenerationOptions Options
    {
        get
        {
            lock (_optionsGate)
            {
                return _options;
            }
        }

        set
        {
            lock (_optionsGate)
            {
                _options = value;
            }
        }
    }

    public void Dispose()
    {
        _game?.Dispose();
        _rig?.Dispose();
    }

    [Fact]
    public void The_window_can_have_one()
    {
        var info = _rig.SwapchainInfo(VkFormat.B8G8R8A8Unorm, VkPresentModeKHR.Fifo);

        Assert.Null(FrameGenSwapchain.Refusal(_rig.Generation, &info));
    }

    [Fact]
    public void A_format_VFG_does_not_take_is_refused()
    {
        var info = _rig.SwapchainInfo(VkFormat.A2R10G10B10UnormPack32, VkPresentModeKHR.Fifo);

        Assert.Contains("VFG does not take", FrameGenSwapchain.Refusal(_rig.Generation, &info));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Frames_are_made_between_the_games(int multiplier)
    {
        Options = Options with { Multiplier = multiplier };
        using var swapchain = Create(VkPresentModeKHR.Fifo);
        WaitUntilGenerating(swapchain);
        var fps = GameRate(multiplier);

        var (run, made, skipped, status) = Measure(swapchain, fps, TimeSpan.FromSeconds(4));

        Assert.True(run.Stopped == VkResult.Success, $"stopped: {run.Stopped}\n{Log()}");
        Assert.Equal($"generating {multiplier}x", status.State);
        var expected = run.Fps * (multiplier - 1);
        Assert.True(made >= expected * 0.85, $"{made:F1} frames/s made, {expected:F1} expected (game {run.Fps:F1} fps, {skipped:F1} skipped/s)\n{status}\n{Log()}");
        Assert.True(skipped <= expected * 0.1, $"{skipped:F1} frames/s skipped of {expected:F1}\n{status}\n{Log()}");
        Assert.True(status.OutputFps >= run.Fps * multiplier * 0.8, $"{status.OutputFps} frames shown in the last second, game {run.Fps:F1} fps\n{status}\n{Log()}");
        AssertValid();
    }

    [Fact]
    public void Frames_that_take_longer_than_a_step_to_make_are_still_shown_in_time()
    {
        // High takes about 6 ms a frame; at 3x a 60 fps game's step is 5.6 ms. VFG makes the next frame's frames while
        // the frames before are shown.
        Options = Options with { Multiplier = 3, Mode = VfgMode.High };
        using var swapchain = Create(VkPresentModeKHR.Fifo);
        WaitUntilGenerating(swapchain);
        var fps = GameRate(3);
        _ = _game.Run(swapchain, TimeSpan.FromSeconds(1), fps);

        var (run, made, skipped, status) = Measure(swapchain, fps, TimeSpan.FromSeconds(4));

        Assert.Equal("generating 3x", status.State);
        Assert.True(made >= run.Fps * 2 * 0.9, $"{made:F1} made/s, game {run.Fps:F1}, {skipped:F1} skipped/s\n{status}\n{Log()}");
        Assert.True(skipped <= run.Fps * 2 * 0.05, $"{skipped:F1} skipped/s of {run.Fps * 2:F1}\n{status}\n{Log()}");
        AssertValid();
    }

    [Fact]
    public void Off_shows_the_games_frames_alone()
    {
        Options = Options with { Enabled = false };
        using var swapchain = Create(VkPresentModeKHR.Fifo);
        _ = _game.Run(swapchain, TimeSpan.FromSeconds(1), 60);

        var (run, made, _, status) = Measure(swapchain, 60, TimeSpan.FromSeconds(3));

        Assert.Equal(VkResult.Success, run.Stopped);
        Assert.Equal("off", status.State);
        Assert.Equal(0, made);
        Assert.InRange(status.OutputFps, run.Fps * 0.8, run.Fps * 1.2);
        AssertValid();
    }

    [Fact]
    public void Settings_are_followed_while_the_game_runs()
    {
        using var swapchain = Create(VkPresentModeKHR.Fifo);
        WaitUntilGenerating(swapchain);
        var fps = GameRate(3);

        Options = Options with { Multiplier = 3 };
        _ = _game.Run(swapchain, TimeSpan.FromSeconds(1), fps);
        var (run, made, _, status) = Measure(swapchain, fps, TimeSpan.FromSeconds(2));
        Assert.Equal("generating 3x", status.State);
        Assert.True(made >= run.Fps * 2 * 0.85, $"{made:F1} made/s at 3x, game {run.Fps:F1}\n{Log()}");

        // Another quality is another VFG instance: loaded while the game's frames are shown alone.
        Options = Options with { Mode = VfgMode.High };
        WaitUntilGenerating(swapchain);
        Assert.Equal("generating 3x", swapchain.Generation.State);

        Options = Options with { Enabled = false };
        _ = _game.Run(swapchain, TimeSpan.FromSeconds(0.5), fps);
        (_, made, _, status) = Measure(swapchain, fps, TimeSpan.FromSeconds(1.5));
        Assert.Equal("off", status.State);
        Assert.Equal(0, made);

        Options = Options with { Enabled = true, Multiplier = 2 };
        _ = _game.Run(swapchain, TimeSpan.FromSeconds(1), fps);
        (run, made, _, status) = Measure(swapchain, fps, TimeSpan.FromSeconds(2));
        Assert.Equal("generating 2x", status.State);
        Assert.True(made >= run.Fps * 0.85, $"{made:F1} made/s at 2x, game {run.Fps:F1}\n{Log()}");
        AssertValid();
    }

    [Fact]
    public void A_game_faster_than_the_display_is_held_to_its_rate_over_the_multiplier()
    {
        using var swapchain = Create(VkPresentModeKHR.Fifo);
        WaitUntilGenerating(swapchain);
        _ = _game.Run(swapchain, TimeSpan.FromSeconds(1), 0);

        var (run, _, _, status) = Measure(swapchain, 0, TimeSpan.FromSeconds(3));

        var refresh = _rig.Window.RefreshRate.Hz;
        Assert.Equal(VkResult.Success, run.Stopped);
        if (_rig.PresentTiming)
        {
            // The display's refresh, as the driver tells it: what the game is held to.
            Assert.InRange(status.RefreshMs, 1000 / refresh * 0.97, 1000 / refresh * 1.03);
        }

        Assert.True(run.Fps <= (refresh / 2) * 1.1, $"the game ran at {run.Fps:F1} fps on a {refresh:F1} Hz display at 2x\n{status}\n{Log()}");
        Assert.True(status.OutputFps >= refresh * 0.8, $"{status.OutputFps} shown in a second on a {refresh:F1} Hz display\n{status}\n{Log()}");
        AssertValid();
    }

    [Fact]
    public void Mailbox_makes_frames_without_waiting_for_the_display()
    {
        using var swapchain = Create(VkPresentModeKHR.Mailbox);
        Assert.Equal(VkPresentModeKHR.Mailbox, swapchain.PresentMode);
        WaitUntilGenerating(swapchain);

        var (run, made, _, status) = Measure(swapchain, 90, TimeSpan.FromSeconds(3));

        Assert.Equal(VkResult.Success, run.Stopped);
        Assert.True(made >= run.Fps * 0.85, $"{made:F1} made/s, game {run.Fps:F1}\n{status}\n{Log()}");
        AssertValid();
    }

    [Fact]
    public void A_new_swapchain_takes_the_real_one_over()
    {
        var old = Create(VkPresentModeKHR.Fifo);
        try
        {
            WaitUntilGenerating(old);

            var real = old.Retire();
            Assert.Equal(VkResult.ErrorOutOfDateKHR, old.Acquire(0, default, default, out _));
            var info = _rig.SwapchainInfo(VkFormat.B8G8R8A8Unorm, VkPresentModeKHR.Fifo, old.Handle);
            using var created = FrameGenSwapchain.Create(_rig.Generation, &info, null, real, Settings(), out var result);
            Assert.True(created is not null, $"{result}\n{Log()}");
            old.Dispose();
            WaitUntilGenerating(created);

            var (run, made, _, _) = Measure(created, 60, TimeSpan.FromSeconds(2));
            Assert.True(made >= run.Fps * 0.85, $"{made:F1} made/s, game {run.Fps:F1}\n{Log()}");
        }
        finally
        {
            old.Dispose();
        }

        AssertValid();
    }

    private static UnreachableException SkipException(string? reason)
    {
        Assert.Skip(reason ?? "no display or GPU");
        return new UnreachableException();
    }

    private FrameGenSettings Settings() => new() { Options = () => Options, Log = _log.Enqueue };

    private FrameGenSwapchain Create(VkPresentModeKHR mode)
    {
        var info = _rig.SwapchainInfo(VkFormat.B8G8R8A8Unorm, mode);
        if (FrameGenSwapchain.Refusal(_rig.Generation, &info) is { } refusal)
        {
            Assert.Skip(refusal);
        }

        var swapchain = FrameGenSwapchain.Create(_rig.Generation, &info, null, default, Settings(), out var result);
        Assert.True(swapchain is not null, $"vkCreateSwapchainKHR: {result}");
        return swapchain;
    }

    /// <summary>
    /// Runs the game until VFG is loaded and making frames, for 30 seconds at most; skips when CUDA or the SDK is
    /// missing, as the hardware tests of the other projects do.
    /// </summary>
    private void WaitUntilGenerating(FrameGenSwapchain swapchain)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30))
        {
            var run = _game.Run(swapchain, TimeSpan.FromMilliseconds(250), 60);
            Assert.True(run.Stopped == VkResult.Success, $"stopped: {run.Stopped}\n{Log()}");
            var status = swapchain.Generation;
            if (status.Phase == GenerationPhase.Generating)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"generating after {Stopwatch.GetElapsedTime(started).TotalSeconds:F2} s");

                // Settled: a second more, so the rate measured next is VFG's own.
                _ = _game.Run(swapchain, TimeSpan.FromSeconds(1), 60);
                return;
            }

            if (status.Problem is GenerationProblem.NoCuda or GenerationProblem.NoSdk)
            {
                Assert.Skip(status.State);
            }

            if (status.Phase == GenerationPhase.Unavailable)
            {
                Assert.Fail($"{status.State}\n{Log()}");
            }
        }

        Assert.Fail($"not generating after 30 s: {swapchain.Generation}\n{Log()}");
    }

    /// <summary>A rate the display can show <paramref name="multiplier"/> times over, with room: 60 at most.</summary>
    private double GameRate(int multiplier) => Math.Min(60, Math.Floor(_rig.Window.RefreshRate.Hz * 0.8 / multiplier));

    /// <summary>Runs the game and returns what it did, and the frames made and skipped per second meanwhile.</summary>
    private (GameRun Run, double Made, double Skipped, GenerationStatus Status) Measure(FrameGenSwapchain swapchain, double fps, TimeSpan duration)
    {
        var before = swapchain.Generation;
        var run = _game.Run(swapchain, duration, fps);
        var after = swapchain.Generation;
        var made = (after.Generated - before.Generated) / run.Seconds;
        var skipped = (after.Skipped - before.Skipped) / run.Seconds;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"game {run.Fps:F1} fps for {run.Seconds:F1} s, {made:F1} made/s, {skipped:F1} skipped/s; {after}; display {_rig.Window.RefreshRate.Hz:F1} Hz, real {swapchain.PresentMode}, validation {(_rig.Validating ? "on" : "off")}");
        return (run, made, skipped, after);
    }

    private void AssertValid()
    {
        TestContext.Current.TestOutputHelper?.WriteLine(Log());
        var messages = _rig.Messages;
        Assert.True(messages.Length == 0, "The validation layer objected:\n" + string.Join("\n", messages.Take(20)));
    }

    private string Log() => string.Join("\n", _log.TakeLast(40));
}
