using System.Globalization;
using NvVfgVk.Core.Settings;

namespace NvVfgVk.Core.Swapchains;

/// <summary>
/// VFG cannot make the frames between the game's as fast as the game's frames come, so they are shown alone: at
/// <see cref="Quality"/>, the frames between two of the game's take <see cref="NeededMs"/> to make, and each of the
/// game's frames leaves <see cref="BudgetMs"/> for them. Figures are rounded as they are shown, so that two that read
/// the same are equal.
/// </summary>
/// <param name="Quality">VFG's quality.</param>
/// <param name="Multiplier">The multiplier asked for.</param>
/// <param name="NeededMs">GPU time of the frames between two of the game's, in milliseconds, to a tenth.</param>
/// <param name="BudgetMs">What each of the game's frames leaves for them, in milliseconds, to a tenth.</param>
/// <param name="TargetFps">The frames a second shown with the frames between, whole.</param>
public readonly record struct VfgShortfall(VfgQuality Quality, int Multiplier, double NeededMs, double BudgetMs, double TargetFps)
{
    /// <summary>The figures, rounded as they are shown.</summary>
    public static VfgShortfall Of(VfgQuality quality, int multiplier, double neededMs, double budgetMs, double targetFps) =>
        new(quality, multiplier, Math.Round(neededMs, 1), Math.Round(budgetMs, 1), Math.Round(targetFps));

    /// <summary>The warning in a few words: "VFG is too slow at High".</summary>
    public string Title => $"VFG is too slow at {Quality}";

    /// <summary>Why, with the figures, as a sentence.</summary>
    public string Reason => string.Create(
        CultureInfo.InvariantCulture,
        $"{(Multiplier > 2 ? $"The {Multiplier - 1} frames" : "The frame")} between two of the game's {(Multiplier > 2 ? "take" : "takes")} {NeededMs:0.0} ms to make, and each of its frames leaves {BudgetMs:0.0} ms: only the game's frames are shown.");

    /// <summary>What to do about it: a lower quality, or at the lowest a lower multiplier.</summary>
    public string Advice => Quality > VfgQuality.Low
        ? string.Create(CultureInfo.InvariantCulture, $"Lower the quality to reach {TargetFps:0} fps.")
        : "Lower the multiplier, or cap the game's frame rate.";
}
