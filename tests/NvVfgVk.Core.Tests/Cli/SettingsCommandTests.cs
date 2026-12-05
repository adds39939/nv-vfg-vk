using System.Text.Json;
using NvVfgVk.Cli.Commands;
using NvVfgVk.Core.Settings;

namespace NvVfgVk.Core.Tests.Cli;

public class SettingsCommandTests
{
    [Fact]
    public void Help_version_and_no_arguments()
    {
        var machine = new FakeMachine();
        var (exit, output, error) = machine.Invoke("--help");
        Assert.Equal(0, exit);
        Assert.Contains("nvvfg doctor", output, StringComparison.Ordinal);
        Assert.Contains("nvvfg settings set", output, StringComparison.Ordinal);
        Assert.Equal("", error);

        (exit, output, _) = machine.Invoke();
        Assert.Equal(2, exit); // nothing asked for: usage, and not success
        Assert.Contains("nvvfg doctor", output, StringComparison.Ordinal);

        // Help is help wherever it is asked for, and does nothing else.
        foreach (var args in new string[][] { ["help"], ["-h"], ["settings", "--help"], ["doctor", "-h"], ["settings", "set", "vfg.multiplier", "3", "--help"] })
        {
            (exit, output, error) = machine.Invoke(args);
            Assert.Equal(0, exit);
            Assert.Contains("nvvfg doctor", output, StringComparison.Ordinal);
            Assert.Equal("", error);
        }

        Assert.False(File.Exists(machine.SettingsFile));

        (exit, output, _) = machine.Invoke("--version");
        Assert.Equal(0, exit);
        Assert.Matches(@"^nvvfg \d+\.\d+\.\d+", output);
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("settings")]
    [InlineData("settings", "frobnicate")]
    [InlineData("settings", "set")]
    [InlineData("settings", "set", "vfg.multiplier")]
    [InlineData("settings", "set", "vfg.multiplier", "3", "extra")]
    [InlineData("settings", "set", "vfg.multiplier", "80")]
    [InlineData("settings", "set", "vfg.multiplyer", "3")]
    [InlineData("settings", "set", "--game", "vkcube", "hotkeys.menu", "F5")]
    [InlineData("settings", "unset")]
    [InlineData("settings", "unset", "nope")]
    [InlineData("settings", "show", "--verbose", "1")]
    [InlineData("settings", "show", "--game")]
    [InlineData("settings", "show", "--game=")]
    [InlineData("settings", "show", "--game", "a", "--game", "b")]
    [InlineData("settings", "path", "extra")]
    [InlineData("settings", "path", "--game", "vkcube")] // an option the action does not take
    [InlineData("settings", "keys", "--settings", "/nonexistent")]
    [InlineData("settings", "show", "--game", "/usr/bin/vkcube")] // a profile is a file name, not a path
    [InlineData("settings", "set", "--game", "C:\\Games\\Game.exe", "vfg.multiplier", "3")]
    [InlineData("settings", "set", "--game", "steam:abc", "vfg.multiplier", "3")]
    [InlineData("settings", "set", "--game", "steam:0", "vfg.multiplier", "3")]
    [InlineData("settings", "set", "--game", " ", "vfg.multiplier", "3")]
    [InlineData("settings", "set", "sdk.path", "")]
    [InlineData("settings", "set", "vfg.multiplier", "--", "3", "4")]
    [InlineData("doctor", "extra")]
    [InlineData("doctor", "--fix", "1")]
    public void Bad_command_lines_exit_2_with_one_message_and_change_nothing(params string[] args)
    {
        var machine = new FakeMachine();
        var (exit, output, error) = machine.Invoke(args);
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.StartsWith("nvvfg: ", error, StringComparison.Ordinal);
        Assert.EndsWith("Run 'nvvfg --help' for usage.\n", error, StringComparison.Ordinal);
        Assert.Equal(2, error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.False(File.Exists(machine.SettingsFile));
    }

    [Fact]
    public void Path_is_under_the_xdg_config_home()
    {
        var machine = new FakeMachine();
        var (exit, output, _) = machine.Invoke("settings", "path");
        Assert.Equal(0, exit);
        Assert.Equal(machine.SettingsFile + "\n", output);

        (_, output, _) = machine.Invoke("settings", "path", "--settings", "/elsewhere/s.json");
        Assert.Equal("/elsewhere/s.json\n", output);
    }

    [Fact]
    public void No_home_is_a_usage_error_that_names_the_way_out()
    {
        var machine = new FakeMachine();
        machine.Environment.Clear();
        var (exit, _, error) = machine.Invoke("settings", "set", "vfg.multiplier", "3");
        Assert.Equal(2, exit);
        Assert.Contains("--settings <file>", error, StringComparison.Ordinal);

        // Showing still works: the defaults apply.
        (exit, var output, _) = machine.Invoke("settings", "show");
        Assert.Equal(0, exit);
        Assert.Contains("\"multiplier\": 2", output, StringComparison.Ordinal);
    }

    /// <summary>The sequence the CI smoke test runs against the NativeAOT binary.</summary>
    [Fact]
    public void Set_show_unset()
    {
        var machine = new FakeMachine();
        Assert.Equal((0, "", ""), machine.Invoke("settings", "set", "vfg.multiplier", "3"));
        Assert.Equal((0, "", ""), machine.Invoke("settings", "set", "--game", "vkcube", "vfg.quality", "high"));

        var saved = SettingsSerializer.Deserialize(File.ReadAllText(machine.SettingsFile));
        Assert.Equal(3, saved.Vfg.Multiplier);
        Assert.Null(saved.Vfg.ShotChangeDetection); // only what was stated is saved
        Assert.Equal(VfgQuality.High, saved.Games["vkcube"].Quality);

        var (exit, output, error) = machine.Invoke("settings", "show");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains("\"multiplier\": 3", output, StringComparison.Ordinal);
        Assert.Contains("\"quality\": \"medium\"", output, StringComparison.Ordinal);
        Assert.Contains("\"menu\": \"Shift+F8\"", output, StringComparison.Ordinal);
        Assert.Contains("\"vkcube\"", output, StringComparison.Ordinal);

        Assert.Equal((0, "", ""), machine.Invoke("settings", "unset", "vfg.multiplier"));
        (_, output, _) = machine.Invoke("settings", "show");
        Assert.Contains("\"multiplier\": 2", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_is_valid_settings_json_stating_every_value()
    {
        var machine = new FakeMachine();
        var (_, output, _) = machine.Invoke("settings", "show");
        var shown = SettingsSerializer.Deserialize(output); // strict: no unknown names
        Assert.Equal(VfgSettings.Default, shown.Vfg.ApplyTo(default));
        Assert.Equal("Shift+F8", shown.Hotkeys.Menu);
        Assert.Equal("Shift+F5", shown.Hotkeys.Toggle);
        Assert.Equal(0.9f, shown.Overlay.Opacity);
        using var document = JsonDocument.Parse(output);
        Assert.Equal(4, document.RootElement.GetProperty("vfg").EnumerateObject().Count());
    }

    [Fact]
    public void Show_for_a_game_folds_its_profile_in()
    {
        var machine = new FakeMachine();
        machine.Invoke("settings", "set", "vfg.multiplier", "3");
        machine.Invoke("settings", "set", "--game", "Game.exe", "vfg.multiplier", "3");
        machine.Invoke("settings", "set", "--game", "steam:42", "vfg.quality", "high");

        var (_, output, _) = machine.Invoke("settings", "show", "--game", "Game.exe");
        var shown = SettingsSerializer.Deserialize(output);
        Assert.Equal(3, shown.Vfg.Multiplier);
        Assert.Equal(VfgQuality.Medium, shown.Vfg.Quality);
        Assert.Empty(shown.Games);

        (_, output, _) = machine.Invoke("settings", "show", "--game=steam:42");
        shown = SettingsSerializer.Deserialize(output);
        Assert.Equal(3, shown.Vfg.Multiplier);
        Assert.Equal(VfgQuality.High, shown.Vfg.Quality);

        (_, output, _) = machine.Invoke("settings", "show", "--game", "Unknown.exe");
        Assert.Equal(3, SettingsSerializer.Deserialize(output).Vfg.Multiplier);
    }

    [Fact]
    public void Show_includes_the_environment_and_notes_what_it_could_not_use()
    {
        var machine = new FakeMachine();
        machine.Invoke("settings", "set", "vfg.multiplier", "3");
        machine.Environment["NV_VFG_VK_MULTIPLIER"] = "4";
        machine.Environment["NV_VFG_VK_QUALITY"] = "ultra";
        machine.Environment["NV_VFG_VK_SDK"] = "/from/env";

        var (exit, output, error) = machine.Invoke("settings", "show");
        Assert.Equal(0, exit);
        var shown = SettingsSerializer.Deserialize(output);
        Assert.Equal(4, shown.Vfg.Multiplier);
        Assert.Equal(VfgQuality.Medium, shown.Vfg.Quality);
        Assert.Equal("/from/env", shown.Sdk.Path);
        Assert.Equal("nvvfg: note: NV_VFG_VK_QUALITY=ultra ignored: expected low, medium, high\n", error);
    }

    [Fact]
    public void An_out_of_range_value_in_the_file_is_shown_clamped_with_a_note()
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, """{ "vfg": { "multiplier": 9000 } }""");
        var (exit, output, error) = machine.Invoke("settings", "show");
        Assert.Equal(0, exit);
        Assert.Contains("\"multiplier\": 4", output, StringComparison.Ordinal);
        Assert.Equal("nvvfg: note: vfg.multiplier 9000 is outside 2 to 4; using 4\n", error);
    }

    [Fact]
    public void An_unusable_file_is_reported_shown_as_defaults_and_never_overwritten()
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        const string Broken = "{ \"vfg\": { \"multiplier\": \"bright\" } }";
        File.WriteAllText(machine.SettingsFile, Broken);

        var (exit, output, error) = machine.Invoke("settings", "show");
        Assert.Equal(1, exit);
        Assert.Contains("\"multiplier\": 2", output, StringComparison.Ordinal);
        Assert.Contains("is not usable, so the defaults apply", error, StringComparison.Ordinal);

        (exit, output, error) = machine.Invoke("settings", "set", "vfg.quality", "high");
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.Contains("was left as it is", error, StringComparison.Ordinal);
        Assert.Equal(Broken, File.ReadAllText(machine.SettingsFile));

        (exit, _, _) = machine.Invoke("settings", "unset", "vfg.quality");
        Assert.Equal(1, exit);
        Assert.Equal(Broken, File.ReadAllText(machine.SettingsFile));
    }

    /// <summary>Saving rewrites the whole file, so a file with settings from a newer version is not saved over.</summary>
    [Fact]
    public void A_file_with_unknown_settings_is_read_but_not_rewritten()
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        const string Newer = """{ "vfg": { "multiplier": 3, "localDimming": true } }""";
        File.WriteAllText(machine.SettingsFile, Newer);

        var (exit, output, error) = machine.Invoke("settings", "show");
        Assert.Equal(0, exit);
        Assert.Contains("\"multiplier\": 3", output, StringComparison.Ordinal);
        Assert.Contains("vfg.localDimming", error, StringComparison.Ordinal);

        (exit, _, error) = machine.Invoke("settings", "set", "vfg.quality", "high");
        Assert.Equal(1, exit);
        Assert.Contains("vfg.localDimming", error, StringComparison.Ordinal);
        Assert.Equal(Newer, File.ReadAllText(machine.SettingsFile));
    }

    [Fact]
    public void Keys_lists_every_setting_with_what_it_takes()
    {
        var machine = new FakeMachine();
        var (exit, output, _) = machine.Invoke("settings", "keys");
        Assert.Equal(0, exit);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(SettingsKeys.Names.Count, lines.Length);
        Assert.Contains(lines, l => l.StartsWith("vfg.multiplier ", StringComparison.Ordinal) && l.EndsWith(" 2 to 4", StringComparison.Ordinal));

        // The variable that sets it for one launch is beside each name that has one, and is one the environment parser reads.
        foreach (var key in SettingsKeys.Vfg)
        {
            Assert.Contains(lines, l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var name, var variable, ..] && name == "vfg." + key.Name && variable == key.EnvironmentName);
        }

        Assert.Contains(lines, l => l.StartsWith("hotkeys.menu ", StringComparison.Ordinal) && !l.Contains("NV_VFG_VK_", StringComparison.Ordinal));
    }

    [Fact]
    public void An_exception_nobody_handled_becomes_one_line_and_exit_70()
    {
        var machine = new FakeMachine();
        var host = new CliHost
        {
            Out = machine.Out,
            Error = machine.Error,
            Environment = _ => throw new InvalidOperationException("boom\nsecond line"),
            System = machine,
            BaseDirectory = machine.BaseDirectory,
        };
        Assert.Equal(70, CommandDispatcher.Run(["settings", "show"], machine.Out, machine.Error, host));
        Assert.Equal("nvvfg: internal error: InvalidOperationException: boom second line" + Environment.NewLine, machine.Error.ToString());
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("Game.exe", "Game.exe", null)]
    [InlineData("steam:42", null, "42")]
    public void A_profile_name_is_an_executable_or_a_steam_app(string? name, string? executable, string? appId) =>
        Assert.Equal(new GameIdentity(executable, appId), SettingsCommand.Identity(name));

    /// <summary>A profile is saved under the name a running game is looked up by, or it would never apply.</summary>
    [Theory]
    [InlineData("Game.exe", "Game.exe")]
    [InlineData("My Game", "My Game")]
    [InlineData("steam:42", "steam:42")]
    [InlineData("Steam:42", "steam:42")]
    [InlineData("STEAM:0042", "steam:42")]
    public void Profile_names_are_normalised(string given, string saved)
    {
        Assert.Equal(saved, SettingsCommand.ProfileName(given));
        var machine = new FakeMachine();
        Assert.Equal(0, machine.Invoke("settings", "set", "--game", given, "vfg.multiplier", "3").Exit);
        Assert.Equal([saved], SettingsStore.Load(machine.SettingsFile).File.Games.Keys);

        // And it is the name that a game with that executable or app id resolves to.
        var identity = SettingsCommand.Identity(saved);
        Assert.Equal(3, SettingsResolver.ResolveVfg(SettingsStore.Load(machine.SettingsFile).File, identity, EnvironmentOverrides.None, null, null).Multiplier);
    }

    [Fact]
    public void Two_dashes_end_the_options()
    {
        var machine = new FakeMachine();
        Assert.Equal(0, machine.Invoke("settings", "set", "--game", "vkcube", "--", "vfg.multiplier", "3").Exit);
        Assert.Equal(3, SettingsStore.Load(machine.SettingsFile).File.Games["vkcube"].Multiplier);

        // After them even "--help" is a value: refused here as a key, not shown as help.
        var (exit, output, error) = machine.Invoke("settings", "set", "hotkeys.menu", "--", "--help");
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("'--help' is not a value for hotkeys.menu", error, StringComparison.Ordinal);
    }

    /// <summary>Comments are the user's text as much as the values are, and rewriting the file would drop them.</summary>
    [Fact]
    public void A_file_with_comments_is_read_but_not_rewritten()
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        const string Commented = "{\n  // two made frames for each of the game's\n  \"vfg\": { \"multiplier\": 3 /* keep */ }\n}\n";
        File.WriteAllText(machine.SettingsFile, Commented);

        var (exit, output, error) = machine.Invoke("settings", "show");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains("\"multiplier\": 3", output, StringComparison.Ordinal);

        (exit, output, error) = machine.Invoke("settings", "set", "vfg.quality", "high");
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.Contains("was left as it is: it has comments, which saving would remove", error, StringComparison.Ordinal);
        Assert.Equal(Commented, File.ReadAllText(machine.SettingsFile));

        (exit, _, _) = machine.Invoke("settings", "unset", "vfg.multiplier");
        Assert.Equal(1, exit);
        Assert.Equal(Commented, File.ReadAllText(machine.SettingsFile));

        // Another file can still be written.
        var other = Path.Combine(machine.Scratch, "other.json");
        Assert.Equal(0, machine.Invoke("settings", "set", "vfg.quality", "high", "--settings", other).Exit);
        Assert.Equal(VfgQuality.High, SettingsStore.Load(other).File.Vfg.Quality);
    }

    /// <summary>A file that cannot be written is an ordinary failure with a sentence about it, not an internal error.</summary>
    [Fact]
    public void A_file_that_cannot_be_written_is_reported_and_exits_1()
    {
        var machine = new FakeMachine();
        var directory = Path.Combine(machine.Scratch, "a-directory");
        Directory.CreateDirectory(directory);
        var (exit, output, error) = machine.Invoke("settings", "set", "vfg.multiplier", "3", "--settings", directory);
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.StartsWith($"nvvfg: {directory} could not be written: ", error, StringComparison.Ordinal);
        Assert.DoesNotContain("internal error", error, StringComparison.Ordinal);
        Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries));

        var file = Path.Combine(machine.Scratch, "a-file");
        File.WriteAllText(file, "x");
        (exit, _, error) = machine.Invoke("settings", "set", "vfg.multiplier", "3", "--settings", Path.Combine(file, "settings.json"));
        Assert.Equal(1, exit);
        Assert.Contains("could not be written", error, StringComparison.Ordinal);
    }

    /// <summary>A number too large to hold makes the file unusable (it could not be written back), and the tool says so instead of failing later.</summary>
    [Fact]
    public void A_number_too_large_to_hold_is_an_unusable_file_not_a_crash()
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        const string Huge = """{ "overlay": { "scale": 1e40 } }""";
        File.WriteAllText(machine.SettingsFile, Huge);
        Assert.Equal(1, machine.Invoke("settings", "show").Exit);
        var (exit, _, error) = machine.Invoke("settings", "set", "vfg.quality", "high");
        Assert.Equal(1, exit);
        Assert.Contains("overlay.scale is too large", error, StringComparison.Ordinal);
        Assert.Equal(Huge, File.ReadAllText(machine.SettingsFile));
    }

    [Theory]
    [InlineData("""{ "games": null }""")]
    [InlineData("""{ "hotkeys": null }""")]
    [InlineData("[]")]
    public void A_file_of_the_wrong_shape_never_becomes_an_internal_error(string content)
    {
        var machine = FakeMachine.Healthy();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, content);
        Assert.Equal(1, machine.Invoke("settings", "show").Exit);
        Assert.Equal(1, machine.Invoke("settings", "set", "vfg.quality", "high").Exit);
        Assert.Equal(1, machine.Invoke("doctor").Exit);
        Assert.Equal(content, File.ReadAllText(machine.SettingsFile));
    }

    /// <summary>A game's working directory is its own, so a path is saved in a form that means the same from anywhere.</summary>
    [Fact]
    public void An_sdk_path_is_saved_absolute()
    {
        var machine = new FakeMachine();
        Assert.Equal(0, machine.Invoke("settings", "set", "sdk.path", "lib").Exit);
        var saved = SettingsStore.Load(machine.SettingsFile).File.Sdk.Path;
        Assert.Equal(Path.GetFullPath("lib"), saved);
        Assert.True(Path.IsPathFullyQualified(saved!));
    }
}
