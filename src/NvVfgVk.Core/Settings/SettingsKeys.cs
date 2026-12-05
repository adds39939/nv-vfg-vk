using System.Globalization;

namespace NvVfgVk.Core.Settings;

/// <summary>
/// One frame-generation setting as text: its name in the file (<c>multiplier</c>), its environment variable
/// (<c>NV_VFG_VK_MULTIPLIER</c>), what values it takes, and how to set it from a string. The command line, the environment
/// and the control channel all go through this one table, so they accept the same values.
/// </summary>
public sealed class VfgKey
{
    private readonly Func<VfgOverrides, string, bool> _set;
    private readonly Action<VfgOverrides> _clear;
    private readonly Func<VfgOverrides, string?> _get;

    internal VfgKey(string name, string environmentName, string accepts, Func<VfgOverrides, string, bool> set, Action<VfgOverrides> clear, Func<VfgOverrides, string?> get)
    {
        Name = name;
        EnvironmentName = environmentName;
        Accepts = accepts;
        _set = set;
        _clear = clear;
        _get = get;
    }

    public string Name { get; }

    public string EnvironmentName { get; }

    /// <summary>The values taken, for a message: <c>2 to 4</c>, <c>on or off</c>, <c>low, medium, high</c>.</summary>
    public string Accepts { get; }

    /// <summary>States the value. False, changing nothing, when <paramref name="value"/> is not one this setting takes (out of range included).</summary>
    public bool TrySet(VfgOverrides target, string value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(value);
        return _set(target, value.Trim());
    }

    public void Clear(VfgOverrides target)
    {
        ArgumentNullException.ThrowIfNull(target);
        _clear(target);
    }

    /// <summary>The stated value as text, or null when it is not stated.</summary>
    public string? Get(VfgOverrides source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return _get(source);
    }
}

/// <summary>Every setting that can be named in text.</summary>
public static class SettingsKeys
{
    private const string OnOrOff = "on or off";

    /// <summary>The frame-generation settings, in the order the file writes them.</summary>
    public static IReadOnlyList<VfgKey> Vfg { get; } =
    [
        Bool("enabled", "NV_VFG_VK_ENABLED", static (o, v) => o.Enabled = v, static o => o.Enabled),
        Int("multiplier", "NV_VFG_VK_MULTIPLIER", VfgLimits.MinMultiplier, VfgLimits.MaxMultiplier, static (o, v) => o.Multiplier = v, static o => o.Multiplier),
        Enum<VfgQuality>("quality", "NV_VFG_VK_QUALITY", static (o, v) => o.Quality = v, static o => o.Quality),
        Bool("shotChangeDetection", "NV_VFG_VK_SHOT_CHANGE_DETECTION", static (o, v) => o.ShotChangeDetection = v, static o => o.ShotChangeDetection),
    ];

    /// <summary>The settings outside the <c>vfg</c> section, by dotted name. <c>Read</c> gives the value in force as <c>Set</c> takes it.</summary>
    private static readonly (string Name, string Accepts, Func<SettingsFile, string, bool> Set, Action<SettingsFile> Reset, Func<ResolvedSettings, string> Read)[] Other =
    [
        ("hotkeys.menu", "a key such as Shift+F8, or \"\" for none", static (f, v) => Chord(v, c => f.Hotkeys.Menu = c), static f => f.Hotkeys.Menu = null, static s => s.MenuKey.ToString()),
        ("hotkeys.toggle", "a key such as Shift+F5, or \"\" for none", static (f, v) => Chord(v, c => f.Hotkeys.Toggle = c), static f => f.Hotkeys.Toggle = null, static s => s.ToggleKey.ToString()),
        ("overlay.scale", Range(OverlaySettings.MinScale, OverlaySettings.MaxScale),
            static (f, v) => InRange(v, OverlaySettings.MinScale, OverlaySettings.MaxScale, out var x) && Do(() => f.Overlay.Scale = x),
            static f => f.Overlay.Scale = null,
            static s => Number(s.Overlay.Scale)),
        ("overlay.position", EnumNames.Choices<OverlayPosition>(),
            static (f, v) => EnumNames.TryParse<OverlayPosition>(v, out var x) && Do(() => f.Overlay.Position = x),
            static f => f.Overlay.Position = null,
            static s => EnumNames.Of(s.Overlay.Position)),
        ("overlay.brightnessNits", $"0 (203 on an HDR picture, the white of SDR in HDR) or {Range(OverlaySettings.MinBrightnessNits, OverlaySettings.MaxBrightnessNits)}",
            static (f, v) => (SettingText.TryFloat(v, out var x) && (x == 0f || (x >= OverlaySettings.MinBrightnessNits && x <= OverlaySettings.MaxBrightnessNits))) && Do(() => f.Overlay.BrightnessNits = x),
            static f => f.Overlay.BrightnessNits = null,
            static s => Number(s.Overlay.BrightnessNits)),
        ("overlay.opacity", Range(OverlaySettings.MinOpacity, OverlaySettings.MaxOpacity),
            static (f, v) => InRange(v, OverlaySettings.MinOpacity, OverlaySettings.MaxOpacity, out var x) && Do(() => f.Overlay.Opacity = x),
            static f => f.Overlay.Opacity = null,
            static s => Number(s.Overlay.Opacity)),
        ("overlay.pointerScale", $"{Range(OverlaySettings.MinPointerScale, OverlaySettings.MaxPointerScale)}: the display's scale, 1.5 where the desktop is at 150%",
            static (f, v) => InRange(v, OverlaySettings.MinPointerScale, OverlaySettings.MaxPointerScale, out var x) && Do(() => f.Overlay.PointerScale = x),
            static f => f.Overlay.PointerScale = null,
            static s => Number(s.Overlay.PointerScale)),
        ("sdk.path", "a directory, as an absolute path", static (f, v) => Path.IsPathFullyQualified(v) && Do(() => f.Sdk.Path = v), static f => f.Sdk.Path = null, static s => s.SdkPath ?? ""),
    ];

    /// <summary>Every dotted name: <c>vfg.multiplier</c>, <c>hotkeys.menu</c> ...</summary>
    public static IReadOnlyList<string> Names { get; } = BuildNames();

    /// <summary>The environment variable that sets a dotted name for one launch, or null when it has none.</summary>
    public static string? EnvironmentName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return FindVfg(name)?.EnvironmentName;
    }

    /// <summary>What values a dotted name takes, or null when there is no such setting.</summary>
    public static string? Accepts(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (FindVfg(name) is { } key)
        {
            return key.Accepts;
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                return other.Accepts;
            }
        }

        return null;
    }

    /// <summary>
    /// Sets one value in <paramref name="file"/>, in the profile of <paramref name="game"/> when one is named (only the
    /// <c>vfg.</c> settings exist per game). Returns null on success, otherwise the sentence to show the user.
    /// </summary>
    public static string? TrySet(SettingsFile file, string? game, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        if (FindVfg(name) is { } key)
        {
            var target = game is null ? file.Vfg : file.Games.TryGetValue(game, out var existing) ? existing : new VfgOverrides();
            if (!key.TrySet(target, value))
            {
                return $"'{value}' is not a value for {name}: expected {key.Accepts}.";
            }

            if (game is not null)
            {
                file.Games[game] = target;
            }

            return null;
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                return game is not null ? PerGameOnly(name)
                    : other.Set(file, value.Trim()) ? null
                    : $"'{value}' is not a value for {name}: expected {other.Accepts}.";
            }
        }

        return NoSuchSetting(name);
    }

    /// <summary>Returns one value to its default (for a game: to whatever the global settings say). Null on success.</summary>
    public static string? TryUnset(SettingsFile file, string? game, string name)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(name);

        if (FindVfg(name) is { } key)
        {
            if (game is null)
            {
                key.Clear(file.Vfg);
            }
            else if (file.Games.TryGetValue(game, out var profile))
            {
                key.Clear(profile);
                if (profile.IsEmpty())
                {
                    file.Games.Remove(game);
                }
            }

            return null;
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                if (game is not null)
                {
                    return PerGameOnly(name);
                }

                other.Reset(file);
                return null;
            }
        }

        return NoSuchSetting(name);
    }

    /// <summary>
    /// The value in force of one dotted name, as text that <see cref="TrySet(SettingsFile, string?, string, string)"/>
    /// takes; null when there is no such setting. A hotkey that is switched off and an SDK path that is not stated are
    /// the empty string.
    /// </summary>
    public static string? Read(ResolvedSettings settings, string name)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(name);

        if (FindVfg(name) is { } key)
        {
            return key.Get(VfgOverrides.From(settings.Vfg));
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                return other.Read(settings);
            }
        }

        return null;
    }

    /// <summary>
    /// States one value among the changes made to a running game, which are frame-generation settings only: the rest is read
    /// when a game starts. Returns null on success, otherwise the sentence to show the user.
    /// </summary>
    public static string? TrySetLive(VfgOverrides live, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        if (FindVfg(name) is { } key)
        {
            return key.TrySet(live, value) ? null : $"'{value}' is not a value for {name}: expected {key.Accepts}.";
        }

        return Accepts(name) is null ? NoSuchSetting(name) : NotLive(name);
    }

    /// <summary>Takes one value out of the changes made to a running game. Null on success, also when it was not among them.</summary>
    public static string? TryUnsetLive(VfgOverrides live, string name)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(name);

        if (FindVfg(name) is { } key)
        {
            key.Clear(live);
            return null;
        }

        return Accepts(name) is null ? NoSuchSetting(name) : NotLive(name);
    }

    private static VfgKey? FindVfg(string name)
    {
        const string Prefix = "vfg.";
        if (!name.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var key in Vfg)
        {
            if (name.AsSpan(Prefix.Length).SequenceEqual(key.Name))
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>The sentence for a name that is no setting's.</summary>
    public static string NoSuchSetting(string name) => $"There is no setting '{name}'. Settings: {string.Join(", ", Names)}.";

    private static string PerGameOnly(string name) => $"{name} cannot be set for one game: only the vfg. settings can.";

    private static string NotLive(string name) => $"{name} cannot be changed while a game runs: only the vfg. settings can. 'nvvfg settings set' saves it for the next start.";

    private static string[] BuildNames()
    {
        var names = new List<string>();
        foreach (var key in Vfg)
        {
            names.Add("vfg." + key.Name);
        }

        foreach (var other in Other)
        {
            names.Add(other.Name);
        }

        return [.. names];
    }

    private static VfgKey Bool(string name, string env, Action<VfgOverrides, bool?> set, Func<VfgOverrides, bool?> get) => new(
        name, env, OnOrOff,
        (o, v) => SettingText.TryBool(v, out var x) && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o) is { } x ? (x ? "on" : "off") : null);

    private static VfgKey Int(string name, string env, int min, int max, Action<VfgOverrides, int?> set, Func<VfgOverrides, int?> get) => new(
        name, env, string.Create(CultureInfo.InvariantCulture, $"{min} to {max}"),
        (o, v) => SettingText.TryInt(v, out var x) && x >= min && x <= max && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o)?.ToString(CultureInfo.InvariantCulture));

    private static VfgKey Float(string name, string env, float min, float max, Action<VfgOverrides, float?> set, Func<VfgOverrides, float?> get) => new(
        name, env, Range(min, max),
        (o, v) => InRange(v, min, max, out var x) && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o)?.ToString(CultureInfo.InvariantCulture));

    private static VfgKey Enum<TEnum>(string name, string env, Action<VfgOverrides, TEnum?> set, Func<VfgOverrides, TEnum?> get)
        where TEnum : struct, Enum => new(
        name, env, EnumNames.Choices<TEnum>(),
        (o, v) => EnumNames.TryParse<TEnum>(v, out var x) && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o) is { } x ? EnumNames.Of(x) : null);

    private static string Number(float value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Range(float min, float max) => string.Create(CultureInfo.InvariantCulture, $"{min} to {max}");

    private static bool InRange(string text, float min, float max, out float value) => SettingText.TryFloat(text, out value) && value >= min && value <= max;

    private static bool Chord(string text, Action<string> store)
    {
        if (!KeyChord.TryParse(text, out var chord))
        {
            return false;
        }

        store(chord.ToString());
        return true;
    }

    private static bool Do(Action action)
    {
        action();
        return true;
    }
}

/// <summary>Reading single values from text, the same way wherever text comes from. Culture-invariant.</summary>
internal static class SettingText
{
    /// <summary><c>1</c>, <c>true</c>, <c>on</c>, <c>yes</c> and <c>0</c>, <c>false</c>, <c>off</c>, <c>no</c>, in any letter case.</summary>
    public static bool TryBool(string? text, out bool value)
    {
        switch (text?.Trim().ToUpperInvariant())
        {
            case "1" or "TRUE" or "ON" or "YES":
                value = true;
                return true;
            case "0" or "FALSE" or "OFF" or "NO":
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    public static bool TryInt(string? text, out int value) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    /// <summary>A finite number.</summary>
    public static bool TryFloat(string? text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
