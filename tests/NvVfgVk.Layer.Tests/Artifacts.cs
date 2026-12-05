using System.Diagnostics;
using System.Globalization;
using NvVfgVk.Core.Install;
using NvVfgVk.Tests.Shared;

namespace NvVfgVk.Layer.Tests;

/// <summary>
/// What the layer's tests run: the layer, the test host and <c>nvvfg</c>, published with NativeAOT
/// (<c>dotnet publish src/NvVfgVk.Layer -c Release -r linux-x64</c>, likewise <c>src/NvVfgVk.TestHost</c> and
/// <c>src/NvVfgVk.Cli</c>). A test whose files are not there is skipped with the command that makes them, unless
/// <c>NV_VFG_VK_TEST_REQUIRE_ARTIFACTS=1</c> says they must be there; one older than its sources fails, so that a change
/// cannot pass against what was published before it.
/// </summary>
internal static class Artifacts
{
    public static string RepositoryRoot { get; } = FindRoot();

    public static string Layer => Published("NvVfgVk.Layer", LayerInstall.LibraryFileName);

    public static string TestHost => Published("NvVfgVk.TestHost", "nvvfg-testhost");

    public static string Cli => Published("NvVfgVk.Cli", "nvvfg");

    private static bool Required => Environment.GetEnvironmentVariable("NV_VFG_VK_TEST_REQUIRE_ARTIFACTS") == "1";

    public static void NeedLayer()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the layer is a Linux library");
        Need(Layer, "dotnet publish src/NvVfgVk.Layer -c Release -r linux-x64",
            "src/NvVfgVk.Layer", "src/NvVfgVk.Generation", "src/NvVfgVk.Vfx", "src/NvVfgVk.Cuda", "src/NvVfgVk.Overlay", "src/NvVfgVk.Input", "src/NvVfgVk.Vulkan", "src/NvVfgVk.Core");
    }

    public static void NeedTestHost() =>
        Need(TestHost, "dotnet publish src/NvVfgVk.TestHost -c Release -r linux-x64", "src/NvVfgVk.TestHost");

    public static void NeedCli() =>
        Need(Cli, "dotnet publish src/NvVfgVk.Cli -c Release -r linux-x64", "src/NvVfgVk.Cli", "src/NvVfgVk.Core");

    /// <summary>
    /// A made-up <c>XDG_DATA_HOME</c> with the layer's manifest where the loader looks for a user's implicit layers:
    /// the layer is never installed to be tested.
    /// </summary>
    public static string DataHomeWithLayer()
    {
        var home = Path.Combine(IsolatedSettings.Directory, "loader-data");
        var directory = Path.Combine(home, "vulkan", "implicit_layer.d");
        Directory.CreateDirectory(directory);
        var template = File.ReadAllText(Path.Combine(RepositoryRoot, "native", "layer", "nvvfgvk.json.in"));
        File.WriteAllText(Path.Combine(directory, LayerInstall.ManifestFileName), LayerInstall.RenderManifest(template, Layer));
        return home;
    }

    /// <summary>A made-up <c>XDG_CONFIG_HOME</c> with nothing in it.</summary>
    public static string EmptyConfigHome()
    {
        var home = Path.Combine(IsolatedSettings.Directory, "loader-config");
        Directory.CreateDirectory(home);
        return home;
    }

    /// <summary>Starts a program with its output read as it comes. The caller waits for it and disposes it.</summary>
    public static Process Start(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string?> environment)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        return Process.Start(start) ?? throw new InvalidOperationException($"{fileName} did not start");
    }

    /// <summary>Runs a program to its end and returns what it printed. One still running at the timeout is killed and fails the test.</summary>
    public static ProgramResult Run(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string?> environment, int timeoutSeconds = 120)
    {
        using var process = Start(fileName, arguments, environment);
        return Finish(process, fileName, timeoutSeconds);
    }

    /// <summary>Waits for a program started with <see cref="Start"/> and returns what it printed.</summary>
    public static ProgramResult Finish(Process process, string fileName, int timeoutSeconds)
    {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"{Path.GetFileName(fileName)} was still running after {timeoutSeconds} s");
        }

        process.WaitForExit();
        return new ProgramResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static string Published(string project, string file) =>
        Path.Combine(RepositoryRoot, "artifacts", "publish", project, "release_linux-x64", file);

    private static void Need(string path, string howToBuild, params ReadOnlySpan<string> sources)
    {
        if (!File.Exists(path))
        {
            var why = $"{Path.GetRelativePath(RepositoryRoot, path)} is not built: {howToBuild}";
            Assert.False(Required, why);
            Assert.Skip(why);
        }

        var built = File.GetLastWriteTimeUtc(path);
        foreach (var source in sources)
        {
            if (NewerThan(built, Path.Combine(RepositoryRoot, source)) is { } newer)
            {
                Assert.Fail($"{Path.GetRelativePath(RepositoryRoot, path)} is older than {Path.GetRelativePath(RepositoryRoot, newer)}: build it again with {howToBuild}");
            }
        }
    }

    private static string? NewerThan(DateTime built, string source)
    {
        if (!Directory.Exists(source))
        {
            return null;
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var isSource = Path.GetExtension(file) is ".cs" or ".csproj" or ".props" or ".in";
            var isOutput = file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
            if (isSource && !isOutput && File.GetLastWriteTimeUtc(file) > built)
            {
                return file;
            }
        }

        return null;
    }

    private static string FindRoot()
    {
        for (var directory = AppContext.BaseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "NvVfgVk.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException("The tests are not running from inside the repository.");
    }
}

/// <summary>What a program printed and how it ended.</summary>
internal sealed record ProgramResult(int ExitCode, string Output, string Error)
{
    /// <summary>Every <c>name=value</c> in the text, the last value winning.</summary>
    public static Dictionary<string, string> Values(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = word.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                values[word[..equals]] = word[(equals + 1)..];
            }
        }

        return values;
    }

    /// <summary>Every value of <c>name=</c> in the text, in order.</summary>
    public static List<long> All(string text, string name)
    {
        var found = new List<long>();
        foreach (var word in text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.StartsWith(name + "=", StringComparison.Ordinal) && long.TryParse(word.AsSpan(name.Length + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                found.Add(value);
            }
        }

        return found;
    }

    public static long Number(Dictionary<string, string> values, string name)
    {
        Assert.True(values.TryGetValue(name, out var text), $"no {name} in the output");
        return long.Parse(text!, CultureInfo.InvariantCulture);
    }
}
