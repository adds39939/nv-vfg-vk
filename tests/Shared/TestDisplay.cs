using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace NvVfgVk.TestSupport;

/// <summary>
/// The windows the tests open go to one display, whichever screen has the focus: their own, and those of the commands
/// and programs they start (nvvfg, the layer's test host). The display is the one with the highest refresh rate, which
/// the cadence tests want anyway, unless <c>NV_VFG_VK_DISPLAY</c> names another (part of its connector, maker or model
/// name, e.g. "ASUS" or "DP-3").
/// </summary>
/// <remarks>
/// Wayland lets no client place its window, and KWin puts a new one on the screen with the focus. So on KDE each test
/// process loads a KWin script (over D-Bus, for as long as it runs) that moves windows whose title starts with
/// "nv-vfg-vk" or "nvvfg" to that display as they appear. The script is unloaded when the process exits; one left by
/// a killed process moves only such windows, and goes when KWin restarts. Elsewhere the variable is still set: the
/// windows ask SDL for that display, which X11 honours.
/// </remarks>
internal static class TestDisplay
{
    public const string Variable = "NV_VFG_VK_DISPLAY";

    [ModuleInitializer]
    internal static void Choose()
    {
        var wanted = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(wanted))
        {
            wanted = "fastest";
            Environment.SetEnvironmentVariable(Variable, wanted);
        }

        try
        {
            MoveWindowsOnKWin(wanted);
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            // Not on KDE as it looks, or KWin would not take the script: windows open where KWin puts them.
        }
    }

    private static void MoveWindowsOnKWin(string wanted)
    {
        if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null
            || !(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty).Contains("KDE", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // KWin's scripts see each output's connector, maker and model, but not its refresh rate: the fastest is found here.
        var connector = string.Equals(wanted, "fastest", StringComparison.OrdinalIgnoreCase) ? FastestOutput() : string.Empty;
        if (connector is null)
        {
            return;
        }

        var plugin = $"nvvfg-test-display-{Environment.ProcessId}";
        var path = Path.Combine(Path.GetTempPath(), plugin + ".js");
        File.WriteAllText(path, Script(connector, connector.Length > 0 ? string.Empty : wanted.ToLowerInvariant()));
        if (Run("dbus-send", "--session", "--print-reply=literal", "--dest=org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting.loadScript", $"string:{path}", $"string:{plugin}") is null)
        {
            File.Delete(path);
            return;
        }

        _ = Run("dbus-send", "--session", "--print-reply=literal", "--dest=org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting.start");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            _ = Run("dbus-send", "--session", "--print-reply=literal", "--dest=org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting.unloadScript", $"string:{plugin}");
            File.Delete(path);
        };
    }

    /// <summary>The connector of the enabled output with the highest refresh rate (kscreen-doctor's JSON), or null.</summary>
    private static string? FastestOutput()
    {
        var json = Run("kscreen-doctor", "-j");
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        string? best = null;
        var bestHz = 0.0;
        foreach (var output in document.RootElement.GetProperty("outputs").EnumerateArray())
        {
            if (!output.GetProperty("enabled").GetBoolean() || !output.TryGetProperty("currentModeId", out var current))
            {
                continue;
            }

            foreach (var mode in output.GetProperty("modes").EnumerateArray())
            {
                if (mode.GetProperty("id").ToString() == current.ToString() && mode.GetProperty("refreshRate").GetDouble() > bestHz)
                {
                    bestHz = mode.GetProperty("refreshRate").GetDouble();
                    best = output.GetProperty("name").GetString();
                }
            }
        }

        return best;
    }

    private static string Script(string connector, string wanted) => $$"""
        const connector = {{JsonSerializer.Serialize(connector)}};
        const wanted = {{JsonSerializer.Serialize(wanted)}};
        function target() {
            for (const output of workspace.screens) {
                const name = (output.name + " " + output.manufacturer + " " + output.model).toLowerCase();
                if (connector ? output.name === connector : name.includes(wanted)) {
                    return output;
                }
            }
            return null;
        }
        function place(window) {
            const caption = window.caption || "";
            if (!caption.startsWith("nv-vfg-vk") && !caption.startsWith("nvvfg")) {
                return;
            }
            const output = target();
            if (!output) {
                print("nvvfg-test-display: " + caption + " left on " + (window.output ? window.output.name : "?") + ": no output " + (connector || wanted));
            } else if (window.output !== output) {
                print("nvvfg-test-display: " + caption + " to " + output.name);
                workspace.sendClientToScreen(window, output);
            } else {
                print("nvvfg-test-display: " + caption + " on " + output.name);
            }
        }
        print("nvvfg-test-display: loaded, windows go to " + (connector || wanted));
        workspace.windowAdded.connect(function (window) {
            place(window);
            window.captionChanged.connect(function () { place(window); });
        });
        """;

    /// <summary>A program's standard output, or null when it is missing, fails, or takes over five seconds.</summary>
    private static string? Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
        if (process is null)
        {
            return null;
        }

        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000))
        {
            process.Kill();
            return null;
        }

        return process.ExitCode == 0 ? output.Result : null;
    }
}
