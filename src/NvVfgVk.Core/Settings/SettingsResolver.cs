using System.Globalization;

namespace NvVfgVk.Core.Settings;

/// <summary>How the menu is drawn, resolved and clamped.</summary>
public readonly record struct OverlayOptions(float Scale, OverlayPosition Position, float BrightnessNits, float Opacity, float PointerScale = OverlaySettings.DefaultPointerScale);

/// <summary>
/// Everything a running game uses, worked out once from all the sources and then immutable. This is what
/// <see cref="Threading.SnapshotPublisher{T}"/> hands the present thread.
/// </summary>
public sealed record ResolvedSettings(
    VfgSettings Vfg,
    KeyChord MenuKey,
    KeyChord ToggleKey,
    OverlayOptions Overlay,
    string? SdkPath)
{
    /// <summary>The built-in defaults: what applies with no file, no profile and nothing in the environment.</summary>
    public static ResolvedSettings Default { get; } = SettingsResolver.Resolve(new SettingsFile(), GameIdentity.None, EnvironmentOverrides.None, null, null);

    /// <summary>The same settings with a different frame-generation snapshot (a live change).</summary>
    public ResolvedSettings WithVfg(in VfgSettings vfg) => this with { Vfg = vfg.Clamped(null) };
}

/// <summary>
/// Lays the sources of settings over each other, weakest first: built-in defaults, the file's global section, the
/// game's profile (by executable name, then by Steam app id), the environment, then live changes. The result is always
/// usable: out-of-range numbers are clamped and unusable values replaced by defaults, each with a sentence in the notes.
/// </summary>
public static class SettingsResolver
{
    public static ResolvedSettings Resolve(SettingsFile file, GameIdentity game, EnvironmentOverrides environment, VfgOverrides? live, ICollection<string>? notes)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(environment);

        return new ResolvedSettings(
            ResolveVfg(file, game, environment, live, notes),
            Chord(file.Hotkeys.Menu, HotkeySettings.DefaultMenu, "hotkeys.menu", notes),
            Chord(file.Hotkeys.Toggle, HotkeySettings.DefaultToggle, "hotkeys.toggle", notes),
            ResolveOverlay(file.Overlay, notes),
            environment.SdkPath ?? (string.IsNullOrWhiteSpace(file.Sdk.Path) ? null : file.Sdk.Path));
    }

    /// <summary>The frame-generation settings alone.</summary>
    public static VfgSettings ResolveVfg(SettingsFile file, GameIdentity game, EnvironmentOverrides environment, VfgOverrides? live, ICollection<string>? notes)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(environment);

        var settings = file.Vfg.ApplyTo(VfgSettings.Default);
        if (game.ExecutableName is { } executable && file.Games.TryGetValue(executable, out var byName))
        {
            settings = byName.ApplyTo(settings);
        }

        if (game.SteamKey is { } steam && file.Games.TryGetValue(steam, out var byAppId))
        {
            settings = byAppId.ApplyTo(settings);
        }

        settings = environment.Vfg.ApplyTo(settings);
        if (live is not null)
        {
            settings = live.ApplyTo(settings);
        }

        return settings.Clamped(notes);
    }

    private static KeyChord Chord(string? text, string fallback, string name, ICollection<string>? notes)
    {
        if (text is not null)
        {
            if (KeyChord.TryParse(text, out var stated))
            {
                return stated;
            }

            notes?.Add($"{name} '{text}' is not a key; using '{fallback}'");
        }

        return KeyChord.TryParse(fallback, out var chord) ? chord : KeyChord.Unbound;
    }

    private static OverlayOptions ResolveOverlay(OverlaySettings overlay, ICollection<string>? notes)
    {
        var brightness = overlay.BrightnessNits ?? OverlaySettings.DefaultBrightnessNits;
        if (!float.IsFinite(brightness) || brightness < 0f)
        {
            notes?.Add(string.Create(CultureInfo.InvariantCulture, $"overlay.brightnessNits {brightness} is not usable; using {OverlaySettings.DefaultBrightnessNits}"));
            brightness = OverlaySettings.DefaultBrightnessNits;
        }
        else if (brightness != 0f)
        {
            // 0 is "BT.2408's reference white"; any other value is a luminance and has a range.
            brightness = Clamp(brightness, OverlaySettings.MinBrightnessNits, OverlaySettings.MaxBrightnessNits, OverlaySettings.DefaultBrightnessNits, "overlay.brightnessNits", notes);
        }

        var position = overlay.Position ?? OverlaySettings.DefaultPosition;
        if (!Enum.IsDefined(position))
        {
            notes?.Add($"overlay.position is not a known value; using {EnumNames.Of(OverlaySettings.DefaultPosition)}");
            position = OverlaySettings.DefaultPosition;
        }

        return new OverlayOptions(
            Clamp(overlay.Scale ?? OverlaySettings.DefaultScale, OverlaySettings.MinScale, OverlaySettings.MaxScale, OverlaySettings.DefaultScale, "overlay.scale", notes),
            position,
            brightness,
            Clamp(overlay.Opacity ?? OverlaySettings.DefaultOpacity, OverlaySettings.MinOpacity, OverlaySettings.MaxOpacity, OverlaySettings.DefaultOpacity, "overlay.opacity", notes),
            Clamp(overlay.PointerScale ?? OverlaySettings.DefaultPointerScale, OverlaySettings.MinPointerScale, OverlaySettings.MaxPointerScale, OverlaySettings.DefaultPointerScale, "overlay.pointerScale", notes));
    }

    private static float Clamp(float value, float min, float max, float fallback, string name, ICollection<string>? notes)
    {
        if (!float.IsFinite(value))
        {
            notes?.Add(string.Create(CultureInfo.InvariantCulture, $"{name} is not a number; using {fallback}"));
            return fallback;
        }

        var clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            notes?.Add(string.Create(CultureInfo.InvariantCulture, $"{name} {value} is outside {min} to {max}; using {clamped}"));
        }

        return clamped;
    }
}
