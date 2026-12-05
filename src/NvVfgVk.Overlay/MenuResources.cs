namespace NvVfgVk.Overlay;

/// <summary>What is embedded in this assembly: the menu's font and the menu's SPIR-V checked in under <c>native/shaders/spirv</c>.</summary>
internal static class MenuResources
{
    public const string ShaderPrefix = "NvVfgVk.Overlay.Shaders.";

    private const string FontName = "NvVfgVk.Overlay.Fonts.menu.ttf";

    /// <summary>The menu's font: DejaVu Sans, the letters of western European languages and a few signs. A new array each time.</summary>
    public static byte[] Font() => Load(FontName);

    public static byte[] Shader(string name) => Load(ShaderPrefix + name);

    private static byte[] Load(string name)
    {
        using var stream = typeof(MenuResources).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded {name} is missing.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
