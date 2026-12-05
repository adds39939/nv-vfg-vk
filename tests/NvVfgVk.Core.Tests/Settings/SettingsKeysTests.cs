using System.Text.Json;
using NvVfgVk.Core.Settings;

namespace NvVfgVk.Core.Tests.Settings;

public class SettingsKeysTests
{
    /// <summary>
    /// The table that names settings in text must cover exactly what the file can hold: a setting added to the file but
    /// not to the table could not be set from the command line or the environment, and the reverse would be a name
    /// that sets nothing.
    /// </summary>
    [Fact]
    public void The_table_names_exactly_what_the_file_holds()
    {
        var full = new SettingsFile
        {
            Vfg = VfgOverrides.From(VfgSettings.Default),
            Hotkeys = new HotkeySettings { Menu = "F1", Toggle = "F2" },
            Overlay = new OverlaySettings { Scale = 1, Position = OverlayPosition.Center, BrightnessNits = 100, Opacity = 1, PointerScale = 1.5f },
            Sdk = new SdkSettings { Path = "/x" },
        };
        using var document = JsonDocument.Parse(SettingsSerializer.Serialize(full));
        var inFile = new List<string>();
        foreach (var section in document.RootElement.EnumerateObject().Where(s => s.Name != "games"))
        {
            inFile.AddRange(section.Value.EnumerateObject().Select(p => $"{section.Name}.{p.Name}"));
        }

        Assert.Equal(inFile, SettingsKeys.Names);
        Assert.Equal(SettingsSerializer.PropertyNames(typeof(VfgOverrides)), SettingsKeys.Vfg.Select(k => k.Name));
        Assert.Equal(12, SettingsKeys.Names.Count);
    }

    [Fact]
    public void Environment_names_follow_the_setting_names_and_are_unique()
    {
        foreach (var key in SettingsKeys.Vfg)
        {
            // shotChangeDetection -> NV_VFG_VK_SHOT_CHANGE_DETECTION
            var expected = "NV_VFG_VK_" + string.Concat(key.Name.Select(c => char.IsUpper(c) ? "_" + c : char.ToUpperInvariant(c).ToString()));
            Assert.Equal(expected, key.EnvironmentName);
        }

        Assert.Equal(SettingsKeys.Vfg.Count, SettingsKeys.Vfg.Select(k => k.EnvironmentName).Distinct().Count());
    }

    [Fact]
    public void Every_setting_can_be_set_read_and_cleared_as_text()
    {
        var samples = new Dictionary<string, string>
        {
            ["enabled"] = "off",
            ["multiplier"] = "3",
            ["quality"] = "high",
            ["shotChangeDetection"] = "on",
        };
        foreach (var key in SettingsKeys.Vfg)
        {
            var target = new VfgOverrides();
            Assert.Null(key.Get(target));
            Assert.True(key.TrySet(target, samples[key.Name]), key.Name);
            Assert.Equal(samples[key.Name], key.Get(target));
            Assert.False(target.IsEmpty());
            key.Clear(target);
            Assert.True(target.IsEmpty(), key.Name);
        }
    }

    [Theory]
    [InlineData("multiplier", "1")]
    [InlineData("multiplier", "5")]
    [InlineData("multiplier", "3.0")]
    [InlineData("multiplier", "double")]
    [InlineData("multiplier", "")]
    [InlineData("enabled", "maybe")]
    [InlineData("enabled", "2")]
    [InlineData("quality", "ultra")]
    [InlineData("quality", "1")] // an enum by number
    [InlineData("quality", "low,high")]
    [InlineData("shotChangeDetection", "sometimes")]
    public void Unusable_text_is_refused_and_changes_nothing(string name, string value)
    {
        var key = SettingsKeys.Vfg.Single(k => k.Name == name);
        var target = new VfgOverrides();
        Assert.False(key.TrySet(target, value));
        Assert.True(target.IsEmpty());
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("ON", true)]
    [InlineData("Yes", true)]
    [InlineData(" on ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("off", false)]
    [InlineData("NO", false)]
    public void Booleans_are_read_the_usual_ways(string text, bool expected)
    {
        Assert.True(SettingText.TryBool(text, out var value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void Numbers_are_read_the_same_in_every_locale()
    {
        // The test host runs without culture data (InvariantGlobalization), so a decimal-comma culture is made by hand.
        var before = System.Globalization.CultureInfo.CurrentCulture;
        var comma = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = comma;
            Assert.Equal("0,5", 0.5.ToString(System.Globalization.CultureInfo.CurrentCulture));
            Assert.True(SettingText.TryFloat("0.25", out var value));
            Assert.Equal(0.25f, value);
            Assert.False(SettingText.TryFloat("0,25", out _));
            var file = new SettingsFile();
            Assert.Null(SettingsKeys.TrySet(file, null, "overlay.scale", "1.25"));
            Assert.Equal(1.25f, file.Overlay.Scale);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Set_and_unset_by_dotted_name()
    {
        var file = new SettingsFile();
        Assert.Null(SettingsKeys.TrySet(file, null, "vfg.multiplier", "3"));
        Assert.Null(SettingsKeys.TrySet(file, null, "hotkeys.menu", "ctrl+shift+f5"));
        Assert.Null(SettingsKeys.TrySet(file, null, "hotkeys.toggle", ""));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.scale", "1.5"));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.position", "bottomRight"));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.brightnessNits", "0"));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.opacity", "0.5"));
        var sdk = Path.Combine(Path.GetTempPath(), "opt", "sdk");
        Assert.Null(SettingsKeys.TrySet(file, null, "sdk.path", sdk));

        Assert.Equal(3, file.Vfg.Multiplier);
        Assert.Equal("Ctrl+Shift+F5", file.Hotkeys.Menu); // stored in the canonical spelling
        Assert.Equal("", file.Hotkeys.Toggle);
        Assert.Equal(1.5f, file.Overlay.Scale);
        Assert.Equal(OverlayPosition.BottomRight, file.Overlay.Position);
        Assert.Equal(0f, file.Overlay.BrightnessNits);
        Assert.Equal(0.5f, file.Overlay.Opacity);
        Assert.Equal(sdk, file.Sdk.Path);

        foreach (var name in SettingsKeys.Names)
        {
            Assert.Null(SettingsKeys.TryUnset(file, null, name));
        }

        Assert.Equal(SettingsSerializer.Serialize(new SettingsFile()), SettingsSerializer.Serialize(file));
    }

    [Theory]
    [InlineData("vfg.multiplier", "8", "'8' is not a value for vfg.multiplier: expected 2 to 4.")]
    [InlineData("vfg.quality", "ultra", "'ultra' is not a value for vfg.quality: expected low, medium, high.")]
    [InlineData("hotkeys.menu", "Shift+Banana", "'Shift+Banana' is not a value for hotkeys.menu: expected a key such as Shift+F8, or \"\" for none.")]
    [InlineData("overlay.scale", "9", "'9' is not a value for overlay.scale: expected 0.5 to 3.")]
    [InlineData("overlay.brightnessNits", "20", "'20' is not a value for overlay.brightnessNits: expected 0 (203 on an HDR picture, the white of SDR in HDR) or 80 to 500.")]
    [InlineData("overlay.position", "middle", "'middle' is not a value for overlay.position: expected topLeft, topRight, bottomLeft, bottomRight, center.")]
    [InlineData("sdk.path", "", "'' is not a value for sdk.path: expected a directory, as an absolute path.")]
    [InlineData("sdk.path", "lib", "'lib' is not a value for sdk.path: expected a directory, as an absolute path.")]
    public void A_refused_value_says_what_is_expected(string name, string value, string message)
    {
        var file = new SettingsFile();
        Assert.Equal(message, SettingsKeys.TrySet(file, null, name, value));
        Assert.Equal(SettingsSerializer.Serialize(new SettingsFile()), SettingsSerializer.Serialize(file));
    }

    [Fact]
    public void An_unknown_name_lists_the_known_ones()
    {
        var message = SettingsKeys.TrySet(new SettingsFile(), null, "vfg.multiplyer", "3");
        Assert.StartsWith("There is no setting 'vfg.multiplyer'. Settings: vfg.enabled, vfg.multiplier, vfg.quality, vfg.shotChangeDetection, hotkeys.menu", message, StringComparison.Ordinal);
        Assert.NotNull(SettingsKeys.TryUnset(new SettingsFile(), null, "multiplier"));
        Assert.NotNull(SettingsKeys.TrySet(new SettingsFile(), null, "vfg.", "1"));
        Assert.Null(SettingsKeys.Accepts("nope"));
        Assert.Equal("NV_VFG_VK_MULTIPLIER", SettingsKeys.EnvironmentName("vfg.multiplier"));
        Assert.Null(SettingsKeys.EnvironmentName("hotkeys.menu"));
        Assert.Null(SettingsKeys.EnvironmentName("nope"));
        Assert.Equal("2 to 4", SettingsKeys.Accepts("vfg.multiplier"));
    }

    [Fact]
    public void Per_game_settings_live_in_the_games_profile()
    {
        var file = new SettingsFile();
        Assert.Null(SettingsKeys.TrySet(file, "vkcube", "vfg.quality", "high"));
        Assert.Null(SettingsKeys.TrySet(file, "vkcube", "vfg.multiplier", "3"));
        Assert.True(file.Vfg.IsEmpty());
        Assert.Equal(VfgQuality.High, file.Games["vkcube"].Quality);
        Assert.Equal(3, file.Games["vkcube"].Multiplier);

        // A refused value must not leave an empty profile behind.
        Assert.NotNull(SettingsKeys.TrySet(file, "other", "vfg.multiplier", "1"));
        Assert.False(file.Games.ContainsKey("other"));

        Assert.Null(SettingsKeys.TryUnset(file, "vkcube", "vfg.quality"));
        Assert.True(file.Games.ContainsKey("vkcube"));
        Assert.Null(SettingsKeys.TryUnset(file, "vkcube", "vfg.multiplier"));
        Assert.False(file.Games.ContainsKey("vkcube")); // the last value gone, the profile goes
        Assert.Null(SettingsKeys.TryUnset(file, "never-there", "vfg.multiplier"));
    }

    [Fact]
    public void Only_frame_generation_settings_exist_per_game()
    {
        var file = new SettingsFile();
        Assert.Equal("hotkeys.menu cannot be set for one game: only the vfg. settings can.", SettingsKeys.TrySet(file, "vkcube", "hotkeys.menu", "F5"));
        Assert.NotNull(SettingsKeys.TryUnset(file, "vkcube", "sdk.path"));
        Assert.Empty(file.Games);
        Assert.Null(file.Hotkeys.Menu);
    }
}
