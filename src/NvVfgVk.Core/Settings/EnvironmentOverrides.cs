namespace NvVfgVk.Core.Settings;

/// <summary>
/// What the <c>NV_VFG_VK_*</c> environment variables say. They rank above the settings file and a game's profile, so a
/// launch option can override either. <c>NV_VFG_VK=1</c> itself is not here: it is what makes the Vulkan loader load the
/// layer at all.
/// </summary>
public sealed class EnvironmentOverrides
{
    public const string SdkVariable = "NV_VFG_VK_SDK";
    public const string LogVariable = "NV_VFG_VK_LOG";

    /// <summary>
    /// <c>NV_VFG_VK_PASS_THROUGH=1</c>: the layer is loaded, counts frames and writes its log, and makes no frames and
    /// draws nothing: every swapchain is created as the game asked. For finding out whether a problem is frame
    /// generation's or comes from the layer being there at all.
    /// </summary>
    public const string PassThroughVariable = "NV_VFG_VK_PASS_THROUGH";

    /// <summary>
    /// <c>NV_VFG_VK_MENU_CAPTURE=0</c>: the menu does not take the keyboard and the pointer from the game while it is
    /// open (on Wayland, with a surface of its own that the desktop gives them to). The game is then sent the keys that
    /// work the menu too, and the menu follows the game's own pointer.
    /// </summary>
    public const string MenuCaptureVariable = "NV_VFG_VK_MENU_CAPTURE";

    /// <summary>Nothing set. A new object each time: <see cref="Vfg"/> can be written to, so one shared instance could be changed for everyone.</summary>
    public static EnvironmentOverrides None => new();

    public VfgOverrides Vfg { get; } = new();

    /// <summary><c>NV_VFG_VK_SDK</c>: the first place the SDK is looked for.</summary>
    public string? SdkPath { get; private set; }

    /// <summary><c>NV_VFG_VK_LOG=1</c>: also write the log to stderr.</summary>
    public bool LogToStderr { get; private set; }

    /// <summary><c>NV_VFG_VK_PASS_THROUGH=1</c>: every swapchain is left as the game made it.</summary>
    public bool PassThrough { get; private set; }

    /// <summary>False with <c>NV_VFG_VK_MENU_CAPTURE=0</c>: the menu leaves the game its keyboard and pointer.</summary>
    public bool MenuCapture { get; private set; } = true;

    /// <summary>
    /// Reads the variables through <paramref name="lookup"/>. A value that cannot be used (not a number, out of range,
    /// an unknown name) is left out and a sentence about it added to <paramref name="problems"/>: a mistyped launch
    /// option must never stop the game.
    /// </summary>
    public static EnvironmentOverrides Parse(Func<string, string?> lookup, ICollection<string>? problems = null)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var result = new EnvironmentOverrides();
        foreach (var key in SettingsKeys.Vfg)
        {
            var text = lookup(key.EnvironmentName);
            if (!string.IsNullOrWhiteSpace(text) && !key.TrySet(result.Vfg, text))
            {
                problems?.Add($"{key.EnvironmentName}={text} ignored: expected {key.Accepts}");
            }
        }

        var sdk = lookup(SdkVariable);
        result.SdkPath = string.IsNullOrWhiteSpace(sdk) ? null : sdk;

        result.LogToStderr = Switch(LogVariable) ?? result.LogToStderr;
        result.PassThrough = Switch(PassThroughVariable) ?? result.PassThrough;
        result.MenuCapture = Switch(MenuCaptureVariable) ?? result.MenuCapture;
        return result;

        // A variable that is on or off; null where it is not set, or set to something else.
        bool? Switch(string variable)
        {
            var text = lookup(variable);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            if (SettingText.TryBool(text, out var on))
            {
                return on;
            }

            problems?.Add($"{variable}={text} ignored: expected on or off");
            return null;
        }
    }
}
