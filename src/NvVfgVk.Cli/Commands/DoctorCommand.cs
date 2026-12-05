using System.Buffers;
using NvVfgVk.Core.Diagnostics;
using NvVfgVk.Core.Install;
using NvVfgVk.Core.Sdk;
using NvVfgVk.Core.Settings;
using NvVfgVk.Core.Swapchains;

namespace NvVfgVk.Cli.Commands;

/// <summary>
/// <c>nvvfg doctor</c>: checks what the layer will need on this machine and says, in one line each, what it found.
/// A line is <c>ok</c>, a <c>note</c> (worth knowing, nothing to fix) or a <c>problem</c> (something will not work);
/// the exit code is 1 when there is any problem. It only looks: nothing is changed. The one thing it runs is Video
/// Frame Generation on two small pictures, in a process of its own, to see that the SDK found really works.
/// </summary>
internal static class DoctorCommand
{
    private const string DriverVersionFile = "/proc/driver/nvidia/version";
    private const string DriverGpusDirectory = "/proc/driver/nvidia/gpus";

    // The driver's own libraries the SDK needs but does not bring: CUDA and the NGX loader.
    private static readonly string[] DriverLibraries = ["libcuda.so.1", "libnvidia-ngx.so.1"];

    private static readonly SearchValues<char> VersionCharacters = SearchValues.Create("0123456789.");

    public static int Run(Arguments args, CliHost host)
    {
        var settingsPath = args.Option("settings") ?? host.Paths.SettingsFile;
        args.EnsureAllConsumed();

        var report = new Report(host.Out);
        var loaded = SettingsStore.Load(settingsPath);
        var environment = EnvironmentOverrides.Parse(host.Environment, null);

        Driver(report, host.System);
        var vfgRuns = Sdk(report, host, loaded.File, environment);
        var layerInstalled = Layer(report, host);
        Session(report, host);
        var vfg = Settings(report, host, settingsPath, loaded);
        Summary(report, layerInstalled, vfgRuns, vfg);

        host.Out.WriteLine();
        host.Out.WriteLine(report.Problems == 0
            ? "No problems found."
            : report.Problems == 1 ? "1 problem found." : $"{report.Problems} problems found.");
        return report.Problems == 0 ? CommandDispatcher.ExitOk : CommandDispatcher.ExitCheckFailed;
    }

    /// <summary>The driver's version from <c>/proc/driver/nvidia/version</c>: the first word of the NVRM line that is digits and dots.</summary>
    internal static string? ParseDriverVersion(string? text)
    {
        if (text is null)
        {
            return null;
        }

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (!line.StartsWith("NVRM version:", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var range in line.Split(' '))
            {
                var word = line[range];
                if (word.Length >= 3 && char.IsAsciiDigit(word[0]) && word.Contains('.') && !word.ContainsAnyExcept(VersionCharacters))
                {
                    return word.ToString();
                }
            }
        }

        return null;
    }

    /// <summary>The <c>Model:</c> line of a GPU's <c>information</c> file.</summary>
    internal static string? ParseGpuModel(string? text)
    {
        const string Label = "Model:";
        if (text is null)
        {
            return null;
        }

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(Label, StringComparison.Ordinal))
            {
                var model = line[Label.Length..].Trim();
                return model.IsEmpty ? null : model.ToString();
            }
        }

        return null;
    }

    private static void Driver(Report report, ISystemProbe system)
    {
        report.Section("GPU and driver");
        var version = ParseDriverVersion(system.ReadText(DriverVersionFile));
        if (version is null)
        {
            report.Problem($"no NVIDIA driver is loaded ({DriverVersionFile} is not there): Video Frame Generation needs an NVIDIA RTX GPU");
        }
        else
        {
            report.Ok($"NVIDIA driver {version}");
            int gpus = 0, rtx = 0;
            foreach (var directory in system.ListDirectories(DriverGpusDirectory))
            {
                // These are Linux paths whatever this was built for (a PCI address has ':' in it), so no Path helpers.
                if (ParseGpuModel(system.ReadText(directory + "/information")) is { } model)
                {
                    gpus++;
                    var gpu = $"{model} ({directory[(directory.LastIndexOf('/') + 1)..]})";
                    if (model.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                    {
                        rtx++;
                        report.Ok(gpu);
                    }
                    else
                    {
                        report.Note($"{gpu} is not an RTX GPU: Video Frame Generation will not load on it");
                    }
                }
            }

            if (gpus == 0)
            {
                report.Problem($"the driver lists no GPU under {DriverGpusDirectory}");
            }
            else if (rtx == 0)
            {
                report.Problem("no RTX GPU: Video Frame Generation needs one, and without it no frames are generated");
            }
        }

        foreach (var library in DriverLibraries)
        {
            if (system.CanLoadLibrary(library))
            {
                report.Ok($"{library} loads");
            }
            else
            {
                report.Problem($"{library} does not load: it comes with the NVIDIA driver's user-space libraries and Video Frame Generation needs it");
            }
        }
    }

    /// <summary>
    /// What all of the above comes to for a game, in a sentence or two: the question the rest is asked for. Nothing
    /// here is counted as a problem a second time.
    /// </summary>
    private static void Summary(Report report, bool layerInstalled, bool? vfgRuns, in VfgSettings vfg)
    {
        report.Section($"A game started with {LayerInstall.EnableVariable}=1");
        if (!layerInstalled)
        {
            report.Note("is not touched: the layer is not installed (above)");
            return;
        }

        if (!vfg.Enabled)
        {
            report.Note("gets no generated frames: vfg.enabled is off (the menu and 'nvvfg ctl toggle' turn it on while a game runs)");
        }
        else if (vfgRuns == false)
        {
            // A note, not a problem: the problem is counted once, where it was found.
            report.Note("gets no generated frames: Video Frame Generation cannot be had on this machine yet (NVIDIA VFX SDK, above)");
        }
        else
        {
            report.Ok(FormattableString.Invariant($"gets {vfg.Multiplier}x frame generation at {EnumNames.Of(vfg.Quality)} quality where its swapchain allows it{(vfgRuns == true ? "" : ", if Video Frame Generation runs here, which was not tried")}"));
        }

        report.Note("why a game's swapchain gets no frame generation is in the layer's log, on the menu's Status page and in 'nvvfg ctl status'");
    }

    /// <summary>Returns whether Video Frame Generation was seen to run: null when it was not tried.</summary>
    private static bool? Sdk(Report report, CliHost host, SettingsFile file, EnvironmentOverrides environment)
    {
        report.Section("NVIDIA VFX SDK");
        var search = SdkLocator.Find(environment.SdkPath, file.Sdk.Path, host.Paths.InstalledSdkDirectory, host.BaseDirectory, host.System.FileExists);
        foreach (var tried in search.Tried)
        {
            // A place the user named is always worth a line; the default places only when nothing was found anywhere.
            if (tried.Missing is not null && (tried.Stated || search.Location is null))
            {
                report.Note($"{tried.Directory} (from {SdkLocator.Describe(tried.Source)}) is not a usable SDK: {tried.Missing}");
            }
        }

        if (search.Location is not { } sdk)
        {
            // A directory there that nvvfg did not make is never replaced: it has to be moved first.
            var installed = host.Paths.InstalledSdkDirectory;
            var inTheWay = installed is not null && Directory.Exists(installed) && !host.System.FileExists(Path.Combine(installed, SdkSubset.MarkerFileName));
            report.Problem(inTheWay
                ? $"the SDK with the Video Frame Generation feature was not found, and {installed}, which 'nvvfg install' did not make, is in the way: move it away and run 'nvvfg install' from a release, which includes the SDK. Without it no frames are generated"
                : "the SDK with the Video Frame Generation feature was not found: 'nvvfg install' from a release installs it, 'nvvfg install --sdk <directory>' takes one that is on this machine, and NV_VFG_VK_SDK or sdk.path say where one is. Without it no frames are generated");
            return false;
        }

        report.Ok($"core in {sdk.CoreDirectory} (found through {SdkLocator.Describe(sdk.Source)})");
        var version = SdkLocator.ReadFeatureVersion(host.System.ReadText(sdk.FeatureHeader));
        report.Ok($"Video Frame Generation feature{(version is null ? "" : " " + version)} in {sdk.FeatureDirectory}");
        if (!host.System.FileExists(Path.Combine(sdk.CudaLibraryDirectory, "libcudart.so.12")))
        {
            report.Problem($"the SDK's CUDA runtime is missing: no {Path.Combine(sdk.CudaLibraryDirectory, "libcudart.so.12")}");
            return false;
        }

        // A game is not started from this shell, and a Proton game runs in a container that has the home directory
        // and little else of the machine: the copy 'nvvfg install' makes is the one every game finds.
        if (sdk.Source != SdkSource.Installed)
        {
            report.Note($"this SDK was found through {SdkLocator.Describe(sdk.Source)}, which a game may not have: a Proton game runs in the Steam Runtime's container, where only the home directory is the machine's. 'nvvfg install' copies what Video Frame Generation loads of it to {host.Paths.InstalledSdkDirectory ?? "the data directory"}, where every game finds it");
        }

        // The files being there is not the SDK working: load it and generate a frame, in a process of its own.
        switch (host.System.CheckVfg(sdk))
        {
            case { Works: true } check:
                report.Ok($"Video Frame Generation runs: {check.Detail}");
                return true;
            case { } check:
                report.Problem($"Video Frame Generation does not run: {check.Detail}");
                return false;
            default:
                report.Note("Video Frame Generation was not run to check it (that needs the published nvvfg on Linux)");
                return null;
        }
    }

    /// <summary>Returns whether the layer is where the loader finds it.</summary>
    private static bool Layer(Report report, CliHost host)
    {
        report.Section("Vulkan layer");
        if (host.Paths.InstalledLayerManifest is not { } manifestPath)
        {
            report.Problem("no home directory (neither XDG_DATA_HOME nor HOME is set), so no layer can be installed");
            return false;
        }

        var json = host.System.ReadText(manifestPath);
        var inContainer = false;
        if (json is null && InContainer(host) && ManifestInContainer(host) is { } shown)
        {
            // The Steam Runtime's container hides the user's own directory of layers and lists every layer of the
            // host under names of its own, in a directory of its own.
            report.Note($"inside the container the host's layers are listed in {Path.GetDirectoryName(shown.Path)}: this one is {Path.GetFileName(shown.Path)} there");
            (manifestPath, json, inContainer) = (shown.Path, shown.Json, true);
        }

        if (json is null)
        {
            report.Problem(InContainer(host)
                ? $"the layer is not among the layers the container lists, and {manifestPath} is not there: run 'nvvfg install' outside the container"
                : $"the layer is not installed ({manifestPath} is not there): run 'nvvfg install'");
            return false;
        }

        var installed = false;
        var manifest = LayerInstall.ReadManifest(json);
        if (manifest.Error is not null)
        {
            report.Problem($"{manifestPath} cannot be used: {manifest.Error}. Run 'nvvfg install' again");
        }
        else if (!host.System.FileExists(manifest.LibraryPath!))
        {
            report.Problem($"{manifestPath} names {manifest.LibraryPath}, which is not there: run 'nvvfg install' again");
        }
        else
        {
            installed = true;
            report.Ok($"installed: {manifest.LibraryPath}");
            report.Note($"a game uses it when started with {LayerInstall.EnableVariable}=1 (Steam launch options: {LayerInstall.EnableVariable}=1 %command%)");

            // Dear ImGui's library, which draws the menu: the layer looks beside its own file, then in the data
            // directory.
            var beside = Path.GetDirectoryName(manifest.LibraryPath) is { Length: > 0 } directory ? Path.Combine(directory, LayerInstall.MenuLibraryFileName) : null;
            var menu = beside is not null && host.System.FileExists(beside) ? beside : host.Paths.InstalledMenuLibrary;
            if (menu is not null && host.System.FileExists(menu))
            {
                report.Ok($"menu library installed: {menu}");
            }
            else
            {
                report.Problem($"the library that draws the menu is not installed ({menu ?? beside ?? "there is no data directory"} is not there), so the menu does not open: run 'nvvfg install' again, with the layer as it was published");
            }
        }

        if (InstallCommand.RelativeDataHome(host) is { } relative)
        {
            report.Problem(InstallCommand.RelativeDataHomeAdvice(relative));
        }

        // The loader asks only whether the variable exists: 0 and an empty value switch the layer off too.
        if (host.Environment(LayerInstall.DisableVariable) is not null)
        {
            report.Note($"{LayerInstall.DisableVariable} is set in this environment: the layer stays off for anything started from it, whatever its value");
        }

        OtherLayers(report, host, manifestPath, inContainer);
        LastGame(report, host);
        return installed;
    }

    /// <summary>True inside the Steam Runtime's container, or Flatpak's: what is outside the home directory is not the machine's.</summary>
    private static bool InContainer(CliHost host) =>
        host.System.FileExists("/run/host/container-manager") || !string.IsNullOrEmpty(host.Environment("PRESSURE_VESSEL_RUNTIME"));

    /// <summary>
    /// This layer's manifest among those of <c>XDG_DATA_DIRS</c>: where the Steam Runtime's container puts the
    /// host's layers (<c>/usr/lib/pressure-vessel/overrides/share/vulkan/implicit_layer.d/00-x86_64-linux-gnu.json</c>
    /// and so on), having hidden the directory they came from.
    /// </summary>
    private static (string Path, string Json)? ManifestInContainer(CliHost host)
    {
        foreach (var data in (host.Environment("XDG_DATA_DIRS") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var file in host.System.ListFiles(Path.Combine(data, "vulkan", "implicit_layer.d")))
            {
                if (file.EndsWith(".json", StringComparison.Ordinal) && host.System.ReadText(file) is { } text
                    && LayerInstall.ManifestLayerNames(text).Contains(LayerInstall.LayerName))
                {
                    return (file, text);
                }
            }
        }

        return null;
    }

    /// <summary>What the layer's own log says it did with the swapchains of the game that ran last: frames generated, or why not.</summary>
    private static void LastGame(Report report, CliHost host)
    {
        if (host.Paths.StateDirectory is not { } state)
        {
            return;
        }

        var log = System.IO.Path.Combine(state, LayerLogReport.LogFileName);
        foreach (var decision in LayerLogReport.LastGame(host.System.ReadText(log)))
        {
            var subject = $"last game through the layer ({decision.Game}, process {decision.ProcessId}), {decision.Request}";
            if (decision.Refusal == VfgRefusal.None)
            {
                report.Ok($"{subject}: with frame generation");
            }
            else
            {
                var why = decision.Refusal is { } known ? known.Describe() : "A reason this version of nvvfg does not know: the layer installed is newer.";
                report.Note($"{subject}: without frame generation ({decision.Code}). {why} More in {log}");
            }
        }
    }

    /// <summary>The desktop session: where the layer hears its hotkeys and the menu takes the pointer.</summary>
    private static void Session(Report report, CliHost host)
    {
        report.Section("Session");
        var type = host.Environment("XDG_SESSION_TYPE");
        var wayland = host.Environment("WAYLAND_DISPLAY");
        var x11 = host.Environment("DISPLAY");
        var desktop = host.Environment("XDG_CURRENT_DESKTOP") is { Length: > 0 } name ? ", desktop " + name : "";
        if (!string.IsNullOrEmpty(wayland))
        {
            report.Ok($"Wayland session ({wayland}){desktop}{(string.IsNullOrEmpty(x11) ? "" : $", with X11 ({x11}) for games that open an X11 window")}");
        }
        else if (!string.IsNullOrEmpty(x11))
        {
            report.Ok($"X11 session ({x11}){desktop}");
        }
        else
        {
            report.Note($"no desktop session here (XDG_SESSION_TYPE={(string.IsNullOrEmpty(type) ? "unset" : type)}, neither WAYLAND_DISPLAY nor DISPLAY set): a game started from here has no window for the menu and its hotkeys");
        }

        if (!string.IsNullOrEmpty(host.Environment("GAMESCOPE_WAYLAND_DISPLAY")))
        {
            report.Note("running inside gamescope: the layer generates frames for the game's swapchain, and gamescope presents what it is given");
        }

        if (InContainer(host))
        {
            report.Note("running inside a container (Steam Runtime or Flatpak): only files under the home directory are shared with the host");
        }
    }

    /// <summary>
    /// The implicit layers the loader knows besides this one, by their manifests, and on which side of this one each
    /// is. The loader looks in the configuration directories and <c>/etc</c> first, then in the user's data directory
    /// (this layer's), then in the system's; what it finds first is nearest the game, and within one directory the
    /// order is the directory's own. Inside a container every layer is in the one directory the container made.
    /// </summary>
    private static void OtherLayers(Report report, CliHost host, string manifestPath, bool inContainer)
    {
        var own = Path.GetDirectoryName(manifestPath)!;
        var names = new List<string>();
        var above = new List<string>();
        var beside = new List<string>();
        string[] before = Path.GetDirectoryName(host.Paths.ConfigDirectory) is { Length: > 0 } config
            ? [Path.Combine(config, "vulkan", "implicit_layer.d"), "/etc/xdg/vulkan/implicit_layer.d", "/etc/vulkan/implicit_layer.d"]
            : ["/etc/xdg/vulkan/implicit_layer.d", "/etc/vulkan/implicit_layer.d"];
        string[] directories = inContainer ? [own] : [.. before, own, "/usr/local/share/vulkan/implicit_layer.d", "/usr/share/vulkan/implicit_layer.d"];
        foreach (var directory in directories)
        {
            foreach (var file in host.System.ListFiles(directory))
            {
                if (!file.EndsWith(".json", StringComparison.Ordinal) || host.System.ReadText(file) is not { } text)
                {
                    continue;
                }

                foreach (var name in LayerInstall.ManifestLayerNames(text))
                {
                    // 32-bit twins say nothing new.
                    if (name != LayerInstall.LayerName && !names.Contains(name)
                        && !name.EndsWith("_32", StringComparison.Ordinal) && !name.EndsWith("_x86", StringComparison.Ordinal))
                    {
                        names.Add(name);
                        if (directory == own)
                        {
                            beside.Add(name);
                        }
                        else if (Array.IndexOf(before, directory) >= 0)
                        {
                            above.Add(name);
                        }
                    }
                }
            }
        }

        if (names.Count > 0)
        {
            var order = inContainer
                ? "They are all in the container's one directory: which side of this one each is on is the directory's order"
                : "The loader puts this one above the system's (nearer the game)"
                    + (above.Count > 0 ? $", and below {string.Join(", ", above)}, whose {(above.Count == 1 ? "manifest is" : "manifests are")} in a configuration directory" : string.Empty)
                    + (beside.Count > 0 ? $"; {string.Join(", ", beside)} {(beside.Count == 1 ? "is" : "are")} in this one's directory, where the order is the directory's" : string.Empty);
            report.Ok($"other implicit layers here: {string.Join(", ", names.Take(MaxLayersListed))}{(names.Count > MaxLayersListed ? $" and {names.Count - MaxLayersListed} more" : "")}. {order}");
        }

        if (names.Contains(LayerInstall.HdrLayerName))
        {
            report.Note($"nv-hdr-vk is installed too. For both in one game, frames generated first and each of them converted to HDR, its launch options: {LayerInstall.WithHdrLaunchOptions}. "
                + "Turned on by their own variables, which of the two is nearer the game is chance. Below nv-hdr-vk this layer generates frames from its HDR10 pictures, with nv-hdr-vk's menu in them");
        }
    }

    private const int MaxLayersListed = 12;

    /// <summary>The settings file and what is in force; returns the frame-generation settings in force for a game with no profile.</summary>
    private static VfgSettings Settings(Report report, CliHost host, string? path, SettingsLoadResult loaded)
    {
        report.Section("Settings");
        if (path is null)
        {
            report.Note("no settings file location: neither XDG_CONFIG_HOME nor HOME is set. The defaults apply");
        }
        else if (!loaded.Exists)
        {
            report.Ok($"{path} does not exist yet: the defaults apply");
        }
        else if (loaded.Error is not null)
        {
            report.Problem($"{path} is not usable, so the defaults apply: {loaded.Error}");
        }
        else
        {
            report.Ok(path);
        }

        var notes = new List<string>();
        foreach (var unknown in loaded.Unknown)
        {
            notes.Add($"{unknown} is not a setting this version knows; it is ignored");
        }

        var environment = EnvironmentOverrides.Parse(host.Environment, notes);
        var resolved = SettingsResolver.Resolve(loaded.File, GameIdentity.None, environment, null, notes);
        foreach (var note in notes)
        {
            report.Note(note);
        }

        var vfg = resolved.Vfg;
        report.Ok(FormattableString.Invariant(
            $"in force: {(vfg.Enabled ? "on" : "off")}, {vfg.Multiplier}x, quality {EnumNames.Of(vfg.Quality)}, shot-change detection {(vfg.ShotChangeDetection ? "on" : "off")}, menu key {(resolved.MenuKey.IsBound ? resolved.MenuKey.ToString() : "none")}, on/off key {(resolved.ToggleKey.IsBound ? resolved.ToggleKey.ToString() : "none")}"));
        return vfg;
    }

    private enum Mark
    {
        Ok,
        Note,
        Problem,
    }

    private sealed class Report(TextWriter output)
    {
        private bool _any;

        public int Problems { get; private set; }

        public void Section(string title)
        {
            if (_any)
            {
                output.WriteLine();
            }

            _any = true;
            output.WriteLine(title);
        }

        public void Ok(string text) => Line(Mark.Ok, text);

        public void Note(string text) => Line(Mark.Note, text);

        public void Problem(string text) => Line(Mark.Problem, text);

        private void Line(Mark mark, string text)
        {
            if (mark == Mark.Problem)
            {
                Problems++;
            }

            output.WriteLine($"  {mark switch { Mark.Ok => "ok     ", Mark.Note => "note   ", _ => "problem" }}  {text}");
        }
    }
}
