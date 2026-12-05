using System.Text.Json.Serialization;

namespace NvVfgVk.Core.Settings;

/// <summary>VFG's quality mode, from the cheapest to the best and dearest.</summary>
[JsonConverter(typeof(EnumCamelNameConverter<VfgQuality>))]
public enum VfgQuality
{
    Low = 0,
    Medium = 1,
    High = 2,
}

/// <summary>Where the menu sits on the picture.</summary>
[JsonConverter(typeof(EnumCamelNameConverter<OverlayPosition>))]
public enum OverlayPosition
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3,
    Center = 4,
}
