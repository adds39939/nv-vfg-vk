using System.Text.Json;
using NvVfgVk.Core.Settings;

namespace NvVfgVk.Core.Tests.Settings;

public class SettingsSerializerTests
{
    private static SettingsFile Full()
    {
        var file = new SettingsFile
        {
            Vfg = VfgOverrides.From(new VfgSettings(false, 3, VfgQuality.High, true)),
            Hotkeys = new HotkeySettings { Menu = "Ctrl+Shift+F5", Toggle = "" },
            Overlay = new OverlaySettings { Scale = 1.5f, Position = OverlayPosition.BottomRight, BrightnessNits = 300f, Opacity = 0.5f },
            Sdk = new SdkSettings { Path = "/opt/nvidia/Vidéo FX" },
        };
        file.Games["Game.exe"] = new VfgOverrides { Multiplier = 4, Quality = VfgQuality.Low };
        file.Games["steam:1091500"] = new VfgOverrides { Enabled = false };
        return file;
    }

    [Fact]
    public void Round_trips_every_value()
    {
        var json = SettingsSerializer.Serialize(Full());
        var back = SettingsSerializer.Deserialize(json);
        Assert.Equal(json, SettingsSerializer.Serialize(back));

        Assert.Equal(new VfgSettings(false, 3, VfgQuality.High, true), back.Vfg.ApplyTo(VfgSettings.Default));
        Assert.Equal(["Game.exe", "steam:1091500"], back.Games.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(4, back.Games["Game.exe"].Multiplier);
        Assert.Equal(VfgQuality.Low, back.Games["Game.exe"].Quality);
        Assert.Null(back.Games["Game.exe"].ShotChangeDetection);
        Assert.False(back.Games["steam:1091500"].Enabled);
        Assert.Equal("Ctrl+Shift+F5", back.Hotkeys.Menu);
        Assert.Equal("", back.Hotkeys.Toggle);
        Assert.Equal(OverlayPosition.BottomRight, back.Overlay.Position);
        Assert.Equal(1.5f, back.Overlay.Scale);
        Assert.Equal("/opt/nvidia/Vidéo FX", back.Sdk.Path);
    }

    [Fact]
    public void Writes_what_a_person_would_type()
    {
        var json = SettingsSerializer.Serialize(Full());
        Assert.Contains("\"multiplier\": 3", json, StringComparison.Ordinal);
        Assert.Contains("\"quality\": \"high\"", json, StringComparison.Ordinal);
        Assert.Contains("\"shotChangeDetection\": true", json, StringComparison.Ordinal);
        Assert.Contains("\"position\": \"bottomRight\"", json, StringComparison.Ordinal);

        // No + for '+', no é for 'é', and nothing that is only for the program.
        Assert.Contains("\"menu\": \"Ctrl+Shift+F5\"", json, StringComparison.Ordinal);
        Assert.Contains("Vidéo FX", json, StringComparison.Ordinal);
        Assert.DoesNotContain("isEmpty", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", json, StringComparison.Ordinal);
    }

    [Fact]
    public void An_untouched_file_states_nothing()
    {
        var json = SettingsSerializer.Serialize(new SettingsFile());
        Assert.DoesNotContain("null", json, StringComparison.Ordinal);
        Assert.DoesNotContain("multiplier", json, StringComparison.Ordinal);
        Assert.DoesNotContain("menu", json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(["vfg", "games", "hotkeys", "overlay", "sdk"], document.RootElement.EnumerateObject().Select(p => p.Name));
        foreach (var section in document.RootElement.EnumerateObject())
        {
            Assert.Empty(section.Value.EnumerateObject());
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "vfg": {} }""")]
    [InlineData("""{ "games": {} }""")]
    public void Missing_parts_mean_the_defaults(string json)
    {
        var file = SettingsSerializer.Deserialize(json);
        Assert.True(file.Vfg.IsEmpty());
        Assert.Empty(file.Games);
        Assert.Null(file.Hotkeys.Menu);
        Assert.Null(file.Overlay.Scale);
        Assert.Null(file.Sdk.Path);
        Assert.Equal(ResolvedSettings.Default, SettingsResolver.Resolve(file, GameIdentity.None, EnvironmentOverrides.None, null, null));
    }

    [Fact]
    public void A_hand_written_file_may_have_comments_and_trailing_commas()
    {
        var file = SettingsSerializer.Deserialize(
            """
            {
              // three frames for each of the game's
              "vfg": { "multiplier": 3, /* inline */ "shotChangeDetection": false, },
              "games": { "vkcube": { "quality": "high" }, },
            }
            """);
        Assert.Equal(3, file.Vfg.Multiplier);
        Assert.False(file.Vfg.ShotChangeDetection);
        Assert.Equal(VfgQuality.High, file.Games["vkcube"].Quality);
    }

    [Theory]
    [InlineData("""{ "vfg": { "multiplyer": 3 } }""")] // misspelt
    [InlineData("""{ "multiplier": 3 }""")] // in the wrong place
    [InlineData("""{ "vfg": { "multiplier": 3, "multiplier": 4 } }""")] // twice
    [InlineData("""{ "vfg": null }""")]
    [InlineData("""{ "games": { "vkcube": null } }""")]
    [InlineData("""{ "games": null }""")] // System.Text.Json's own error for this is not a JsonException
    [InlineData("""{ "games": [] }""")]
    [InlineData("""{ "hotkeys": null }""")]
    [InlineData("""{ "overlay": { "opacity": 1e40 } }""")] // reads as infinity
    [InlineData("""{ "overlay": { "brightnessNits": -1e40 } }""")]
    [InlineData("""{ "overlay": { "scale": 1e39 } }""")]
    [InlineData("""{ "vfg": { "multiplier": 1e40 } }""")]
    [InlineData("""{ "vfg": { "multiplier": "3" } }""")] // a number as text
    [InlineData("""{ "vfg": { "multiplier": 800.5 } }""")]
    [InlineData("""{ "vfg": { "enabled": 1 } }""")]
    [InlineData("""{ "vfg": { "quality": 1 } }""")] // an enum by number
    [InlineData("""{ "vfg": { "quality": "auto" } }""")]
    [InlineData("""{ "vfg": { "quality": "low,high" } }""")]
    [InlineData("""{ "vfg": { "isEmpty": true } }""")]
    [InlineData("""{ "vfg": { "Multiplier": 3 } }""")] // names are case-sensitive
    [InlineData("""{ "overlay": { "position": "middle" } }""")]
    [InlineData("""{ "vfg": [] }""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("{")]
    public void Strict_reading_rejects(string json) => Assert.Throws<JsonException>(() => SettingsSerializer.Deserialize(json));

    [Fact]
    public void Null_for_a_value_means_the_default()
    {
        var file = SettingsSerializer.Deserialize("""{ "vfg": { "multiplier": null }, "hotkeys": { "menu": null }, "sdk": { "path": null } }""");
        Assert.Null(file.Vfg.Multiplier);
        Assert.Null(file.Hotkeys.Menu);
        Assert.Null(file.Sdk.Path);
    }

    [Fact]
    public void Lenient_reading_skips_and_names_unknown_properties_at_every_level()
    {
        var unknown = new List<string>();
        var file = SettingsSerializer.DeserializeLenient(
            """
            {
              "vfg": { "multiplier": 4, "multiplyer": 3, "tonemap": { "curve": "aces" } },
              "games": { "Game.exe": { "quality": "high", "vibrance": 3 } },
              "overlay": { "font": "mono" },
              "future": { "x": 1 },
              "sdk": { "path": "/sdk" }
            }
            """,
            unknown);

        Assert.Equal(["vfg.multiplyer", "vfg.tonemap", "games.Game.exe.vibrance", "overlay.font", "future"], unknown);
        Assert.Equal(4, file.Vfg.Multiplier);
        Assert.Equal(VfgQuality.High, file.Games["Game.exe"].Quality);
        Assert.Equal("/sdk", file.Sdk.Path);
    }

    [Fact]
    public void Lenient_reading_reports_nothing_for_a_file_this_version_wrote()
    {
        var unknown = new List<string>();
        SettingsSerializer.DeserializeLenient(SettingsSerializer.Serialize(Full()), unknown);
        Assert.Empty(unknown);
    }

    [Theory]
    [InlineData("""{ "vfg": { "multiplier": "3" } }""")]
    [InlineData("""{ "vfg": { "multiplier": 1, "multiplier": 2 } }""")]
    [InlineData("""{ "vfg": null }""")]
    [InlineData("""{ "games": { "g": null } }""")]
    [InlineData("""{ "games": null }""")]
    [InlineData("""{ "overlay": null }""")]
    [InlineData("""{ "overlay": { "opacity": 1e40 } }""")]
    [InlineData("""{ "vfg": { "quality": "auto" } }""")]
    [InlineData("not json")]
    public void Lenient_reading_is_still_strict_about_everything_else(string json) =>
        Assert.Throws<JsonException>(() => SettingsSerializer.DeserializeLenient(json, []));

    [Theory]
    [InlineData("""{ "vfg": { "multiplier": 3 } }""", false)]
    [InlineData("""{ "vfg": { "multiplier": 3, }, }""", false)] // trailing commas are not comments
    [InlineData("""{ "sdk": { "path": "/a//b /* not a comment */" } }""", false)]
    [InlineData("// top\n{ }", true)]
    [InlineData("""{ "vfg": { /* why */ "multiplier": 3 } }""", true)]
    [InlineData("{ }\n// trailing", true)]
    [InlineData("not json", false)]
    public void Comments_are_detected(string json, bool expected) => Assert.Equal(expected, SettingsSerializer.HasComments(json));

    /// <summary>A value built in code that the reader would refuse is refused when writing too, rather than written.</summary>
    [Fact]
    public void An_undefined_enum_value_is_not_written()
    {
        var file = new SettingsFile { Vfg = new VfgOverrides { Quality = (VfgQuality)7 } };
        Assert.Throws<JsonException>(() => SettingsSerializer.Serialize(file));
    }

    /// <summary>Out-of-range numbers are a resolver matter (clamped, with a note), not a parse error: an old file must still load.</summary>
    [Fact]
    public void Ranges_are_not_checked_when_parsing()
    {
        var file = SettingsSerializer.Deserialize("""{ "vfg": { "multiplier": 9000 } }""");
        Assert.Equal(9000, file.Vfg.Multiplier);
        var notes = new List<string>();
        Assert.Equal(4, SettingsResolver.ResolveVfg(file, GameIdentity.None, EnvironmentOverrides.None, null, notes).Multiplier);
        Assert.Single(notes);
    }
}
