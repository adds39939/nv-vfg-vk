using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// The extensions the layer turns on for itself when the game did not ask for them, and the lists of names that
/// device creation carries. The names are C strings in memory that is never freed, because a pointer to one is handed
/// down the chain.
/// </summary>
internal static unsafe class ExtensionNames
{
    public static readonly byte* Swapchain = Keep("VK_KHR_swapchain"u8);

    /// <summary>Sharing an image's memory with CUDA by file descriptor.</summary>
    public static readonly byte* ExternalMemoryFd = Keep("VK_KHR_external_memory_fd"u8);

    /// <summary>Sharing a semaphore with CUDA by file descriptor.</summary>
    public static readonly byte* ExternalSemaphoreFd = Keep("VK_KHR_external_semaphore_fd"u8);

    /// <summary>Timeline semaphores, which Vulkan 1.2 has without it.</summary>
    public static readonly byte* TimelineSemaphore = Keep("VK_KHR_timeline_semaphore"u8);

    /// <summary>Present ids, which <see cref="PresentWait"/> waits for.</summary>
    public static readonly byte* PresentId = Keep("VK_KHR_present_id"u8);

    /// <summary>Waiting for a present to reach the display: frames are shown in step with it where the device has it.</summary>
    public static readonly byte* PresentWait = Keep("VK_KHR_present_wait"u8);

    /// <summary>The second kind of present id, which <see cref="PresentTiming"/> depends on.</summary>
    public static readonly byte* PresentId2 = Keep("VK_KHR_present_id2"u8);

    /// <summary>Timestamps of the device and the host together, which <see cref="PresentTiming"/> depends on.</summary>
    public static readonly byte* CalibratedTimestamps = Keep("VK_KHR_calibrated_timestamps"u8);

    /// <summary>The display's refresh duration, which the game is held to with frames made between its own.</summary>
    public static readonly byte* PresentTiming = Keep("VK_EXT_present_timing"u8);

    /// <summary>The instance extension <see cref="PresentTiming"/> depends on, which the layer turns on where the game did not.</summary>
    public static readonly byte* SurfaceCapabilities2 = Keep("VK_KHR_get_surface_capabilities2"u8);

    /// <summary>The surface extension, without which an instance presents nothing.</summary>
    public static readonly byte* Surface = Keep("VK_KHR_surface"u8);

    /// <summary>Present waits: frames are shown in step with the display.</summary>
    public static nint[] PresentWaitGroup => [(nint)PresentId, (nint)PresentWait];

    /// <summary>Present timing: the display's refresh duration is known.</summary>
    public static nint[] PresentTimingGroup => [(nint)PresentId2, (nint)CalibratedTimestamps, (nint)PresentTiming];

    /// <summary>More names than this in one list is not a list a real program passes: the layer then adds nothing.</summary>
    public const uint MaxNames = 1024;

    /// <summary>The most extensions the layer adds to one device: three it needs and the two groups it can do without.</summary>
    public const int MaxAdded = 8;

    /// <summary>
    /// The device extensions frame generation turns on for a device that will present, where the driver has them and
    /// the game did not ask for them: <see cref="ExternalMemoryFd"/> and <see cref="ExternalSemaphoreFd"/>, and on a
    /// device below Vulkan 1.2 <see cref="TimelineSemaphore"/>. None for a device below 1.1, whose memory cannot be
    /// shared with CUDA without more than these; no more than <see cref="MaxAdded"/>.
    /// </summary>
    public static nint[] ForDevice(InstanceState instance, VkPhysicalDevice physicalDevice)
    {
        var version = DeviceVersion(instance, physicalDevice);
        return version < VkVersion.Version_1_1 ? []
            : version < VkVersion.Version_1_2 ? [(nint)ExternalMemoryFd, (nint)ExternalSemaphoreFd, (nint)TimelineSemaphore]
            : [(nint)ExternalMemoryFd, (nint)ExternalSemaphoreFd];
    }

    /// <summary>The Vulkan version a device of <paramref name="physicalDevice"/> has: its own, or the game's, whichever is lower.</summary>
    public static VkVersion DeviceVersion(InstanceState instance, VkPhysicalDevice physicalDevice)
    {
        var get = instance.Dispatch.GetPhysicalDeviceProperties;
        if (get == null)
        {
            return VkVersion.Version_1_0;
        }

        VkPhysicalDeviceProperties properties;
        get(physicalDevice, &properties);
        return properties.apiVersion < instance.ApiVersion ? properties.apiVersion : instance.ApiVersion;
    }

    public static bool Contains(byte** names, uint count, byte* wanted)
    {
        if (names == null || count > MaxNames)
        {
            return false;
        }

        var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(wanted);
        for (var i = 0u; i < count; i++)
        {
            if (names[i] != null && MemoryMarshal.CreateReadOnlySpanFromNullTerminated(names[i]).SequenceEqual(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A copy of a list with <paramref name="added"/> after it. The caller frees it with <see cref="NativeMemory.Free"/>
    /// once the call it was made for has returned.
    /// </summary>
    public static byte** With(byte** names, uint count, ReadOnlySpan<nint> added, out uint newCount)
    {
        var list = (byte**)NativeMemory.Alloc(count + (uint)added.Length, (nuint)sizeof(byte*));
        for (var i = 0u; i < count; i++)
        {
            list[i] = names[i];
        }

        newCount = count;
        foreach (var name in added)
        {
            list[newCount++] = (byte*)name;
        }

        return list;
    }

    /// <summary>
    /// Which of <paramref name="wanted"/> a physical device has, asked of the chain below, into
    /// <paramref name="has"/>. False for all when it cannot be asked: nothing is then added, which is always safe.
    /// </summary>
    public static void Available(InstanceState instance, VkPhysicalDevice physicalDevice, ReadOnlySpan<nint> wanted, Span<bool> has)
    {
        has.Clear();
        var enumerate = instance.Dispatch.EnumerateDeviceExtensionProperties;
        if (enumerate == null || wanted.Length == 0)
        {
            return;
        }

        uint count = 0;
        if (enumerate(physicalDevice, null, &count, null) != VkResult.Success || count == 0 || count > 4096)
        {
            return;
        }

        // Zeroed: a chain that writes fewer entries than it counted leaves empty names, not whatever was there.
        var properties = (VkExtensionProperties*)NativeMemory.AllocZeroed(count, (nuint)sizeof(VkExtensionProperties));
        try
        {
            var result = enumerate(physicalDevice, null, &count, properties);
            if (result is not (VkResult.Success or VkResult.Incomplete))
            {
                return;
            }

            for (var i = 0u; i < count; i++)
            {
                // char extensionName[256] is the structure's first member.
                var name = new ReadOnlySpan<byte>(&properties[i], 256);
                var end = name.IndexOf((byte)0);
                name = end < 0 ? name : name[..end];
                for (var w = 0; w < wanted.Length; w++)
                {
                    has[w] |= name.SequenceEqual(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)wanted[w]));
                }
            }
        }
        finally
        {
            NativeMemory.Free(properties);
        }
    }

    /// <summary>A name as a string, for the log and the device's state.</summary>
    public static string Text(nint name) => Marshal.PtrToStringUTF8(name) ?? string.Empty;

    private static byte* Keep(ReadOnlySpan<byte> name)
    {
        var copy = (byte*)NativeMemory.AllocZeroed((nuint)name.Length + 1);
        name.CopyTo(new Span<byte>(copy, name.Length));
        return copy;
    }
}
