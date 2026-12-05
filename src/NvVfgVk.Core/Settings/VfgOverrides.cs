namespace NvVfgVk.Core.Settings;

/// <summary>
/// A partial <see cref="VfgSettings"/>: each value is either stated or absent. The settings file's global section, a
/// game's profile, the <c>NV_VFG_VK_*</c> environment variables and live changes are all one of these, laid over the
/// defaults in that order.
/// </summary>
public sealed class VfgOverrides
{
    public bool? Enabled { get; set; }

    public int? Multiplier { get; set; }

    public VfgQuality? Quality { get; set; }

    public bool? ShotChangeDetection { get; set; }

    /// <summary>True when nothing is stated. A method, not a property, so that it is no part of the file's format.</summary>
    public bool IsEmpty() => Enabled is null && Multiplier is null && Quality is null && ShotChangeDetection is null;

    /// <summary>Every value stated, from a snapshot.</summary>
    public static VfgOverrides From(in VfgSettings settings) => new()
    {
        Enabled = settings.Enabled,
        Multiplier = settings.Multiplier,
        Quality = settings.Quality,
        ShotChangeDetection = settings.ShotChangeDetection,
    };

    /// <summary><paramref name="settings"/> with the stated values replaced. Values are taken as they are: clamp afterwards.</summary>
    public VfgSettings ApplyTo(in VfgSettings settings) => settings with
    {
        Enabled = Enabled ?? settings.Enabled,
        Multiplier = Multiplier ?? settings.Multiplier,
        Quality = Quality ?? settings.Quality,
        ShotChangeDetection = ShotChangeDetection ?? settings.ShotChangeDetection,
    };

    public VfgOverrides Clone() => (VfgOverrides)MemberwiseClone();
}
