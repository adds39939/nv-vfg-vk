using NvVfgVk.Vfx;

namespace NvVfgVk.Generation;

/// <summary>
/// What a frame-generation swapchain is told, read again for every frame the game presents: the layer's settings as
/// they are at that moment (the menu, a hotkey or <c>nvvfg ctl</c> may have changed them).
/// </summary>
/// <param name="Enabled">Make frames at all. Off, the game's frames are shown as they come.</param>
/// <param name="Multiplier">Frames shown for each frame the game draws: 2 makes one between each two, 4 makes three.</param>
/// <param name="Mode">VFG's quality. Changing it loads VFG again; the game's frames are shown alone meanwhile.</param>
/// <param name="ShotChangeDetection">
/// VFG's automatic shot-change detection: on, VFG shows the real frame instead of one made between two it takes for a
/// cut, which fast motion in a game often is. Changing it loads VFG again.
/// </param>
public readonly record struct GenerationOptions(bool Enabled, int Multiplier, VfgMode Mode, bool ShotChangeDetection)
{
    public const int MinMultiplier = 2;
    public const int MaxMultiplier = 4;

    public static GenerationOptions Default { get; } = new(true, 2, VfgMode.Medium, false);

    /// <summary><see cref="Multiplier"/> inside <see cref="MinMultiplier"/> to <see cref="MaxMultiplier"/>.</summary>
    public int ClampedMultiplier => Math.Clamp(Multiplier, MinMultiplier, MaxMultiplier);
}
