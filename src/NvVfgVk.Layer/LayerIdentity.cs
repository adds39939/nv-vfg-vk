namespace NvVfgVk.Layer;

/// <summary>What the layer calls itself. The manifest template (<c>native/layer</c>) says the same; a test compares them.</summary>
internal static class LayerIdentity
{
    public const string Name = "VK_LAYER_NVVFGVK_frame_generation";

    public const string Description = "nv-vfg-vk: frame generation with NVIDIA Video Frame Generation";

    public const uint ImplementationVersion = 1;

    /// <summary>
    /// The Vulkan version the layer is written against, as in the manifest's <c>api_version</c>. The loader leaves out
    /// an implicit layer whose version is below the one the application asks for, so this is the newest there is.
    /// </summary>
    public const uint SpecVersion = (1u << 22) | (4u << 12) | 0;

    public static ReadOnlySpan<byte> NameUtf8 => "VK_LAYER_NVVFGVK_frame_generation"u8;

    public static ReadOnlySpan<byte> DescriptionUtf8 => "nv-vfg-vk: frame generation with NVIDIA Video Frame Generation"u8;
}
