using System.Diagnostics;
using NvVfgVk.Core.Control;
using NvVfgVk.Core.Settings;
using NvVfgVk.Core.Tests.Control;

namespace NvVfgVk.Core.Tests.Cli;

/// <summary>
/// <c>nvvfg ctl</c> from its command line to a game and back: the command runs in-process against a made-up machine
/// whose state directory holds the sockets of made-up games, each a real <see cref="ControlServer"/> polled by a
/// thread as a game's presents would poll it.
/// </summary>
public class CtlCommandTests
{
    private const string LinuxOnly = "the control socket is for Linux only";

    private static FakeGame Game(FakeMachine machine, int processId, string executable = "vkcube", bool presents = true) =>
        new(machine.ControlDirectory, processId, new FakeControlTarget(machine.SettingsFile, new GameIdentity(executable, null)), presents);

    private static string LeaveStaleSocket(FakeMachine machine, int processId)
    {
        var path = ControlSockets.PathFor(machine.ControlDirectory, processId);
        StaleSocket.Leave(path);
        return path;
    }

    [Fact]
    public void Help_names_ctl()
    {
        var (exit, output, _) = new FakeMachine().Invoke("ctl", "--help");
        Assert.Equal(0, exit);
        Assert.Contains("nvvfg ctl list", output, StringComparison.Ordinal);
        Assert.Contains("nvvfg ctl [--pid <n>] set <name> <value>", output, StringComparison.Ordinal);
        Assert.Contains("nvvfg ctl [--pid <n>] save [--game]", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ctl")]
    [InlineData("ctl", "frobnicate")]
    [InlineData("ctl", "list", "extra")]
    [InlineData("ctl", "list", "--pid", "5")]
    [InlineData("ctl", "status", "extra")]
    [InlineData("ctl", "status", "--verbose", "1")]
    [InlineData("ctl", "--pid", "abc", "status")]
    [InlineData("ctl", "--pid", "0", "status")]
    [InlineData("ctl", "--pid", "-4", "status")]
    [InlineData("ctl", "--pid")]
    [InlineData("ctl", "get", "vfg.multiplyer")]
    [InlineData("ctl", "get", "vfg.multiplier", "vfg.quality")]
    [InlineData("ctl", "set")]
    [InlineData("ctl", "set", "vfg.multiplier")]
    [InlineData("ctl", "set", "vfg.multiplier", "3", "extra")]
    [InlineData("ctl", "set", "vfg.multiplier", "80")]
    [InlineData("ctl", "set", "vfg.multiplyer", "3")]
    [InlineData("ctl", "set", "hotkeys.menu", "F5")] // saved settings only: a running game does not take it
    [InlineData("ctl", "unset", "nope")]
    [InlineData("ctl", "unset", "sdk.path")]
    [InlineData("ctl", "toggle", "now")]
    [InlineData("ctl", "toggle", "--game")] // --game is save's
    [InlineData("ctl", "cycle-backend")]
    [InlineData("ctl", "menu", "sideways")]
    [InlineData("ctl", "menu", "open", "wide")]
    [InlineData("ctl", "save", "game")]
    [InlineData("ctl", "save", "--game=vkcube")] // the running game's profile: there is no name to give
    [InlineData("ctl", "dump-frame")] // nv-hdr-vk's, not this layer's
    public void Bad_command_lines_exit_2_with_one_message_before_any_game_is_asked(params string[] args)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);
        var (exit, output, error) = machine.Invoke(args);
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.StartsWith("nvvfg: ", error, StringComparison.Ordinal);
        Assert.EndsWith("Run 'nvvfg --help' for usage.\n", error, StringComparison.Ordinal);
        Assert.Equal(2, error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Empty(game.Target.Calls);
        Assert.Equal(ResolvedSettings.Default, game.Target.Current);
    }

    [Fact]
    public void A_mistake_is_answered_as_settings_set_answers_it()
    {
        var machine = new FakeMachine();
        var (_, _, forSettings) = machine.Invoke("settings", "set", "vfg.multiplier", "80");
        var (exit, _, forCtl) = machine.Invoke("ctl", "set", "vfg.multiplier", "80");
        Assert.Equal(2, exit);
        Assert.Equal(forSettings, forCtl);

        (_, _, forSettings) = machine.Invoke("settings", "unset", "vfg.multiplyer");
        (_, _, forCtl) = machine.Invoke("ctl", "get", "vfg.multiplyer");
        Assert.Equal(forSettings, forCtl);
        Assert.False(File.Exists(machine.SettingsFile));
    }

    [Fact]
    public void With_no_home_to_keep_sockets_under_there_is_no_control_channel_to_use()
    {
        var machine = new FakeMachine();
        machine.Environment.Remove("XDG_STATE_HOME");
        machine.Environment.Remove("HOME");
        foreach (var args in new string[][] { ["ctl", "list"], ["ctl", "status"], ["ctl", "--pid", "5", "toggle"] })
        {
            var (exit, output, error) = machine.Invoke(args);
            Assert.Equal(1, exit);
            Assert.Equal("", output);
            Assert.StartsWith("nvvfg: neither XDG_STATE_HOME nor HOME is set", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void With_no_game_running_it_says_so()
    {
        var machine = new FakeMachine();

        // Listing nothing is not a failure; asking a game that is not there is.
        var (exit, output, error) = machine.Invoke("ctl", "list");
        Assert.Equal((0, "", $"nvvfg: no game is running with nv-vfg-vk (no control socket in {machine.ControlDirectory}).\n"), (exit, output, error));

        foreach (var args in new string[][] { ["ctl", "status"], ["ctl", "toggle"], ["ctl", "set", "vfg.multiplier", "3"], ["ctl", "save", "--game"] })
        {
            (exit, output, error) = machine.Invoke(args);
            Assert.Equal((1, "", $"nvvfg: no game is running with nv-vfg-vk (no control socket in {machine.ControlDirectory}).\n"), (exit, output, error));
        }

        (exit, output, error) = machine.Invoke("ctl", "--pid", "4001", "status");
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.StartsWith("nvvfg: process 4001 is not a game running with nv-vfg-vk", error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(machine.StateHome)); // looking makes nothing
    }

    [Fact]
    public void One_running_game_needs_no_pid()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);

        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=none live=none swapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 swapchains=1\n", ""), machine.Invoke("ctl", "list"));
        Assert.Equal((0, "pid=4242\nexecutable=vkcube\nsteam_app_id=none\nprofile=none\nlive=none\nswapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0\nswapchains=1\n", ""), machine.Invoke("ctl", "status"));

        // set and unset say nothing when they worked, as 'nvvfg settings set' does.
        Assert.Equal((0, "", ""), machine.Invoke("ctl", "set", "vfg.multiplier", "3"));
        Assert.Equal((0, "", ""), machine.Invoke("ctl", "set", "vfg.quality", " high "));
        Assert.Equal(3, game.Target.Current.Vfg.Multiplier);
        Assert.Equal(VfgQuality.High, game.Target.Current.Vfg.Quality);
        Assert.Equal((0, "3\n", ""), machine.Invoke("ctl", "get", "vfg.multiplier"));
        Assert.Equal((0, "\n", ""), machine.Invoke("ctl", "get", "sdk.path"));

        var (exit, output, error) = machine.Invoke("ctl", "get");
        Assert.Equal((0, ""), (exit, error));
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(SettingsKeys.Names, lines.Select(l => l[..l.IndexOf('=', StringComparison.Ordinal)]));
        Assert.Contains("vfg.multiplier=3", lines);
        Assert.Contains("vfg.quality=high", lines);

        Assert.Equal((0, "off\n", ""), machine.Invoke("ctl", "toggle"));
        Assert.Equal((0, "on\n", ""), machine.Invoke("ctl", "toggle"));
        Assert.True(game.Target.Current.Vfg.Enabled);

        // The menu, as its hotkey works it: the answer is what it then is.
        Assert.Equal((0, "open\n", ""), machine.Invoke("ctl", "menu"));
        Assert.Equal((0, "open\n", ""), machine.Invoke("ctl", "menu", "open"));
        Assert.True(game.Target.MenuOpen);
        Assert.Equal((0, "closed\n", ""), machine.Invoke("ctl", "menu", "close"));
        Assert.False(game.Target.MenuOpen);

        Assert.Equal((0, "", ""), machine.Invoke("ctl", "unset", "vfg.quality"));
        Assert.Equal(VfgQuality.Medium, game.Target.Current.Vfg.Quality);
        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=none live=vfg.enabled,vfg.multiplier swapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 swapchains=1\n", ""), machine.Invoke("ctl", "list"));
        Assert.Equal((0, "", ""), machine.Invoke("ctl", "unset"));
        Assert.Equal(ResolvedSettings.Default, game.Target.Current);

        // The process can be named all the same, before or after the action.
        Assert.Equal((0, "2\n", ""), machine.Invoke("ctl", "--pid", "4001", "get", "vfg.multiplier"));
        Assert.Equal((0, "2\n", ""), machine.Invoke("ctl", "get", "vfg.multiplier", "--pid=4001"));
        (exit, _, error) = machine.Invoke("ctl", "--pid", "4002", "get", "vfg.multiplier");
        Assert.Equal(1, exit);
        Assert.StartsWith("nvvfg: process 4002 is not a game running with nv-vfg-vk", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_writes_what_settings_show_then_shows()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);

        Assert.Equal((0, "nothing to save: no setting has been changed\n", ""), machine.Invoke("ctl", "save"));
        Assert.False(File.Exists(machine.SettingsFile));

        machine.Invoke("ctl", "set", "vfg.multiplier", "3");
        Assert.Equal((0, $"saved vfg.multiplier to {machine.SettingsFile}\n", ""), machine.Invoke("ctl", "save"));
        machine.Invoke("ctl", "set", "vfg.shotChangeDetection", "on");
        machine.Invoke("ctl", "set", "vfg.quality", "high");
        Assert.Equal((0, $"saved vfg.quality, vfg.shotChangeDetection to {machine.SettingsFile} for vkcube\n", ""), machine.Invoke("ctl", "save", "--game"));
        Assert.Equal(["save()", "set(vfg.multiplier,3)", "save()", "set(vfg.shotChangeDetection,on)", "set(vfg.quality,high)", "save(game)"], game.Target.Calls);

        var (_, shown, _) = machine.Invoke("settings", "show");
        var everyGame = SettingsSerializer.Deserialize(shown);
        Assert.Equal(VfgSettings.Default with { Multiplier = 3 }, everyGame.Vfg.ApplyTo(default));
        Assert.True(everyGame.Games["vkcube"].ShotChangeDetection);
        Assert.Equal(VfgQuality.High, everyGame.Games["vkcube"].Quality);

        (_, shown, _) = machine.Invoke("settings", "show", "--game", "vkcube");
        Assert.Equal(game.Target.Current.Vfg, SettingsSerializer.Deserialize(shown).Vfg.ApplyTo(default));
        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=vkcube live=none swapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 swapchains=1\n", ""), machine.Invoke("ctl", "list"));
    }

    [Fact]
    public void What_the_game_refuses_is_exit_1_with_its_sentence()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, "{ } // mine\n");
        using var game = Game(machine, 4001);

        machine.Invoke("ctl", "set", "vfg.multiplier", "3");
        Assert.Equal((1, "", $"nvvfg: {machine.SettingsFile} was left as it is: it has comments, which saving would remove\n"), machine.Invoke("ctl", "save"));
        Assert.Equal("{ } // mine\n", File.ReadAllText(machine.SettingsFile));
    }

    [Fact]
    public void Several_running_games_are_listed_and_one_must_be_named()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var cube = Game(machine, 4001);
        using var game = Game(machine, 4002, "Game.exe");
        using var third = Game(machine, 37, "third");

        const string Listing =
            "pid=37 executable=third steam_app_id=none profile=none live=none swapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 swapchains=1\n" +
            "pid=4001 executable=vkcube steam_app_id=none profile=none live=none swapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 swapchains=1\n" +
            "pid=4002 executable=Game.exe steam_app_id=none profile=none live=none swapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 swapchains=1\n";
        Assert.Equal((0, Listing, ""), machine.Invoke("ctl", "list"));

        foreach (var args in new string[][] { ["ctl", "status"], ["ctl", "toggle"], ["ctl", "set", "vfg.multiplier", "3"], ["ctl", "save"] })
        {
            var (exit, output, error) = machine.Invoke(args);
            Assert.Equal(2, exit);
            Assert.Equal("", output);
            Assert.Equal("nvvfg: 3 games are running with nv-vfg-vk. Say which with --pid <n>:\n" + string.Concat(Listing.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => $"  {l}\n")), error);
        }

        Assert.All(cube.Target.Calls.Concat(game.Target.Calls).Concat(third.Target.Calls), call => Assert.Equal("status", call));

        Assert.Equal((0, "", ""), machine.Invoke("ctl", "--pid", "4002", "set", "vfg.multiplier", "3"));
        Assert.Equal((0, "off\n", ""), machine.Invoke("ctl", "toggle", "--pid", "37"));
        Assert.Equal(3, game.Target.Current.Vfg.Multiplier);
        Assert.Equal(2, cube.Target.Current.Vfg.Multiplier);
        Assert.False(third.Target.Current.Vfg.Enabled);
        Assert.True(cube.Target.Current.Vfg.Enabled);
        Assert.Equal((0, "3\n", ""), machine.Invoke("ctl", "--pid", "4002", "get", "vfg.multiplier"));
        Assert.Equal((0, "2\n", ""), machine.Invoke("ctl", "--pid", "4001", "get", "vfg.multiplier"));
    }

    [Fact]
    public void A_game_that_has_ended_is_no_longer_listed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var cube = Game(machine, 4001);
        using (Game(machine, 4002, "Game.exe"))
        {
            Assert.Equal(2, machine.Invoke("ctl", "status").Exit);
        }

        // It took its socket with it: the one that is left needs no --pid.
        Assert.Equal([(4001, cube.Server.SocketPath)], ControlSockets.Find(machine.ControlDirectory).ToArray());
        Assert.Equal((0, "on\n", ""), machine.Invoke("ctl", "get", "vfg.enabled"));
    }

    [Fact]
    public void A_stale_socket_is_removed_and_is_not_a_game()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);

        // Alone: there is no game.
        var machine = new FakeMachine();
        var stale = LeaveStaleSocket(machine, 4000);
        var (exit, output, error) = machine.Invoke("ctl", "status");
        Assert.Equal((1, "", "nvvfg: no game listens as process 4000 any more; the socket it left behind was removed.\n"), (exit, output, error));
        Assert.False(File.Exists(stale));

        stale = LeaveStaleSocket(machine, 4000);
        Assert.Equal((0, "", $"nvvfg: no game is running with nv-vfg-vk (no control socket in {machine.ControlDirectory}).\n"), machine.Invoke("ctl", "list"));
        Assert.False(File.Exists(stale));

        stale = LeaveStaleSocket(machine, 4000);
        (exit, _, error) = machine.Invoke("ctl", "--pid", "4000", "toggle");
        Assert.Equal((1, "nvvfg: no game listens as process 4000 any more; the socket it left behind was removed.\n"), (exit, error));
        Assert.False(File.Exists(stale));

        // Beside a game: the game is the only one, and is used without being named.
        var first = LeaveStaleSocket(machine, 4000);
        var second = LeaveStaleSocket(machine, 5000);
        File.WriteAllText(Path.Combine(machine.ControlDirectory, "6000.sock"), "not a socket at all");
        using var game = Game(machine, 4001);
        Assert.Equal((0, "off\n", ""), machine.Invoke("ctl", "toggle"));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.False(File.Exists(Path.Combine(machine.ControlDirectory, "6000.sock")));
        Assert.True(File.Exists(game.Server.SocketPath));
        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=none live=vfg.enabled swapchain=d1-s1 1920x1080 B8G8R8A8Unorm vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 swapchains=1\n", ""), machine.Invoke("ctl", "list"));
    }

    /// <summary>Several games that do not answer are given their time together, not one after another.</summary>
    [Fact]
    public void Three_games_that_do_not_answer_take_the_time_of_one()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine { ControlTimeout = TimeSpan.FromMilliseconds(600) };
        using var first = Game(machine, 4001, presents: false);
        using var second = Game(machine, 4002, presents: false);
        using var third = Game(machine, 4003, presents: false);

        var started = Stopwatch.GetTimestamp();
        var (exit, output, _) = machine.Invoke("ctl", "list");
        var took = Stopwatch.GetElapsedTime(started);
        Assert.Equal(0, exit);
        Assert.Equal(3, output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.All(output.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.Contains("not answering", line, StringComparison.Ordinal));
        Assert.True(took >= TimeSpan.FromMilliseconds(550), $"{took.TotalMilliseconds:F0} ms: they were not given their time");
        Assert.True(took < TimeSpan.FromMilliseconds(1150), $"{took.TotalMilliseconds:F0} ms for three games given 600 ms each: one after another");
    }

    [Fact]
    public void A_game_that_does_not_answer_is_reported_and_not_waited_for()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);

        // A game that is there and presents nothing: it takes the connection and never looks at it.
        var machine = new FakeMachine { ControlTimeout = TimeSpan.FromMilliseconds(150) };
        using var stuck = Game(machine, 4001, presents: false);
        const string NotAnswering = "nvvfg: process 4001 did not answer within 0.15 s. A game answers when it presents a frame: one that is loading, paused or minimised may not.\n";

        var started = Stopwatch.GetTimestamp();
        Assert.Equal((1, "", NotAnswering), machine.Invoke("ctl", "status"));
        Assert.Equal((1, "", NotAnswering), machine.Invoke("ctl", "--pid", "4001", "set", "vfg.multiplier", "3"));
        Assert.Equal((0, "pid=4001 not answering (a game answers when it presents a frame)\n", ""), machine.Invoke("ctl", "list"));
        Assert.True(File.Exists(stuck.Server.SocketPath)); // not answering is not gone
        Assert.Empty(stuck.Target.Calls);

        // The game presents at last. What the tool asked, and said was not answered, does not happen now.
        stuck.Server.Poll(stuck.Target, 0);
        stuck.Server.Poll(stuck.Target, 1_000_000);
        Assert.Empty(stuck.Target.Calls);
        Assert.Equal(ResolvedSettings.Default, stuck.Target.Current);

        // Beside a game that answers: both are listed, and the one that answers can be named and asked.
        using var game = Game(machine, 4002, "Game.exe");
        machine.ControlTimeout = TimeSpan.FromSeconds(60);
        Assert.Equal((0, "on\n", ""), machine.Invoke("ctl", "--pid", "4002", "get", "vfg.enabled"));

        // (Long enough for the one that answers to do so on a busy machine: this wait is for the one that does not.)
        machine.ControlTimeout = TimeSpan.FromSeconds(3);
        var (exit, output, error) = machine.Invoke("ctl", "toggle");
        Assert.Equal((2, ""), (exit, output));
        Assert.Contains("  pid=4001 not answering", error, StringComparison.Ordinal);
        Assert.Contains("  pid=4002 executable=Game.exe", error, StringComparison.Ordinal);

        // Each wait was the time given and no more (three of 0.15 s and one of 3 s, with room for a busy machine).
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void A_game_with_every_place_taken_says_busy()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);
        var clients = Enumerable.Range(0, ControlServer.MaxClients).Select(_ => new TestClient(game.Server.SocketPath)).ToList();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => game.Server.ClientCount == ControlServer.MaxClients, TimeSpan.FromMinutes(1)));
            Assert.Equal((1, "", "nvvfg: busy\n"), machine.Invoke("ctl", "toggle"));
            Assert.Empty(game.Target.Calls);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }
}
