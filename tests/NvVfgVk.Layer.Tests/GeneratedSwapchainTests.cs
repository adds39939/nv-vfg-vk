using System.Diagnostics;
using System.Globalization;
using NvVfgVk.Tests.Shared;

namespace NvVfgVk.Layer.Tests;

/// <summary>
/// The test host, a stand-in game, run through the real Vulkan loader on a real GPU with the layer on: frames are
/// generated for its swapchain, as the settings say, and the settings change while it runs. These need an NVIDIA GPU,
/// a display, NVIDIA's VFX SDK where the layer finds it (a development checkout's <c>lib/</c>), and the layer, the
/// test host and <c>nvvfg</c> published; where one is missing the test is skipped and says what. The loader finds
/// the layer in a made-up <c>XDG_DATA_HOME</c>: never installed.
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Display")]
public sealed class GeneratedSwapchainTests
{
    /// <summary>Long enough for VFG to load and for most of the run to be generated.</summary>
    private const string Seconds = "8";

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Frames_are_made_between_the_game_s_at_the_multiplier_set(int multiplier)
    {
        var run = Host.Run(["--seconds", Seconds, "--validate"], new() { ["NV_VFG_VK_MULTIPLIER"] = multiplier.ToString(CultureInfo.InvariantCulture) });
        var values = run.Values;
        Generated(values);
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.Equal(multiplier, ProgramResult.Number(values, "multiplier"));

        // Between each two of the game's frames, multiplier - 1 made, for every frame after VFG has loaded; a few are
        // late at the start.
        var frames = ProgramResult.Number(values, "frames");
        var generated = ProgramResult.Number(values, "frames_generated");
        var skipped = ProgramResult.Number(values, "frames_skipped");
        Assert.True(generated >= frames * (multiplier - 1) / 2 && generated <= frames * (multiplier - 1), $"{generated} made for {frames} frames at {multiplier}x\n{run.Log}");
        Assert.True(skipped <= Math.Max(4, generated / 50), $"{skipped} skipped of {generated}\n{run.Log}");

        // Where the device tells the display's refresh, the game, faster than the display, is held to it over the
        // multiplier.
        if (run.Log.Contains("present timing on", StringComparison.Ordinal))
        {
            var refreshUs = ProgramResult.Number(values, "refresh_us");
            Assert.InRange(refreshUs, 2_000, 50_000);
            var fps = frames / double.Parse(values["seconds"], CultureInfo.InvariantCulture);
            Assert.True(fps <= 1e6 / refreshUs / multiplier * 1.1, $"the game ran at {fps:F1} fps with a {refreshUs} us refresh at {multiplier}x\n{run.Log}");
        }
    }

    [Fact]
    public void High_quality_makes_frames_too()
    {
        // A smaller window than the others: High's cost grows with the picture, and at 2x on a 240 Hz display a frame
        // has to be made in less than a refresh.
        var run = Host.Run(["--seconds", Seconds, "--size", "960x540"], new() { ["NV_VFG_VK_QUALITY"] = "high" });
        var values = run.Values;
        var frames = ProgramResult.Number(values, "frames");
        var generated = ProgramResult.Number(values, "frames_generated");
        Assert.True(generated >= frames / 2 && generated <= frames, $"{generated} made for {frames} frames\n{run.Log}");
    }

    [Fact]
    public void Switched_off_the_game_s_frames_are_shown_alone()
    {
        var run = Host.Run(["--seconds", "4", "--validate"], new() { ["NV_VFG_VK_ENABLED"] = "0" });
        var values = run.Values;
        Generated(values);
        Assert.Equal(0, ProgramResult.Number(values, "frames_generated"));
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.Equal("off", values["state"]);
    }

    [Fact]
    public void Without_NV_VFG_VK_the_layer_is_not_loaded()
    {
        var run = Host.Run(["--frames", "60"], layer: false);
        Assert.DoesNotContain("swapchains_generated", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("device 1 created", run.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_swapchain_made_again_without_waiting_keeps_frame_generation()
    {
        var run = Host.Run(["--seconds", "6", "--recreate-every", "90", "--no-idle", "--validate"]);
        var values = run.Values;
        var swapchains = ProgramResult.Number(values, "swapchains");
        Assert.True(swapchains >= 3, $"{swapchains} swapchains\n{run.Log}");
        Assert.Equal(swapchains, ProgramResult.Number(values, "swapchains_generated"));
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.True(ProgramResult.All(run.Log, "frames_generated").Sum() > 0, run.Log);
    }

    [Fact]
    public void A_window_resized_keeps_frame_generation()
    {
        var run = Host.Run(["--seconds", "6", "--resize-every", "120", "--validate"]);
        var values = run.Values;
        Assert.Equal(ProgramResult.Number(values, "swapchains"), ProgramResult.Number(values, "swapchains_generated"));
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
    }

    [Fact]
    public void Two_windows_presented_in_one_call_both_have_frames_made()
    {
        var run = Host.Run(["--seconds", Seconds, "--twin", "--validate"]);
        var values = run.Values;

        // Each window's swapchain has frames made, and so does any the host makes again when the compositor resizes a
        // window.
        var swapchains = ProgramResult.Number(values, "swapchains");
        Assert.True(swapchains >= 2, run.Log);
        Assert.Equal(swapchains, ProgramResult.Number(values, "swapchains_generated"));
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        var made = ProgramResult.All(run.Log, "frames_generated");
        Assert.Equal(swapchains, made.Count);
        Assert.All(made.TakeLast(2), generated => Assert.True(generated > 0, run.Log));
    }

    [Fact]
    public void A_mutable_format_swapchain_as_DXVK_makes_one_has_frames_made()
    {
        var run = Host.Run(["--seconds", Seconds, "--mutable", "--validate"]);
        var values = run.Values;
        Generated(values);
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.True(ProgramResult.Number(values, "frames_generated") > 0, run.Log);
    }

    [Fact]
    public void Ten_bits_of_SDR_have_frames_made_in_the_order_VFG_takes()
    {
        var run = Host.Run(["--seconds", Seconds, "--format", "rgb10", "--validate"], allowCannotRun: true);
        var values = run.Values;
        Generated(values);
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.True(ProgramResult.Number(values, "frames_generated") > 0, run.Log);
    }

    [Fact]
    public void A_format_VFG_does_not_take_is_left_as_the_game_asked_and_says_why()
    {
        var run = Host.Run(["--frames", "120", "--format", "bgr10", "--validate"], allowCannotRun: true);
        var values = run.Values;
        Assert.Equal(0, ProgramResult.Number(values, "swapchains_generated"));
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.Contains("unsupported-format", run.Log, StringComparison.Ordinal);
    }

    /// <summary>
    /// HDR10 pictures, a game's own HDR or nv-hdr-vk's when it is nearer the game, have frames made from them as they
    /// are: VFG makes frames between ten-bit codes, whatever they encode.
    /// </summary>
    [Fact]
    public void HDR10_pictures_have_frames_made()
    {
        var run = Host.Run(["--seconds", Seconds, "--format", "hdr10", "--validate"], allowCannotRun: true);
        var values = run.Values;
        Generated(values);
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.True(ProgramResult.Number(values, "frames_generated") > 0, run.Log);
    }

    /// <summary>
    /// Half floats in scRGB, as a Windows game doing its own HDR presents them, have frames made: VFG is given them as
    /// HDR10, and the frames it makes are turned back into half floats.
    /// </summary>
    [Fact]
    public void ScRGB_pictures_have_frames_made_from_them_as_HDR10()
    {
        var run = Host.Run(["--seconds", Seconds, "--format", "scrgb", "--validate"], allowCannotRun: true);
        var values = run.Values;
        Generated(values);
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.True(ProgramResult.Number(values, "frames_generated") > 0, run.Log);
        Assert.Contains("VFG given it as Rgb10A2 (LinearBt709)", run.Log, StringComparison.Ordinal);
    }

    /// <summary>
    /// HDR that frame generation does not take (HLG) is left as the game made it, and the reason says it is HDR
    /// rather than that the format is not taken: the same format in HDR10 is.
    /// </summary>
    [Fact]
    public void HDR_frame_generation_does_not_take_is_left_as_the_game_made_it_and_the_reason_says_it_is_HDR()
    {
        var run = Host.Run(["--frames", "120", "--format", "hlg", "--validate"], allowCannotRun: true);
        var values = run.Values;
        Assert.Equal(0, ProgramResult.Number(values, "swapchains_generated"));
        Assert.Equal(0, ProgramResult.Number(values, "validation_messages"));
        Assert.Contains("reason=hdr", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("unsupported-format", run.Log, StringComparison.Ordinal);
    }

    /// <summary>The menu is drawn into scRGB pictures, as linear light, and frames are still made with it in them.</summary>
    [Fact]
    public void The_menu_opens_on_scRGB_pictures_that_have_frames_made()
    {
        Artifacts.NeedCli();
        using var host = Host.Start(["--seconds", "30", "--format", "scrgb"], out var environment);
        try
        {
            var pid = host.Id.ToString(CultureInfo.InvariantCulture);
            ProgramResult Try(params string[] arguments) => Artifacts.Run(Artifacts.Cli, ["ctl", "--pid", pid, .. arguments], environment, 20);
            string Until(string what, Func<string, bool> done)
            {
                var started = Stopwatch.GetTimestamp();
                var status = "";
                while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15))
                {
                    Assert.False(host.HasExited, $"the host stopped while waiting for {what}");
                    var asked = Try("status");
                    status = asked.Output + asked.Error;
                    if (asked.ExitCode == 0 && done(status))
                    {
                        return status;
                    }

                    Thread.Sleep(250);
                }

                Assert.Fail($"not {what} after 15 s:\n{status}");
                return status;
            }

            Until("generating", s => s.Contains("vfg=generating", StringComparison.Ordinal));
            var opened = Try("menu", "open");
            Assert.True(opened.ExitCode == 0, opened.Output + opened.Error);
            var drawn = Until("drawing the menu", s => s.Contains("menu=open", StringComparison.Ordinal) && ProgramResult.Values(s).TryGetValue("menu_frames", out var n) && long.Parse(n, CultureInfo.InvariantCulture) > 30);
            Assert.DoesNotContain("menu_problem", drawn, StringComparison.Ordinal);
            Assert.Contains("vfg=generating", drawn, StringComparison.Ordinal);
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
            }

            host.WaitForExit();
        }
    }

    [Fact]
    public void What_nvvfg_ctl_sets_while_the_game_runs_reaches_its_swapchain_and_the_menu_opens_on_it()
    {
        Artifacts.NeedCli();
        using var host = Host.Start(["--seconds", "40"], out var environment);
        try
        {
            var pid = host.Id.ToString(CultureInfo.InvariantCulture);
            ProgramResult Try(params string[] arguments) => Artifacts.Run(Artifacts.Cli, ["ctl", "--pid", pid, .. arguments], environment, 20);

            string Ctl(params string[] arguments)
            {
                var result = Try(arguments);
                Assert.True(result.ExitCode == 0, $"nvvfg ctl {string.Join(' ', arguments)}: {result.ExitCode}\n{result.Output}\n{result.Error}");
                return result.Output;
            }

            string Until(string what, Func<string, bool> done)
            {
                var started = Stopwatch.GetTimestamp();
                var status = "";
                while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15))
                {
                    Assert.False(host.HasExited, $"the host stopped while waiting for {what}");

                    // Until the game has a swapchain it has no socket.
                    var asked = Try("status");
                    status = asked.Output + asked.Error;
                    if (asked.ExitCode == 0 && done(status))
                    {
                        return status;
                    }

                    Thread.Sleep(250);
                }

                Assert.Fail($"not {what} after 15 s:\n{status}");
                return status;
            }

            Until("generating 2x", s => s.Contains("vfg=generating multiplier=2 ", StringComparison.Ordinal));

            Ctl("set", "vfg.multiplier", "3");
            // The rates are counts over the last second: settled once a second has passed at 3x.
            Until("generating 3x, three frames shown for each of the game's", s =>
            {
                if (!s.Contains("vfg=generating multiplier=3 ", StringComparison.Ordinal))
                {
                    return false;
                }

                var rates = ProgramResult.Values(s);
                return double.Parse(rates["output_fps"], CultureInfo.InvariantCulture) > 2.7 * double.Parse(rates["game_fps"], CultureInfo.InvariantCulture);
            });

            // High at 3x makes two frames in three refreshes, which a 240 Hz display leaves too little time for at
            // this size: no frames are made, and the status warns by how much and says what a lower quality reaches.
            Ctl("set", "vfg.quality", "high");
            var slow = ProgramResult.Values(Until("warned that VFG is too slow", s => s.Contains("vfg=waiting ", StringComparison.Ordinal) && ProgramResult.Values(s).GetValueOrDefault("warning") == "too_slow"));
            Assert.True(double.Parse(slow["needed_ms"], CultureInfo.InvariantCulture) > double.Parse(slow["budget_ms"], CultureInfo.InvariantCulture), string.Join(' ', slow));
            Assert.True(double.Parse(slow["target_fps"], CultureInfo.InvariantCulture) > 0, string.Join(' ', slow));

            // Low, which makes them in time.
            Ctl("set", "vfg.quality", "low");
            Until("generating at low quality", s => s.Contains("vfg=generating multiplier=3 ", StringComparison.Ordinal));

            Ctl("set", "vfg.enabled", "false");
            Until("off", s => s.Contains("vfg=off", StringComparison.Ordinal));
            Ctl("set", "vfg.enabled", "true");
            Until("generating again", s => s.Contains("vfg=generating", StringComparison.Ordinal));

            // The menu, drawn into the game's frames before they are copied for VFG.
            Ctl("menu", "open");
            var opened = Until("drawing the menu", s => s.Contains("menu=open", StringComparison.Ordinal) && ProgramResult.Values(s).TryGetValue("menu_frames", out var n) && long.Parse(n, CultureInfo.InvariantCulture) > 30);
            Assert.DoesNotContain("menu_problem", opened, StringComparison.Ordinal);
            Ctl("menu", "close");
            Until("closed", s => s.Contains("menu=closed", StringComparison.Ordinal));
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
            }

            host.WaitForExit();
        }
    }
    /// <summary>
    /// Every swapchain the host made had frames generated, and it made at least one. Usually one: a window the
    /// compositor opens on another display (the one with the focus) and the test's script then moves takes that
    /// display's scale, and the host makes its swapchain again for the new size.
    /// </summary>
    private static void Generated(Dictionary<string, string> values)
    {
        var swapchains = ProgramResult.Number(values, "swapchains");
        Assert.True(swapchains >= 1, "the host made no swapchain");
        Assert.Equal(swapchains, ProgramResult.Number(values, "swapchains_generated"));
    }
}


/// <summary>Runs the test host with the layer, and keeps what it and the layer said.</summary>
internal static class Host
{
    public static HostRun Run(string[] arguments, Dictionary<string, string?>? extra = null, bool layer = true, bool allowCannotRun = false)
    {
        Artifacts.NeedLayer();
        Artifacts.NeedTestHost();
        var environment = Environment(extra, layer);
        var result = Artifacts.Run(Artifacts.TestHost, arguments, environment);
        var run = new HostRun(result);
        TestContext.Current.TestOutputHelper?.WriteLine($"nvvfg-testhost {string.Join(' ', arguments)}: {result.ExitCode}\n{result.Output}\n{run.Log}");
        if (allowCannotRun && result.ExitCode is 1 or 3 && result.Error.Contains("does not offer", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip(result.Error.Trim());
        }

        Assert.True(result.ExitCode == 0, $"the host ended with {result.ExitCode}\n{result.Output}\n{run.Log}");
        return run;
    }

    public static Process Start(string[] arguments, out Dictionary<string, string?> environment)
    {
        Artifacts.NeedLayer();
        Artifacts.NeedTestHost();
        environment = Environment(null, layer: true);
        var process = Artifacts.Start(Artifacts.TestHost, arguments, environment);

        // Read as it comes, so that a full pipe never holds the host up.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static Dictionary<string, string?> Environment(Dictionary<string, string?>? extra, bool layer)
    {
        var environment = new Dictionary<string, string?>
        {
            // The user's own layers and settings are out of the way: the system's are still found.
            ["XDG_DATA_HOME"] = Artifacts.DataHomeWithLayer(),
            ["XDG_CONFIG_HOME"] = Artifacts.EmptyConfigHome(),
            ["VK_ADD_IMPLICIT_LAYER_PATH"] = null,
            ["VK_IMPLICIT_LAYER_PATH"] = null,
            ["NV_VFG_VK"] = layer ? "1" : null,
            ["DISABLE_NV_VFG_VK"] = null,
            ["NV_VFG_VK_LOG"] = "1",
            ["NV_VFG_VK_MENU_CAPTURE"] = "0",
            ["NV_VFG_VK_ENABLED"] = null,
            ["NV_VFG_VK_MULTIPLIER"] = null,
            ["NV_VFG_VK_QUALITY"] = null,
            ["NV_VFG_VK_SHOT_CHANGE_DETECTION"] = null,
            ["NV_VFG_VK_PASS_THROUGH"] = null,
            ["NV_VFG_VK_TEST_CYCLE_EVERY"] = null,
            ["NV_VFG_VK_TEST_GC_EVERY"] = null,
            ["NV_VFG_VK_MENU_LIBRARY"] = null,

            // A log and a control socket of this run's own.
            ["XDG_STATE_HOME"] = Path.Combine(IsolatedSettings.Directory, "state-" + Guid.NewGuid().ToString("N")),
        };
        foreach (var (name, value) in extra ?? [])
        {
            environment[name] = value;
        }

        return environment;
    }
}

/// <summary>A run of the test host: its last line and the layer's log (on stderr, with <c>NV_VFG_VK_LOG=1</c>), as name=value pairs.</summary>
internal sealed class HostRun(ProgramResult result)
{
    public ProgramResult Result { get; } = result;

    public string Log => Result.Error;

    public Dictionary<string, string> Values { get; } = ProgramResult.Values(result.Error + "\n" + result.Output);
}
