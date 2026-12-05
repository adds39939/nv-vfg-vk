using NvVfgVk.Cli.Commands;

namespace NvVfgVk.Core.Tests.Cli;

/// <summary>A made-up machine for the command-line tests: files, loadable libraries, programs and environment.</summary>
internal sealed class FakeMachine : ISystemProbe
{
    public const string KscreenTwoOutputs =
        """
        { "outputs": [
          { "name": "HDMI-A-1", "enabled": true, "connected": true, "hdr": true, "wcg": true, "sdr-brightness": 500, "size": { "width": 3840, "height": 2160 } },
          { "name": "DP-3", "enabled": true, "connected": true, "hdr": false, "wcg": false, "size": { "width": 2560, "height": 1440 } },
          { "name": "DP-1", "enabled": false, "connected": false, "hdr": false }
        ] }
        """;

    private readonly string _directory = Path.Combine(NvVfgVk.Tests.Shared.IsolatedSettings.Directory, "cli", Guid.NewGuid().ToString("N"));

    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Libraries { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, ProcessResult> Programs { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Environment { get; } = new(StringComparer.Ordinal);

    public StringWriter Out { get; } = new();

    public StringWriter Error { get; } = new();

    public string ConfigHome => Path.Combine(_directory, "config");

    public string SettingsFile => Path.Combine(ConfigHome, "nv-vfg-vk", "settings.json");

    /// <summary>The directory nvvfg runs from: its own <c>bin</c> unless a test says otherwise.</summary>
    public string BaseDirectory
    {
        get => _baseDirectory ?? Path.Combine(_directory, "bin");
        set => _baseDirectory = value;
    }

    private string? _baseDirectory;

    /// <summary>A directory of this machine's own, for files a test makes up.</summary>
    public string Scratch => _directory;

    public FakeMachine()
    {
        Environment["XDG_CONFIG_HOME"] = ConfigHome;
        Environment["XDG_DATA_HOME"] = DataHome;
        Environment["XDG_CACHE_HOME"] = CacheHome;
        Environment["XDG_STATE_HOME"] = StateHome;
        Environment["HOME"] = Path.Combine(_directory, "home");
    }

    /// <summary>A machine on which everything doctor checks is in order.</summary>
    public static FakeMachine Healthy()
    {
        var machine = new FakeMachine();
        machine.Files["/proc/driver/nvidia/version"] =
            "NVRM version: NVIDIA UNIX Open Kernel Module for x86_64  620.70.06  Release Build  (root@)  \nGCC version:  gcc version 16.2.1 20260810 (GCC) \n";
        machine.Files["/proc/driver/nvidia/gpus/0000:01:00.0/information"] = "Model: \t\t NVIDIA GeForce RTX 5090\nIRQ:   \t\t 174\n";
        machine.Libraries.Add("libcuda.so.1");
        machine.Libraries.Add("libnvidia-ngx.so.1");
        machine.AddSdk(Path.Combine(machine._directory, "sdk"));
        machine.Environment["NV_VFG_VK_SDK"] = Path.Combine(machine._directory, "sdk");
        machine.Environment["XDG_SESSION_TYPE"] = "wayland";
        machine.Environment["WAYLAND_DISPLAY"] = "wayland-1";
        machine.Environment["XDG_CURRENT_DESKTOP"] = "KDE";
        machine.Programs["kscreen-doctor"] = new ProcessResult(0, KscreenTwoOutputs);
        machine.AddInstalledLayer();
        machine.Vfg = new VfgCheck(true, "SDK 1.3.0 on NVIDIA GeForce RTX 5090: a 256x256 frame generated in 0.57 ms");
        return machine;
    }

    /// <summary>Where this machine's user data goes (<c>XDG_DATA_HOME</c>).</summary>
    public string DataHome => Path.Combine(_directory, "data");

    public string InstalledManifest => Path.Combine(DataHome, "vulkan", "implicit_layer.d", "nvvfgvk.x86_64.json");

    public string InstalledLibrary => Path.Combine(DataHome, "nv-vfg-vk", "libVkLayer_nvvfgvk.so");


    /// <summary>nvvfg itself where <c>nvvfg install</c> puts it: beside the library.</summary>
    public string InstalledProgram => Path.Combine(DataHome, "nv-vfg-vk", "nvvfg");

    /// <summary>Dear ImGui's library, which draws the menu, where <c>nvvfg install</c> puts it: beside the library.</summary>
    public string InstalledMenuLibrary => Path.Combine(DataHome, "nv-vfg-vk", "cimgui.so");

    /// <summary>Where this machine's cache goes (<c>XDG_CACHE_HOME</c>).</summary>
    public string CacheHome => Path.Combine(_directory, "cache");

    /// <summary>
    /// This machine's <c>XDG_STATE_HOME</c>: never the real one, where the user's games have their logs and their
    /// sockets. Nothing is in it until a test starts a made-up game there.
    /// </summary>
    public string StateHome => Path.Combine(_directory, "state");

    /// <summary>Where this machine's games have their control sockets.</summary>
    public string ControlDirectory => Path.Combine(StateHome, "nv-vfg-vk", "control");

    /// <summary>
    /// How long <c>nvvfg ctl</c> gives a game here. Long, so that a test of a game that answers never fails for a
    /// machine being busy; a test of a game that does not answer makes it short.
    /// </summary>
    public TimeSpan ControlTimeout { get; set; } = TimeSpan.FromSeconds(60);


    /// <summary>The layer as <c>nvvfg install</c> leaves it, for the questions doctor asks (no files are made).</summary>
    public void AddInstalledLayer()
    {
        Files[InstalledLibrary] = "";
        Files[InstalledMenuLibrary] = "";
        Files[InstalledManifest] = NvVfgVk.Core.Install.LayerInstall.RenderManifest(InstallCommand.ManifestTemplate(), InstalledLibrary);
    }

    public void AddSdk(string directory)
    {
        foreach (var library in new[] { "libVideoFX.so", "libVideoFXLocal.so", "libNVCVImage.so", "libnvngxruntime.so" })
        {
            Files[Path.Combine(directory, "VideoFX", "lib", library)] = "";
        }

        Files[Path.Combine(directory, "VideoFX", "external", "cuda", "lib", "libcudart.so.12")] = "";
        Files[Path.Combine(directory, "VideoFX", "features", "nvvfxvideoframegeneration", "lib", "libnvVFXVideoFrameGeneration.so")] = "";
        Files[Path.Combine(directory, "VideoFX", "features", "nvvfxvideoframegeneration", "include", "nvVFXVideoFrameGeneration.h")] =
            "#define NVVFXVIDEOFRAMEGENERATION_VERSION \"1.3.0.0\"\n";
    }

    /// <summary>
    /// What the person at the terminal types when asked, in order, the end of the input once they run out. Null, the
    /// default, is a standard input that is no terminal, where nothing is asked.
    /// </summary>
    public Queue<string>? Answers { get; set; }

    /// <summary>The running nvvfg's file as the commands see it; null, the default, is a test host running its code.</summary>
    public string? ProgramFile { get; set; }

    /// <summary>This machine as a command sees it.</summary>
    public CliHost Host() => new()
    {
        Out = Out,
        Error = Error,
        Environment = name => Environment.GetValueOrDefault(name),
        System = this,
        BaseDirectory = BaseDirectory,
        IsWindows = false, // the made-up machine is a Linux one wherever the tests run
        ProgramFile = ProgramFile,
        ControlTimeout = ControlTimeout,
        Ask = Answers is { } answers ? () => answers.TryDequeue(out var answer) ? answer : null : null,
    };

    public int Run(params string[] args) => CommandDispatcher.Run(args, Out, Error, Host());

    /// <summary>Runs a command and returns what it printed, clearing both streams for the next run.</summary>
    public (int Exit, string Out, string Error) Invoke(params string[] args)
    {
        var exit = Run(args);
        var result = (exit, Out.ToString().ReplaceLineEndings("\n"), Error.ToString().ReplaceLineEndings("\n"));
        Out.GetStringBuilder().Clear();
        Error.GetStringBuilder().Clear();
        return result;
    }

    public bool FileExists(string path) => Key(path) is not null;

    public string? ReadText(string path) => Key(path) is { } key ? Files[key] : null;

    public IReadOnlyList<string> ListDirectories(string path)
    {
        var prefix = Slashes(path).TrimEnd('/') + "/";
        return [.. Files.Keys
            .Where(f => Slashes(f).StartsWith(prefix, StringComparison.Ordinal) && Slashes(f).IndexOf('/', prefix.Length) > 0)
            .Select(f => f[..Slashes(f).IndexOf('/', prefix.Length)])
            .Distinct()
            .Order(StringComparer.Ordinal)];
    }

    public IReadOnlyList<string> ListFiles(string path)
    {
        var prefix = Slashes(path).TrimEnd('/') + "/";
        return [.. Files.Keys
            .Where(f => Slashes(f).StartsWith(prefix, StringComparison.Ordinal) && Slashes(f).IndexOf('/', prefix.Length) < 0)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The made-up machine is a Linux one wherever the tests run: on Windows what is being tested joins the parts of
    /// a path with the other stroke, and means the same file.
    /// </summary>
    private static string Slashes(string path) => path.Replace('\\', '/');

    private string? Key(string path)
    {
        if (Files.ContainsKey(path))
        {
            return path;
        }

        var wanted = Slashes(path);
        foreach (var key in Files.Keys)
        {
            if (Slashes(key) == wanted)
            {
                return key;
            }
        }

        return null;
    }

    public bool CanLoadLibrary(string name) => Libraries.Contains(name);

    /// <summary>What running Video Frame Generation on this machine gives; null when it cannot be tried.</summary>
    public VfgCheck? Vfg { get; set; }

    /// <summary>The SDK the check was last asked to load.</summary>
    public NvVfgVk.Core.Sdk.SdkLocation? VfgCheckedAt { get; private set; }

    public VfgCheck? CheckVfg(NvVfgVk.Core.Sdk.SdkLocation sdk)
    {
        VfgCheckedAt = sdk;
        return Vfg;
    }

    /// <summary>What a program prints: by its name and first argument ("kscreen-doctor -o") where that is given, else by its name.</summary>
    public ProcessResult? Run(string fileName, params string[] arguments) =>
        arguments.Length > 0 && Programs.TryGetValue($"{fileName} {arguments[0]}", out var exact) ? exact
        : Programs.TryGetValue(fileName, out var result) ? result : null;
}
