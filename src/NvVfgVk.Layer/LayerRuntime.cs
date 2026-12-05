using System.Globalization;
using NvVfgVk.Core.Control;
using NvVfgVk.Core.Diagnostics;
using NvVfgVk.Core.Sdk;
using NvVfgVk.Core.Settings;
using NvVfgVk.Core.Swapchains;
using NvVfgVk.Core.Threading;

namespace NvVfgVk.Layer;

/// <summary>What the layer sets up once per process, the first time an instance is created through it.</summary>
internal static class LayerRuntime
{
    /// <summary>
    /// For tests only: force a garbage collection every this many presents, to show that one is safe in a game's
    /// process. Never set it to play: a collection is exactly what the layer otherwise avoids.
    /// </summary>
    public const string TestCollectEveryVariable = "NV_VFG_VK_TEST_GC_EVERY";

    /// <summary>
    /// A test setting: every this many presents the settings change, going round <see cref="TestCycleLength"/>
    /// variations of the ones that were loaded (as loaded; another multiplier; frame generation switched off; another
    /// quality).
    /// </summary>
    public const string TestCycleEveryVariable = "NV_VFG_VK_TEST_CYCLE_EVERY";

    public const int TestCycleLength = 4;

    private static readonly Lock StartLock = new();
    private static bool _started;

    /// <summary>0 when off.</summary>
    public static int TestCollectEvery { get; private set; }

    /// <summary>
    /// The settings every present reads: the defaults, the settings file, the game's profile and the environment,
    /// resolved once when the layer starts. Changes are published here (the menu, the hotkeys, <c>nvvfg ctl</c>).
    /// </summary>
    public static SnapshotPublisher<ResolvedSettings> Settings { get; private set; } = new(ResolvedSettings.Default);

    /// <summary>True when <see cref="EnvironmentOverrides.PassThroughVariable"/> says to do nothing.</summary>
    public static bool PassThrough { get; private set; }

    /// <summary>0, or how many presents there are between changes of the settings (<see cref="TestCycleEveryVariable"/>).</summary>
    public static int TestCycleEvery { get; private set; }

    private static ResolvedSettings[] _cycle = [];
    private static int _cycleAt;

    /// <summary>Where this process's settings and state are.</summary>
    public static SettingsPaths Paths { get; private set; } = SettingsPaths.From(static _ => null, false);

    /// <summary>
    /// Where NVIDIA's VFX SDK with Video Frame Generation was found when the layer started, and every place that was
    /// looked in: <c>NV_VFG_VK_SDK</c>, <c>sdk.path</c>, the copy <c>nvvfg install</c> made, NVIDIA's installer
    /// location. Nothing of it is loaded here.
    /// </summary>
    public static SdkSearch Sdk { get; private set; } = new(null, []);

    public static void EnsureStarted()
    {
        if (Volatile.Read(ref _started))
        {
            return;
        }

        lock (StartLock)
        {
            if (_started)
            {
                return;
            }

            try
            {
                Start(Environment.GetEnvironmentVariable, GameIdentity.ProcessPath(Environment.ProcessPath, CommandLine()));
            }
            finally
            {
                // Whatever happened, do not try again on every instance.
                Volatile.Write(ref _started, true);
            }
        }
    }

    /// <summary>The process's arguments as the kernel shows them, which is where a game under Wine has its name. Empty when they cannot be read.</summary>
    private static byte[] CommandLine()
    {
        try
        {
            return File.ReadAllBytes("/proc/self/cmdline");
        }
#pragma warning disable CA1031 // No command line is no reason to fail: the game is then known by its executable.
        catch (Exception)
#pragma warning restore CA1031
        {
            return [];
        }
    }

    /// <param name="environment">The process's environment.</param>
    /// <param name="processPath">The path the game is known by: under Wine, the Windows program's (<see cref="GameIdentity.ProcessPath"/>).</param>
    internal static void Start(Func<string, string?> environment, string? processPath)
    {
        var problems = new List<string>();
        var overrides = EnvironmentOverrides.Parse(environment, problems);
        var paths = SettingsPaths.From(environment, OperatingSystem.IsWindows());
        LayerLog.Start(paths.StateDirectory, overrides.LogToStderr);
        Paths = paths;

        TestCollectEvery = int.TryParse(environment(TestCollectEveryVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var every) && every > 0 ? every : 0;

        var game = GameIdentity.From(processPath, environment);
        var resolved = LoadSettings(paths, game, overrides, problems, out var file);
        Settings = new SnapshotPublisher<ResolvedSettings>(resolved);

        // What is changed while the game runs (nvvfg ctl, the hotkeys, the menu) is laid over the same sources and
        // published to the same place. Nothing is listened on or for until the game has a swapchain.
        LayerControl.Configure(new LiveSettings(file, paths.SettingsFile, game, overrides, Settings), overrides.MenuCapture);
        PassThrough = overrides.PassThrough;
        Sdk = FindSdk(overrides, resolved);

        var settings = resolved.Vfg;
        var version = typeof(LayerRuntime).Assembly.GetName().Version;
        LayerLog.Buffer.Write(LogLevel.Info, $"nv-vfg-vk {version?.ToString(3)} in {game.ExecutableName ?? "?"} ({game.SteamKey ?? "no Steam app id"}), {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        LayerLog.Buffer.Write(LogLevel.Info, $"settings: enabled={(settings.Enabled ? "on" : "off")} multiplier={settings.Multiplier} quality={EnumNames.Of(settings.Quality)} shot_change_detection={(settings.ShotChangeDetection ? "on" : "off")}");

        // A line each: a path may be long, and a line holds 240 bytes.
        if (Sdk.Location is { } sdk)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"sdk: {sdk.FeatureDirectory}, from {SdkLocator.Describe(sdk.Source)}");
        }
        else
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"sdk: not found: {VfgRefusal.NoSdk.Advice()}");
        }

        foreach (var tried in Sdk.Tried)
        {
            if (tried.Stated && tried.Missing is { } missing)
            {
                LayerLog.Buffer.Write(LogLevel.Warning, $"sdk: {tried.Directory}, from {SdkLocator.Describe(tried.Source)}, was not used: {missing}");
            }
        }

        foreach (var problem in problems)
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"{problem}");
        }

        if (TestCollectEvery > 0)
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"{TestCollectEveryVariable}={TestCollectEvery}: forcing a garbage collection every {TestCollectEvery} presents (a test setting)");
        }

        TestCycleEvery = int.TryParse(environment(TestCycleEveryVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var cycle) && cycle > 0 ? cycle : 0;
        if (TestCycleEvery > 0)
        {
            var other = settings.Multiplier == VfgLimits.MaxMultiplier ? VfgLimits.MinMultiplier : settings.Multiplier + 1;
            _cycle =
            [
                resolved,
                resolved with { Vfg = settings with { Multiplier = other } },
                resolved with { Vfg = settings with { Enabled = false } },
                resolved with { Vfg = settings with { Quality = settings.Quality == VfgQuality.High ? VfgQuality.Low : settings.Quality + 1 } },
            ];
            _cycleAt = 0;
            LayerLog.Buffer.Write(LogLevel.Warning, $"{TestCycleEveryVariable}={TestCycleEvery}: changing the settings every {TestCycleEvery} presents (a test setting)");
        }

        if (PassThrough)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"{EnvironmentOverrides.PassThroughVariable} is set: every swapchain is left as the game asks");
        }
    }

    /// <summary>
    /// The settings a game starts with. A settings file that cannot be read leaves the defaults, the profile and the
    /// environment in force and a sentence in the log: nothing here may stop the game.
    /// </summary>
    private static ResolvedSettings LoadSettings(SettingsPaths paths, GameIdentity game, EnvironmentOverrides overrides, List<string> problems, out SettingsFile file)
    {
        file = new SettingsFile();
        try
        {
            var loaded = SettingsStore.Load(paths.SettingsFile);
            if (loaded.Error is { } error)
            {
                problems.Add($"{paths.SettingsFile} was not used: {error}");
            }
            else
            {
                file = loaded.File;
            }
        }
#pragma warning disable CA1031 // Whatever reading a file can throw: the defaults apply.
        catch (Exception e)
#pragma warning restore CA1031
        {
            problems.Add($"{paths.SettingsFile} was not used: {e.Message}");
        }

        return SettingsResolver.Resolve(file, game, overrides, null, problems);
    }

    /// <summary>The SDK, looked for as <c>nvvfg doctor</c> looks for it. A search that fails finds nothing.</summary>
    private static SdkSearch FindSdk(EnvironmentOverrides overrides, ResolvedSettings resolved)
    {
        try
        {
            return SdkLocator.Find(overrides.SdkPath, resolved.SdkPath, Paths.InstalledSdkDirectory, AppContext.BaseDirectory, File.Exists);
        }
#pragma warning disable CA1031 // A path that cannot be looked at is an SDK that is not there.
        catch (Exception)
#pragma warning restore CA1031
        {
            return new SdkSearch(null, []);
        }
    }

    /// <summary>The next of the test settings (<see cref="TestCycleEveryVariable"/>).</summary>
    public static void TestCycleSettings()
    {
        var cycle = _cycle;
        if (cycle.Length != 0)
        {
            Settings.Publish(cycle[Interlocked.Increment(ref _cycleAt) % cycle.Length]);
        }
    }
}
