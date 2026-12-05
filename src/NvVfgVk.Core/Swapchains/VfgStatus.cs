using System.Globalization;

namespace NvVfgVk.Core.Swapchains;

/// <summary>What frame generation is doing for one swapchain at a moment.</summary>
public enum VfgState
{
    /// <summary>It could run but is switched off (<c>vfg.enabled</c> is false).</summary>
    Off,

    /// <summary>The SDK and the feature are being loaded, or its first frames are being made ready.</summary>
    Loading,

    /// <summary>Frames are being generated.</summary>
    Generating,

    /// <summary>It cannot run for this swapchain: <see cref="VfgStatus.Refusal"/> says why.</summary>
    Unavailable,

    /// <summary>
    /// On and ready, but no frames are being made just now: the game's frame rate is not steady yet, or its frames
    /// come faster than they can be made between. <see cref="VfgStatus.Detail"/> says which, where it is known.
    /// </summary>
    Waiting,
}

/// <summary>
/// What the menu and <c>nvvfg ctl status</c> say about frame generation on one swapchain. Made by whatever presents the
/// swapchain, as often as the menu is drawn or a status is asked for; a value, so it can be handed to another thread.
/// </summary>
/// <param name="State">What it is doing.</param>
/// <param name="Multiplier">Frames shown for each frame the game renders, while <see cref="State"/> is <see cref="VfgState.Generating"/>.</param>
/// <param name="Refusal">Why it is unavailable; <see cref="VfgRefusal.None"/> otherwise.</param>
/// <param name="Detail">More about a refusal or a failure, for the log and the status (a Vulkan error, the SDK's message), or null.</param>
/// <param name="GameFps">Frames a second the game presents; 0 while not known.</param>
/// <param name="OutputFps">Frames a second shown on the display, generated ones included; 0 while not known.</param>
/// <param name="GenerationMs">How long generating one frame takes on the GPU, in milliseconds; null while nothing is generated or it is not measured.</param>
/// <param name="Shortfall">
/// While <see cref="State"/> is <see cref="VfgState.Waiting"/> because VFG is too slow for the game's frames: by how much,
/// for a warning; null otherwise.
/// </param>
public readonly record struct VfgStatus(
    VfgState State,
    int Multiplier,
    VfgRefusal Refusal,
    string? Detail,
    double GameFps,
    double OutputFps,
    double? GenerationMs,
    VfgShortfall? Shortfall = null)
{
    /// <summary>A swapchain the layer only draws its menu over: unavailable, for <paramref name="refusal"/>, presenting at <paramref name="fps"/>.</summary>
    public static VfgStatus Plain(VfgRefusal refusal, string? detail, double fps) =>
        new(VfgState.Unavailable, 1, refusal, detail, fps, fps, null);

    /// <summary>The state in a few words, for the menu: "generating 2x", "loading VFG", "off", "waiting: ...", "not available: ...".</summary>
    public string Headline => State switch
    {
        VfgState.Generating => string.Create(CultureInfo.InvariantCulture, $"generating {Multiplier}x"),
        VfgState.Loading => "loading VFG",
        VfgState.Off => "off",
        VfgState.Waiting => Shortfall is { } shortfall ? $"waiting: {shortfall.Title}" : Detail is { } detail ? $"waiting: {detail}" : "waiting",
        _ => $"not available: {ReasonText}",
    };

    /// <summary>Why it is unavailable, as one sentence without its full stop; empty when it is not.</summary>
    public string ReasonText => State != VfgState.Unavailable ? "" : Refusal.Why().TrimEnd('.');

    /// <summary>
    /// The rates and the cost, for the menu: "game 60 fps, output 120 fps, 2.1 ms a frame". Rates not yet known are
    /// left out; empty when nothing is known.
    /// </summary>
    public string Rates
    {
        get
        {
            var parts = new List<string>(3);
            if (GameFps > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"game {GameFps:0} fps"));
            }

            if (OutputFps > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"output {OutputFps:0} fps"));
            }

            if (GenerationMs is { } ms)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{ms:0.0} ms a frame"));
            }

            return string.Join(", ", parts);
        }
    }

    /// <summary>
    /// The status as <c>key=value</c> pairs on one line, for <c>nvvfg ctl status</c>:
    /// <c>vfg=generating multiplier=2 game_fps=60.0 output_fps=120.0 generation_ms=2.10</c>, with <c>reason=</c> (a
    /// <see cref="VfgRefusals.Code"/>) for one that is unavailable, and <c>warning=too_slow</c> with the fps a lower
    /// quality would reach for one that waits for VFG. Values have no spaces.
    /// </summary>
    public string StatusPairs
    {
        get
        {
            var state = State switch
            {
                VfgState.Generating => "generating",
                VfgState.Loading => "loading",
                VfgState.Off => "off",
                VfgState.Waiting => "waiting",
                _ => "unavailable",
            };
            var text = string.Create(CultureInfo.InvariantCulture, $"vfg={state} multiplier={Multiplier} game_fps={GameFps:0.0} output_fps={OutputFps:0.0}");
            if (GenerationMs is { } ms)
            {
                text += string.Create(CultureInfo.InvariantCulture, $" generation_ms={ms:0.00}");
            }

            if (State == VfgState.Unavailable)
            {
                text += $" reason={Refusal.Code()}";
            }

            if (State == VfgState.Waiting && Shortfall is { } shortfall)
            {
                text += string.Create(CultureInfo.InvariantCulture, $" warning=too_slow needed_ms={shortfall.NeededMs:0.0} budget_ms={shortfall.BudgetMs:0.0} target_fps={shortfall.TargetFps:0}");
            }

            return text;
        }
    }
}
