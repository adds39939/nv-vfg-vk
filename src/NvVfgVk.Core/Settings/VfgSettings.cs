using System.Globalization;

namespace NvVfgVk.Core.Settings;

/// <summary>The ranges every frame-generation setting is held to.</summary>
public static class VfgLimits
{
    /// <summary>The fewest frames shown for each the game draws: one made between each two of the game's.</summary>
    public const int MinMultiplier = 2;

    /// <summary>The most: three made between each two.</summary>
    public const int MaxMultiplier = 4;
}

/// <summary>
/// One immutable snapshot of everything frame generation is told. The present thread reads it; writers publish a new
/// one.
/// </summary>
/// <param name="Enabled">Make frames at all. Off, the game's own frames are shown as it presents them.</param>
/// <param name="Multiplier">
/// How many frames are shown for each the game draws: <paramref name="Multiplier"/> - 1 are made between each two of
/// its frames, so 2 doubles the frame rate.
/// </param>
/// <param name="Quality">VFG's quality mode: higher costs more GPU time for each frame made.</param>
/// <param name="ShotChangeDetection">
/// VFG's own detection of a cut between two frames, where it shows a copy instead of a made frame. Games have fast
/// motion that it takes for cuts and few real cuts, so it is off unless asked for.
/// </param>
public readonly record struct VfgSettings(
    bool Enabled,
    int Multiplier,
    VfgQuality Quality,
    bool ShotChangeDetection)
{
    /// <summary>On, twice the game's frame rate, Medium, no shot-change detection.</summary>
    public static VfgSettings Default { get; } = new(
        Enabled: true,
        Multiplier: 2,
        Quality: VfgQuality.Medium,
        ShotChangeDetection: false);

    /// <summary>True when every value is inside <see cref="VfgLimits"/> and every enum is a defined value.</summary>
    public bool IsValid => this == Clamped(null);

    /// <summary>
    /// The same settings with every number brought inside <see cref="VfgLimits"/> and undefined enum values replaced
    /// by their defaults. Each change adds a sentence to <paramref name="notes"/>.
    /// </summary>
    public VfgSettings Clamped(ICollection<string>? notes)
    {
        var d = Default;
        return this with
        {
            Multiplier = Clamp(Multiplier, VfgLimits.MinMultiplier, VfgLimits.MaxMultiplier, "multiplier", notes),
            Quality = Defined(Quality, d.Quality, "quality", notes),
        };
    }

    private static int Clamp(int value, int min, int max, string name, ICollection<string>? notes)
    {
        var clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            notes?.Add(string.Create(CultureInfo.InvariantCulture, $"vfg.{name} {value} is outside {min} to {max}; using {clamped}"));
        }

        return clamped;
    }

    private static TEnum Defined<TEnum>(TEnum value, TEnum fallback, string name, ICollection<string>? notes)
        where TEnum : struct, Enum
    {
        if (Enum.IsDefined(value))
        {
            return value;
        }

        notes?.Add(string.Create(CultureInfo.InvariantCulture, $"vfg.{name} is not a known value; using {EnumNames.Of(fallback)}"));
        return fallback;
    }
}
