using NvVfgVk.Cli.Commands;
using NvVfgVk.Core.Swapchains;

namespace NvVfgVk.Core.Tests.Cli;

/// <summary>
/// <c>nvvfg doctor</c> on made-up machines: the driver and GPU, the VFX SDK with Video Frame Generation, the layer's
/// install, the session and the settings, and the exit code that says whether anything stops a game getting frames.
/// </summary>
public class DoctorCommandTests
{
    private static string Ok(string text) => $"  ok       {text}\n";

    private static string Note(string text) => $"  note     {text}\n";

    private static string Problem(string text) => $"  problem  {text}\n";

    [Fact]
    public void A_healthy_machine_has_no_problems_and_says_what_a_game_gets()
    {
        var machine = FakeMachine.Healthy();
        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal((0, ""), (exit, error));
        Assert.Contains(Ok("NVIDIA driver 620.70.06"), output, StringComparison.Ordinal);
        Assert.Contains("NVIDIA GeForce RTX 5090", output, StringComparison.Ordinal);
        Assert.Contains(Ok("libcuda.so.1 loads"), output, StringComparison.Ordinal);
        Assert.Contains("Video Frame Generation feature 1.3.0.0 in ", output, StringComparison.Ordinal);
        Assert.Contains(Ok("Video Frame Generation runs: SDK 1.3.0 on NVIDIA GeForce RTX 5090: a 256x256 frame generated in 0.57 ms"), output, StringComparison.Ordinal);
        Assert.Contains(Ok($"installed: {machine.InstalledLibrary}"), output, StringComparison.Ordinal);
        Assert.Contains(Ok($"menu library installed: {machine.InstalledMenuLibrary}"), output, StringComparison.Ordinal);
        Assert.Contains("Wayland session (wayland-1)", output, StringComparison.Ordinal);
        Assert.Contains("in force: on, 2x, quality medium, shot-change detection off, menu key Shift+F8", output, StringComparison.Ordinal);
        Assert.Contains(Ok("gets 2x frame generation at medium quality where its swapchain allows it"), output, StringComparison.Ordinal);
        Assert.EndsWith("\nNo problems found.\n", output, StringComparison.Ordinal);

        // The check loaded the SDK that was found, the one NV_VFG_VK_SDK names.
        Assert.StartsWith(machine.Environment["NV_VFG_VK_SDK"], machine.VfgCheckedAt!.CoreDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public void Frame_generation_is_all_the_layer_does()
    {
        var (_, output, _) = FakeMachine.Healthy().Invoke("doctor");
        Assert.DoesNotContain("Smooth Motion", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NVPRESENT", output, StringComparison.Ordinal);
        Assert.DoesNotContain("TrueHDR", output, StringComparison.Ordinal);
        Assert.DoesNotContain("nits", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_nvidia_driver_frame_generation_cannot_run()
    {
        var machine = FakeMachine.Healthy();
        machine.Files.Remove("/proc/driver/nvidia/version");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Problem("no NVIDIA driver is loaded (/proc/driver/nvidia/version is not there): Video Frame Generation needs an NVIDIA RTX GPU"), output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_gpu_that_is_not_rtx_is_said_to_be_no_use()
    {
        var machine = FakeMachine.Healthy();
        machine.Files["/proc/driver/nvidia/gpus/0000:01:00.0/information"] = "Model: \t\t NVIDIA GeForce GTX 1080\n";
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Note("NVIDIA GeForce GTX 1080 (0000:01:00.0) is not an RTX GPU: Video Frame Generation will not load on it"), output, StringComparison.Ordinal);
        Assert.Contains(Problem("no RTX GPU: Video Frame Generation needs one, and without it no frames are generated"), output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_driver_library_that_does_not_load_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Libraries.Remove("libnvidia-ngx.so.1");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains("libnvidia-ngx.so.1 does not load", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Frame_generation_that_fails_is_one_problem_and_the_summary_says_so()
    {
        var machine = FakeMachine.Healthy();
        machine.Vfg = new VfgCheck(false, "the process loading the SDK was killed by signal 11");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Problem("Video Frame Generation does not run: the process loading the SDK was killed by signal 11"), output, StringComparison.Ordinal);
        Assert.Contains(Note("gets no generated frames: Video Frame Generation cannot be had on this machine yet (NVIDIA VFX SDK, above)"), output, StringComparison.Ordinal);
        Assert.EndsWith("\n1 problem found.\n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Frame_generation_that_could_not_be_tried_is_a_note()
    {
        var machine = FakeMachine.Healthy();
        machine.Vfg = null;
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(Note("Video Frame Generation was not run to check it (that needs the published nvvfg on Linux)"), output, StringComparison.Ordinal);
        Assert.Contains("gets 2x frame generation at medium quality where its swapchain allows it, if Video Frame Generation runs here, which was not tried", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_an_sdk_nothing_is_tried_and_install_is_the_advice()
    {
        var machine = FakeMachine.Healthy();
        machine.Environment.Remove("NV_VFG_VK_SDK");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Problem("the SDK with the Video Frame Generation feature was not found: 'nvvfg install' from a release installs it, 'nvvfg install --sdk <directory>' takes one that is on this machine, and NV_VFG_VK_SDK or sdk.path say where one is. Without it no frames are generated"), output, StringComparison.Ordinal);
        Assert.Null(machine.VfgCheckedAt);
    }

    [Fact]
    public void An_sdk_without_the_feature_is_named_with_what_is_missing()
    {
        var machine = FakeMachine.Healthy();
        foreach (var feature in machine.Files.Keys.Where(k => k.Contains("nvvfxvideoframegeneration", StringComparison.Ordinal)).ToList())
        {
            machine.Files.Remove(feature);
        }

        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains("is not a usable SDK: the SDK core is there but the Video Frame Generation feature is not", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_layer_that_is_not_installed_is_the_problem_and_nothing_is_said_of_games()
    {
        var machine = FakeMachine.Healthy();
        machine.Files.Remove(machine.InstalledManifest);
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Problem($"the layer is not installed ({machine.InstalledManifest} is not there): run 'nvvfg install'"), output, StringComparison.Ordinal);
        Assert.Contains(Note("is not touched: the layer is not installed (above)"), output, StringComparison.Ordinal);
    }

    /// <summary>
    /// With nv-hdr-vk installed as well, doctor gives the launch options that have both in the order it recommends:
    /// this layer turned on by its variable, nv-hdr-vk named in <c>VK_INSTANCE_LAYERS</c>, which puts it below. It
    /// says what the other order does.
    /// </summary>
    [Fact]
    public void With_nv_hdr_vk_installed_too_the_launch_options_for_both_are_given()
    {
        var machine = FakeMachine.Healthy();
        var (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain("nv-hdr-vk is installed too", output, StringComparison.Ordinal);

        machine.Files[Path.Combine(Path.GetDirectoryName(machine.InstalledManifest)!, "nvhdrvk.x86_64.json")] =
            """{ "file_format_version": "1.0.0", "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr" } }""";
        var (exit, said, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(
            Note("nv-hdr-vk is installed too. For both in one game, frames generated first and each of them converted to HDR, its launch options: "
                + "NV_VFG_VK=1 VK_INSTANCE_LAYERS=VK_LAYER_NVHDRVK_sdr_to_hdr:$VK_INSTANCE_LAYERS %command%. "
                + "Turned on by their own variables, which of the two is nearer the game is chance. Below nv-hdr-vk this layer generates frames from its HDR10 pictures, with nv-hdr-vk's menu in them"),
            said,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_that_names_a_missing_library_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Files.Remove(machine.InstalledLibrary);
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Problem($"{machine.InstalledManifest} names {machine.InstalledLibrary}, which is not there: run 'nvvfg install' again"), output, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_menus_library_the_menu_does_not_open()
    {
        var machine = FakeMachine.Healthy();
        machine.Files.Remove(machine.InstalledMenuLibrary);
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"the library that draws the menu is not installed ({machine.InstalledMenuLibrary} is not there), so the menu does not open", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_settings_in_force_are_those_saved_and_those_of_the_environment()
    {
        var machine = FakeMachine.Healthy();
        Assert.Equal(0, machine.Invoke("settings", "set", "vfg.multiplier", "3").Exit);
        Assert.Equal(0, machine.Invoke("settings", "set", "vfg.quality", "high").Exit);
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(Ok(machine.SettingsFile), output, StringComparison.Ordinal);
        Assert.Contains("in force: on, 3x, quality high, shot-change detection off", output, StringComparison.Ordinal);
        Assert.Contains("gets 3x frame generation at high quality", output, StringComparison.Ordinal);

        machine.Environment["NV_VFG_VK_ENABLED"] = "0";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("in force: off, 3x, quality high", output, StringComparison.Ordinal);
        Assert.Contains(Note("gets no generated frames: vfg.enabled is off (the menu and 'nvvfg ctl toggle' turn it on while a game runs)"), output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unusable_settings_file_is_a_problem_and_the_defaults_are_said_to_apply()
    {
        var machine = FakeMachine.Healthy();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, "{ \"vfg\": ");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"{machine.SettingsFile} is not usable, so the defaults apply", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_x11_session_is_fine_and_no_session_is_a_note()
    {
        var machine = FakeMachine.Healthy();
        machine.Environment["XDG_SESSION_TYPE"] = "x11";
        machine.Environment.Remove("WAYLAND_DISPLAY");
        machine.Environment["DISPLAY"] = ":0";
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("X11 session (:0)", output, StringComparison.Ordinal);

        machine.Environment.Remove("DISPLAY");
        machine.Environment.Remove("XDG_SESSION_TYPE");
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("no desktop session here (XDG_SESSION_TYPE=unset, neither WAYLAND_DISPLAY nor DISPLAY set)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_last_game_through_the_layer_is_reported_from_its_log()
    {
        var machine = FakeMachine.Healthy();
        var log = Path.Combine(machine.StateHome, "nv-vfg-vk", "layer.log");
        machine.Files[log] =
            "nvvfg[100] nv-vfg-vk 0.1.0 in vkcube (none), 2026-12-03 02:18:47 UTC\n" +
            "nvvfg[100] device 1 swapchain 1: 1280x720 B8G8R8A8Unorm SrgbNonLinear with frame generation (2x, medium)\n" +
            "nvvfg[200] nv-vfg-vk 0.1.0 in Game (x64).exe (steam:570), 2026-12-03 03:00:00 UTC\n" +
            "nvvfg[200] device 1 swapchain 1: 2560x1440 B8G8R8A8Srgb SrgbNonLinear without frame generation, reason=not-implemented: it is not made yet\n" +
            "nvvfg[200] device 1 swapchain 2: 2560x1440 B8G8R8A8Srgb SrgbNonLinear without frame generation, reason=frobnicated: a newer layer's\n";

        var (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain("vkcube, process 100", output, StringComparison.Ordinal);
        Assert.Contains(
            $"last game through the layer (Game (x64).exe, process 200), 2560x1440 B8G8R8A8Srgb SrgbNonLinear: without frame generation (not-implemented). {VfgRefusal.NotImplemented.Describe()} More in {log}",
            output,
            StringComparison.Ordinal);
        Assert.Contains("without frame generation (frobnicated). A reason this version of nvvfg does not know: the layer installed is newer.", output, StringComparison.Ordinal);

        machine.Files[log] += "nvvfg[300] device 1 swapchain 1: 1920x1080 B8G8R8A8Unorm SrgbNonLinear with frame generation (3x, high)\n";
        (_, output, _) = machine.Invoke("doctor");
        Assert.Contains(Ok("last game through the layer (?, process 300), 1920x1080 B8G8R8A8Unorm SrgbNonLinear: with frame generation"), output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_settings_file_of_its_own_is_taken_and_nothing_else_is()
    {
        var machine = FakeMachine.Healthy();
        var other = Path.Combine(machine.Scratch, "other.json");
        Directory.CreateDirectory(machine.Scratch);
        File.WriteAllText(other, """{ "vfg": { "multiplier": 4 } }""");
        var (exit, output, _) = machine.Invoke("doctor", "--settings", other);
        Assert.Equal(0, exit);
        Assert.Contains("in force: on, 4x", output, StringComparison.Ordinal);

        Assert.Equal(2, machine.Invoke("doctor", "extra").Exit);
    }
}
