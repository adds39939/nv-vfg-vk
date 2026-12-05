using System.Globalization;
using System.Text;
using NvVfgVk.Core.Control;
using NvVfgVk.Core.Settings;

namespace NvVfgVk.Cli.Commands;

/// <summary>
/// <c>nvvfg ctl</c>: talk to a game that is running with the layer, over its control socket
/// (docs/control-protocol.md). What <c>set</c> changes lasts for that run of the game; <c>save</c> writes it to the
/// settings file, as <c>nvvfg settings set</c> would have.
/// </summary>
internal static class CtlCommand
{
    public const string CommandName = "ctl";

    /// <summary><c>--game</c> takes no value here: it says that <c>save</c> is for the running game's profile.</summary>
    public static readonly string[] Switches = ["game"];

    private const string Actions = "list, status, get, set, unset, toggle, save or menu";

    public static int Run(Arguments args, CliHost host)
    {
        var action = args.Required($"what to ask the running game: {Actions}");
        if (action == "list")
        {
            args.EnsureAllConsumed();
            return List(host);
        }

        // Everything about the command line is settled before a game is spoken to.
        var printText = false;
        string request;
        switch (action)
        {
            case "status":
                request = "status";
                break;

            case "get":
                {
                    var name = args.Next();
                    if (name is not null && SettingsKeys.Accepts(name) is null)
                    {
                        throw new UsageException(SettingsKeys.NoSuchSetting(name));
                    }

                    request = name is null ? "get" : $"get {name}";
                    printText = name is not null;
                    break;
                }

            case "set":
                {
                    var name = args.Required("the setting's name");
                    var value = args.Required($"a value for {name}");

                    // The game checks again; checked here first, a mistake is answered as 'nvvfg settings set' answers it.
                    if (SettingsKeys.TrySetLive(new VfgOverrides(), name, value) is { } problem)
                    {
                        throw new UsageException(problem);
                    }

                    request = $"set {name} {value.Trim()}";
                    break;
                }

            case "unset":
                {
                    var name = args.Next();
                    if (name is not null && SettingsKeys.TryUnsetLive(new VfgOverrides(), name) is { } problem)
                    {
                        throw new UsageException(problem);
                    }

                    request = name is null ? "unset" : $"unset {name}";
                    break;
                }

            case "toggle":
                request = "toggle";
                printText = true;
                break;

            case "save":
                request = args.Switch("game") ? "save game" : "save";
                printText = true;
                break;

            case "menu":
                {
                    var what = args.Next();
                    if (what is not (null or "open" or "close"))
                    {
                        throw new UsageException($"ctl menu takes 'open', 'close' or nothing, not '{what}'.");
                    }

                    request = what is null ? "menu" : $"menu {what}";
                    printText = true;
                    break;
                }

            default:
                throw new UsageException($"Unknown ctl action '{action}': expected {Actions}.");
        }

        var processId = ProcessId(args);
        args.EnsureAllConsumed();
        if (Encoding.UTF8.GetByteCount(request) >= ControlProtocol.MaxLineBytes || request.AsSpan().ContainsAnyInRange('\0', '\u001F'))
        {
            throw new UsageException($"That does not fit in one request: a line of at most {ControlProtocol.MaxLineBytes - 1} bytes.");
        }

        if (host.Paths.ControlDirectory is not { } directory)
        {
            return NoControlDirectory(host);
        }

        if (Select(directory, processId, host, out var game) is { } exit)
        {
            return exit;
        }

        var reply = ControlClient.Request(game.Path, request, host.ControlTimeout);
        switch (reply.Outcome)
        {
            case ControlOutcome.Answered when reply.Succeeded:
                foreach (var line in reply.Lines)
                {
                    host.Out.WriteLine(line);
                }

                if (printText && (reply.Text.Length > 0 || action == "get"))
                {
                    host.Out.WriteLine(reply.Text);
                }

                return CommandDispatcher.ExitOk;

            case ControlOutcome.Answered:
                host.Error.WriteLine($"nvvfg: {reply.Text}");
                return CommandDispatcher.ExitCheckFailed;

            case ControlOutcome.NoGame:
                host.Error.WriteLine(ControlSockets.RemoveStale(game.Path)
                    ? string.Create(CultureInfo.InvariantCulture, $"nvvfg: no game listens as process {game.ProcessId} any more; the socket it left behind was removed.")
                    : string.Create(CultureInfo.InvariantCulture, $"nvvfg: no game listened as process {game.ProcessId} a moment ago, and its socket is still there: a game may just have started under that number. Try again."));
                return CommandDispatcher.ExitCheckFailed;

            case ControlOutcome.NoAnswer:
                host.Error.WriteLine(NotAnswering(game.ProcessId, host));
                return CommandDispatcher.ExitCheckFailed;

            default:
                host.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"nvvfg: process {game.ProcessId}: {reply.Text}"));
                return CommandDispatcher.ExitCheckFailed;
        }
    }

    private static int List(CliHost host)
    {
        if (host.Paths.ControlDirectory is not { } directory)
        {
            return NoControlDirectory(host);
        }

        var games = ControlSockets.Running(directory, host.ControlTimeout);
        if (games.Count == 0)
        {
            host.Error.WriteLine(NoGame(directory));
        }

        foreach (var game in games)
        {
            host.Out.WriteLine(Describe(game));
        }

        return CommandDispatcher.ExitOk;
    }

    /// <summary>
    /// The game to speak to: the one named, or the only one there is. Returns null when <paramref name="game"/> is it,
    /// otherwise the exit code, having said why.
    /// </summary>
    private static int? Select(string directory, int? processId, CliHost host, out (int ProcessId, string Path) game)
    {
        if (processId is { } named)
        {
            game = (named, ControlSockets.PathFor(directory, named));
            if (File.Exists(game.Path))
            {
                return null;
            }

            host.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"nvvfg: process {named} is not a game running with nv-vfg-vk: there is no {game.Path}. 'nvvfg ctl list' shows the ones that are."));
            return CommandDispatcher.ExitCheckFailed;
        }

        game = default;
        var found = ControlSockets.Find(directory);
        if (found.Count == 1)
        {
            // Asked directly: if nothing is behind the socket, the request finds that out as well as a probe would.
            game = found[0];
            return null;
        }

        // Several files: which of them are games is only known by asking.
        var games = ControlSockets.Running(directory, host.ControlTimeout);
        switch (games.Count)
        {
            case 0:
                host.Error.WriteLine(NoGame(directory));
                return CommandDispatcher.ExitCheckFailed;

            case 1 when games[0].Status.Outcome == ControlOutcome.NoAnswer:
                // It has just been given its time: not twice.
                host.Error.WriteLine(NotAnswering(games[0].ProcessId, host));
                return CommandDispatcher.ExitCheckFailed;

            case 1:
                game = (games[0].ProcessId, games[0].SocketPath);
                return null;

            default:
                host.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"nvvfg: {games.Count} games are running with nv-vfg-vk. Say which with --pid <n>:"));
                foreach (var running in games)
                {
                    host.Error.WriteLine("  " + Describe(running));
                }

                return CommandDispatcher.ExitUsage;
        }
    }

    /// <summary>One game on one line: its process id, then what it says of itself.</summary>
    private static string Describe(RunningGame game)
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"pid={game.ProcessId}"));
        switch (game.Status.Outcome)
        {
            case ControlOutcome.Answered when game.Status.Succeeded:
                foreach (var line in game.Status.Lines)
                {
                    if (!line.StartsWith("pid=", StringComparison.Ordinal))
                    {
                        text.Append(' ').Append(line);
                    }
                }

                break;

            case ControlOutcome.NoAnswer:
                text.Append(" not answering (a game answers when it presents a frame)");
                break;

            default:
                text.Append(" no status: ").Append(game.Status.Text);
                break;
        }

        return text.ToString();
    }

    private static int? ProcessId(Arguments args)
    {
        if (args.Option("pid") is not { } text)
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) && processId > 0
            ? processId
            : throw new UsageException($"'{text}' is not a process id.");
    }

    private static int NoControlDirectory(CliHost host)
    {
        host.Error.WriteLine("nvvfg: neither XDG_STATE_HOME nor HOME is set, so there is no place for a game's control socket and none to look in.");
        return CommandDispatcher.ExitCheckFailed;
    }

    private static string NoGame(string directory) => $"nvvfg: no game is running with nv-vfg-vk (no control socket in {directory}).";

    private static string NotAnswering(int processId, CliHost host) => string.Create(
        CultureInfo.InvariantCulture,
        $"nvvfg: process {processId} did not answer within {host.ControlTimeout.TotalSeconds:0.###} s. A game answers when it presents a frame: one that is loading, paused or minimised may not.");
}
