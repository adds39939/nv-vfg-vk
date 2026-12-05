using NvVfgVk.Core.Swapchains;

namespace NvVfgVk.Overlay;

/// <summary>
/// The numbers of the status block and page. The host fills them in before a frame of the menu, from the swapchain's
/// <see cref="VfgStatus"/> and its own counts; they cost it nothing to keep up to date. The words (the format, why frame
/// generation is not available) are in <see cref="MenuModel"/>.
/// </summary>
public struct MenuStatus : IEquatable<MenuStatus>
{
    /// <summary>The picture's size in pixels.</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>What frame generation is doing. <see cref="VfgState.Unavailable"/>: <see cref="MenuModel.Reason"/> says why.</summary>
    public VfgState Frames { get; set; }

    /// <summary>Frames shown for each the game renders, while <see cref="Frames"/> is <see cref="VfgState.Generating"/>.</summary>
    public int Multiplier { get; set; }

    /// <summary>Frames a second the game presents. 0: not known.</summary>
    public float GameFps { get; set; }

    /// <summary>Frames a second shown on the display, generated ones included. 0: not known.</summary>
    public float OutputFps { get; set; }

    /// <summary>How long generating one frame takes on the GPU, in milliseconds. 0: not known, or nothing is generated.</summary>
    public float GenerationMs { get; set; }

    /// <summary>What the layer adds to a present on the game's thread, at the median, in nanoseconds. 0: not known.</summary>
    public long PresentMedianNs { get; set; }

    /// <summary>The same at the 99th percentile.</summary>
    public long PresentHighNs { get; set; }

    /// <summary>The GPU memory the game's process has, in bytes. 0: not known.</summary>
    public long GpuMemoryBytes { get; set; }

    /// <summary>The numbers of <paramref name="status"/>, with the picture's size and the layer's own counts as they were.</summary>
    public readonly MenuStatus With(in VfgStatus status) => this with
    {
        Frames = status.State,
        Multiplier = status.Multiplier,
        GameFps = (float)status.GameFps,
        OutputFps = (float)status.OutputFps,
        GenerationMs = status.GenerationMs is { } ms ? (float)ms : 0f,
    };

    public static bool operator ==(MenuStatus left, MenuStatus right) => left.Equals(right);

    public static bool operator !=(MenuStatus left, MenuStatus right) => !left.Equals(right);

    public readonly bool Equals(MenuStatus other) =>
        Width == other.Width && Height == other.Height && Frames == other.Frames && Multiplier == other.Multiplier
        && GameFps.Equals(other.GameFps) && OutputFps.Equals(other.OutputFps) && GenerationMs.Equals(other.GenerationMs)
        && PresentMedianNs == other.PresentMedianNs && PresentHighNs == other.PresentHighNs && GpuMemoryBytes == other.GpuMemoryBytes;

    public override readonly bool Equals(object? obj) => obj is MenuStatus other && Equals(other);

    public override readonly int GetHashCode()
    {
        var hash = default(HashCode);
        hash.Add(Width);
        hash.Add(Height);
        hash.Add(Frames);
        hash.Add(Multiplier);
        hash.Add(GameFps);
        hash.Add(OutputFps);
        hash.Add(GenerationMs);
        hash.Add(PresentMedianNs);
        hash.Add(PresentHighNs);
        hash.Add(GpuMemoryBytes);
        return hash.ToHashCode();
    }
}
