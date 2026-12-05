using NvVfgVk.Core.Settings;

namespace NvVfgVk.Cli.Commands;

/// <summary>
/// Everything a command about the Vulkan layer (install, uninstall, doctor, settings, ctl) reaches outside itself:
/// where it writes, the environment, the directory the binary is in and the machine it asks questions of. The real one
/// is <see cref="Real"/>; tests build their own, so a command can be run in-process against a made-up machine.
/// </summary>
internal sealed class CliHost
{
    public required TextWriter Out { get; init; }

    public required TextWriter Error { get; init; }

    public required Func<string, string?> Environment { get; init; }

    public required ISystemProbe System { get; init; }

    /// <summary>The directory of the running binary: where a development checkout's SDK is searched upward from.</summary>
    public required string BaseDirectory { get; init; }

    public bool IsWindows { get; init; }

    /// <summary>
    /// The file of this program when the process is the program (<c>nvvfg</c>, published or built), so that it can be
    /// installed; null when something else is running its code (a test host, <c>dotnet nvvfg.dll</c>).
    /// </summary>
    public string? ProgramFile { get; init; }

    /// <summary>
    /// Reads one line that the person at the terminal types, in answer to a question; null at the end of the input.
    /// Null itself when standard input is not a terminal (a script, a pipe): then nothing is asked.
    /// </summary>
    public Func<string?>? Ask { get; init; }

    /// <summary>How long <c>nvvfg ctl</c> gives a running game to answer.</summary>
    public TimeSpan ControlTimeout { get; init; } = NvVfgVk.Core.Control.ControlClient.DefaultTimeout;

    public SettingsPaths Paths => SettingsPaths.From(Environment, IsWindows);

    public static CliHost Real(TextWriter output, TextWriter error) => new()
    {
        Out = output,
        Error = error,
        Environment = global::System.Environment.GetEnvironmentVariable,
        System = new RealSystemProbe(),
        BaseDirectory = AppContext.BaseDirectory,
        IsWindows = OperatingSystem.IsWindows(),
        ProgramFile = RunningProgram(),
        Ask = Console.IsInputRedirected ? null : Console.ReadLine,
    };

    /// <summary>This process's executable when it is <c>nvvfg</c> itself; null when it is a host running nvvfg's code.</summary>
    internal static string? RunningProgram() =>
        global::System.Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("nvvfg", StringComparison.Ordinal) ? self : null;
}
