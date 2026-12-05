using System.Runtime.InteropServices;
using NvVfgVk.Vulkan;
using NvVfgVk.Vulkan.Dispatch;
using NvVfgVk.Vulkan.Windowing;
using Vortice.Vulkan;

// The windowed tests share one window's display and the GPU, and time what they show: one at a time.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace NvVfgVk.Generation.Tests.Support;

/// <summary>
/// What a game has, made the way the layer finds it: a window, a Vulkan 1.2 instance and device through the real
/// loader, the game's queue, and a second queue of the same family, which stands in for the one the layer adds to a
/// game's device. The device has what the layer enables on a game's device for frame generation (the external memory
/// and semaphore extensions, timeline semaphores). With <c>VK_LAYER_KHRONOS_validation</c> installed the instance has
/// it and every warning and error it reports is kept: the tests fail on any.
/// </summary>
internal sealed unsafe class GameRig : IDisposable
{
    private readonly List<string> _messages = [];
    private GCHandle _self;
    private VkInstance _instance;
    private VkDebugUtilsMessengerEXT _messenger;
    private VkDevice _device;

    private GameRig()
    {
        _self = GCHandle.Alloc(this);
    }

    public SdlWindow Window { get; private set; } = null!;

    public InstanceDispatch Instance { get; private set; } = null!;

    public DeviceDispatch D { get; private set; } = null!;

    public VkPhysicalDevice PhysicalDevice { get; private set; }

    public VkSurfaceKHR Surface { get; private set; }

    /// <summary>The game's queue, which draws and presents.</summary>
    public VkQueue Queue { get; private set; }

    public uint QueueFamily { get; private set; }

    /// <summary>The device has present ids and waits on, as the layer makes a game's where it can.</summary>
    public bool PresentWait { get; private set; }

    /// <summary>The device has present timing on, as the layer makes a game's where it can.</summary>
    public bool PresentTiming { get; private set; }

    /// <summary>The instance has <c>VK_KHR_get_surface_capabilities2</c> on, as the layer makes a game's.</summary>
    public bool SurfaceCapabilities2 { get; private set; }

    /// <summary>What the layer would make of the device.</summary>
    public GenerationDevice Generation { get; private set; } = null!;

    public ChainDevice Chain { get; private set; } = null!;

    public bool Validating { get; private set; }

    public string[] Messages
    {
        get
        {
            lock (_messages)
            {
                return [.. _messages];
            }
        }
    }

    /// <summary>A rig with a window of <paramref name="width"/> by <paramref name="height"/>, or null and why not.</summary>
    public static GameRig? TryCreate(int width, int height, out string? missing)
    {
        if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null && Environment.GetEnvironmentVariable("DISPLAY") is null)
        {
            missing = "no display";
            return null;
        }

        if (!SdlWindow.IsLibraryAvailable())
        {
            missing = "no SDL3";
            return null;
        }

        var library = VulkanLibrary.TryLoad();
        if (library is null)
        {
            missing = "no Vulkan loader";
            return null;
        }

        var rig = new GameRig();
        try
        {
            missing = rig.Create(library, width, height);
            if (missing is null)
            {
                return rig;
            }
        }
        catch
        {
            rig.Dispose();
            throw;
        }

        rig.Dispose();
        return null;
    }

    /// <summary>A swapchain create info as a game fills it in for the window.</summary>
    public VkSwapchainCreateInfoKHR SwapchainInfo(VkFormat format, VkPresentModeKHR mode, VkSwapchainKHR old = default)
    {
        VkSurfaceCapabilitiesKHR capabilities;
        VulkanCheck(Instance.GetPhysicalDeviceSurfaceCapabilitiesKHR(PhysicalDevice, Surface, &capabilities), "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        var extent = capabilities.currentExtent.width == uint.MaxValue
            ? new VkExtent2D((uint)Window.PixelWidth, (uint)Window.PixelHeight)
            : capabilities.currentExtent;
        return new VkSwapchainCreateInfoKHR
        {
            surface = Surface,
            minImageCount = Math.Max(capabilities.minImageCount, 3),
            imageFormat = format,
            imageColorSpace = VkColorSpaceKHR.SrgbNonLinear,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferDst,
            imageSharingMode = VkSharingMode.Exclusive,
            preTransform = capabilities.currentTransform,
            compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
            presentMode = mode,
            clipped = true,
            oldSwapchain = old,
        };
    }

    /// <summary>Whether the surface takes <paramref name="format"/> in sRGB colour space.</summary>
    public bool SurfaceHas(VkFormat format)
    {
        uint count = 0;
        VulkanCheck(Instance.GetPhysicalDeviceSurfaceFormatsKHR(PhysicalDevice, Surface, &count, null), "vkGetPhysicalDeviceSurfaceFormatsKHR");
        var formats = new VkSurfaceFormatKHR[count];
        fixed (VkSurfaceFormatKHR* p = formats)
        {
            VulkanCheck(Instance.GetPhysicalDeviceSurfaceFormatsKHR(PhysicalDevice, Surface, &count, p), "vkGetPhysicalDeviceSurfaceFormatsKHR");
        }

        return formats.Any(f => f.format == format && f.colorSpace == VkColorSpaceKHR.SrgbNonLinear);
    }

    public static void VulkanCheck(VkResult result, string call)
    {
        if (result < 0)
        {
            throw new VulkanException(result, call);
        }
    }

    public void Dispose()
    {
        if (_device.IsNotNull)
        {
            _ = D.DeviceWaitIdle(_device);
            Generation?.Dispose();
            D.DestroyDevice(_device, null);
            _device = default;
        }

        if (Surface.IsNotNull)
        {
            SdlWindow.DestroySurface(_instance, Surface);
            Surface = default;
        }

        if (_messenger.IsNotNull)
        {
            Instance.DestroyDebugUtilsMessengerEXT(_instance, _messenger, null);
            _messenger = default;
        }

        if (_instance.IsNotNull)
        {
            Instance.DestroyInstance(_instance, null);
            _instance = default;
        }

        Window?.Dispose();
        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    [UnmanagedCallersOnly]
    private static uint OnMessage(VkDebugUtilsMessageSeverityFlagsEXT severity, VkDebugUtilsMessageTypeFlagsEXT types, VkDebugUtilsMessengerCallbackDataEXT* data, void* user)
    {
        if (user != null && GCHandle.FromIntPtr((nint)user).Target is GameRig rig && data != null)
        {
            var id = Marshal.PtrToStringUTF8((nint)data->pMessageIdName);
            if (id != "Loader Message")
            {
                lock (rig._messages)
                {
                    rig._messages.Add($"{severity} {id}: {Marshal.PtrToStringUTF8((nint)data->pMessage)}");
                }
            }
        }

        return 0;
    }

    private static bool HasInstanceExtension(VulkanLibrary library, ReadOnlySpan<byte> name)
    {
        uint count = 0;
        if (library.EnumerateInstanceExtensionProperties == null || library.EnumerateInstanceExtensionProperties(null, &count, null) < 0 || count == 0)
        {
            return false;
        }

        var extensions = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* p = extensions)
        {
            if (library.EnumerateInstanceExtensionProperties(null, &count, p) < 0)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)&p[i]).SequenceEqual(name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool HasDeviceExtension(ReadOnlySpan<byte> name)
    {
        uint count = 0;
        if (Instance.EnumerateDeviceExtensionProperties(PhysicalDevice, null, &count, null) < 0 || count == 0)
        {
            return false;
        }

        var extensions = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* p = extensions)
        {
            if (Instance.EnumerateDeviceExtensionProperties(PhysicalDevice, null, &count, p) < 0)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)&p[i]).SequenceEqual(name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasLayer(VulkanLibrary library, ReadOnlySpan<byte> name)
    {
        uint count = 0;
        if (library.EnumerateInstanceLayerProperties == null || library.EnumerateInstanceLayerProperties(&count, null) < 0 || count == 0)
        {
            return false;
        }

        var layers = new VkLayerProperties[count];
        fixed (VkLayerProperties* p = layers)
        {
            if (library.EnumerateInstanceLayerProperties(&count, p) < 0)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)&p[i]).SequenceEqual(name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private string? Create(VulkanLibrary library, int width, int height)
    {
        Window = SdlWindow.Create(new SdlWindowOptions { Title = "nv-vfg-vk generation test", Width = width, Height = height, Resizable = false });
        Validating = Environment.GetEnvironmentVariable("NV_VFG_VK_TEST_VALIDATION") != "0" && HasLayer(library, "VK_LAYER_KHRONOS_validation"u8);
        var extensionNames = new List<string>(Window.RequiredInstanceExtensions);
        if (Validating)
        {
            extensionNames.Add("VK_EXT_debug_utils");
        }

        // As the layer makes a game's instance: present timing depends on it.
        SurfaceCapabilities2 = HasInstanceExtension(library, "VK_KHR_get_surface_capabilities2"u8);
        if (SurfaceCapabilities2)
        {
            extensionNames.Add("VK_KHR_get_surface_capabilities2");
        }

        var names = extensionNames.Select(n => Marshal.StringToCoTaskMemUTF8(n)).ToArray();
        try
        {
            fixed (nint* extensions = names)
            fixed (byte* applicationName = "nvvfg-generation-tests"u8, validation = "VK_LAYER_KHRONOS_validation"u8)
            {
                var layer = validation;
                var application = new VkApplicationInfo
                {
                    pApplicationName = applicationName,
                    applicationVersion = new VkVersion(0, 1, 0),
                    pEngineName = applicationName,
                    engineVersion = new VkVersion(0, 1, 0),
                    apiVersion = VkVersion.Version_1_2,
                };
                var info = new VkInstanceCreateInfo
                {
                    pApplicationInfo = &application,
                    enabledLayerCount = Validating ? 1u : 0u,
                    ppEnabledLayerNames = Validating ? &layer : null,
                    enabledExtensionCount = (uint)names.Length,
                    ppEnabledExtensionNames = (byte**)extensions,
                };
                VkInstance instance;
                var result = library.CreateInstance(&info, null, &instance);
                if (result < 0)
                {
                    return $"vkCreateInstance: {result}";
                }

                _instance = instance;
            }
        }
        finally
        {
            foreach (var name in names)
            {
                Marshal.FreeCoTaskMem(name);
            }
        }

        Instance = library.Instance(_instance);
        if (Validating && Instance.CreateDebugUtilsMessengerEXT != null)
        {
            var messenger = new VkDebugUtilsMessengerCreateInfoEXT
            {
                messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Warning | VkDebugUtilsMessageSeverityFlagsEXT.Error,
                messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation,
                pfnUserCallback = &OnMessage,
                pUserData = (void*)GCHandle.ToIntPtr(_self),
            };
            VkDebugUtilsMessengerEXT handle;
            VulkanCheck(Instance.CreateDebugUtilsMessengerEXT(_instance, &messenger, null, &handle), "vkCreateDebugUtilsMessengerEXT");
            _messenger = handle;
        }

        Surface = Window.CreateSurface(_instance);
        return CreateDevice();
    }

    private string? CreateDevice()
    {
        uint count = 0;
        VulkanCheck(Instance.EnumeratePhysicalDevices(_instance, &count, null), "vkEnumeratePhysicalDevices");
        var devices = new VkPhysicalDevice[count];
        fixed (VkPhysicalDevice* p = devices)
        {
            VulkanCheck(Instance.EnumeratePhysicalDevices(_instance, &count, p), "vkEnumeratePhysicalDevices");
        }

        // An NVIDIA GPU: VFG runs on nothing else.
        foreach (var candidate in devices)
        {
            VkPhysicalDeviceProperties properties;
            Instance.GetPhysicalDeviceProperties(candidate, &properties);
            if (properties.vendorID == 0x10DE && properties.apiVersion >= VkVersion.Version_1_2)
            {
                PhysicalDevice = candidate;
                break;
            }
        }

        if (PhysicalDevice.IsNull)
        {
            return "no NVIDIA GPU with Vulkan 1.2";
        }

        uint familyCount = 0;
        Instance.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, null);
        var families = new VkQueueFamilyProperties[familyCount];
        fixed (VkQueueFamilyProperties* p = families)
        {
            Instance.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, p);
        }

        var family = -1;
        for (var i = 0; i < familyCount; i++)
        {
            VkBool32 present = false;
            VulkanCheck(Instance.GetPhysicalDeviceSurfaceSupportKHR(PhysicalDevice, (uint)i, Surface, &present), "vkGetPhysicalDeviceSurfaceSupportKHR");
            if ((families[i].queueFlags & VkQueueFlags.Graphics) != 0 && present && families[i].queueCount >= 2)
            {
                family = i;
                break;
            }
        }

        if (family < 0)
        {
            return "no queue family that draws and presents with two queues";
        }

        QueueFamily = (uint)family;
        var priorities = stackalloc float[] { 1f, 1f };
        var queues = new VkDeviceQueueCreateInfo { queueFamilyIndex = QueueFamily, queueCount = 2, pQueuePriorities = priorities };
        // As the layer makes a game's device: present ids and waits, and present timing, where the device has them.
        var wait = new VkPhysicalDevicePresentWaitFeaturesKHR();
        var id = new VkPhysicalDevicePresentIdFeaturesKHR { pNext = &wait };
        var query = new VkPhysicalDeviceFeatures2 { pNext = &id };
        var hasWait = HasDeviceExtension("VK_KHR_present_id"u8) && HasDeviceExtension("VK_KHR_present_wait"u8);
        var hasTiming = SurfaceCapabilities2 && HasDeviceExtension("VK_KHR_present_id2"u8) && HasDeviceExtension("VK_KHR_calibrated_timestamps"u8) && HasDeviceExtension("VK_EXT_present_timing"u8);
        if (hasWait)
        {
            Instance.GetPhysicalDeviceFeatures2(PhysicalDevice, &query);
        }

        var timing = new VkPhysicalDevicePresentTimingFeaturesEXT();
        var timingQuery = new VkPhysicalDeviceFeatures2 { pNext = &timing };
        if (hasTiming)
        {
            Instance.GetPhysicalDeviceFeatures2(PhysicalDevice, &timingQuery);
        }

        PresentWait = hasWait && id.presentId && wait.presentWait && Environment.GetEnvironmentVariable("NV_VFG_VK_TEST_NO_PRESENT_WAIT") != "1";
        PresentTiming = PresentWait && hasTiming && timing.presentTiming && Environment.GetEnvironmentVariable("NV_VFG_VK_TEST_NO_PRESENT_TIMING") != "1";
        timing = new VkPhysicalDevicePresentTimingFeaturesEXT { presentTiming = true };
        id = new VkPhysicalDevicePresentIdFeaturesKHR { presentId = true, pNext = &wait };
        wait = new VkPhysicalDevicePresentWaitFeaturesKHR { presentWait = true, pNext = PresentTiming ? &timing : null };
        var timeline = new VkPhysicalDeviceTimelineSemaphoreFeatures { timelineSemaphore = true, pNext = PresentWait ? &id : PresentTiming ? &timing : null };
        fixed (byte* swapchain = "VK_KHR_swapchain"u8, memoryFd = "VK_KHR_external_memory_fd"u8, semaphoreFd = "VK_KHR_external_semaphore_fd"u8, presentId = "VK_KHR_present_id"u8, presentWait = "VK_KHR_present_wait"u8,
            presentId2 = "VK_KHR_present_id2"u8, calibrated = "VK_KHR_calibrated_timestamps"u8, presentTiming = "VK_EXT_present_timing"u8)
        {
            var extensions = stackalloc byte*[8];
            var enabled = 0u;
            extensions[enabled++] = swapchain;
            extensions[enabled++] = memoryFd;
            extensions[enabled++] = semaphoreFd;
            if (PresentWait)
            {
                extensions[enabled++] = presentId;
                extensions[enabled++] = presentWait;
            }

            if (PresentTiming)
            {
                extensions[enabled++] = presentId2;
                extensions[enabled++] = calibrated;
                extensions[enabled++] = presentTiming;
            }

            var info = new VkDeviceCreateInfo
            {
                pNext = &timeline,
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queues,
                enabledExtensionCount = enabled,
                ppEnabledExtensionNames = extensions,
            };
            VkDevice device;
            var result = Instance.CreateDevice(PhysicalDevice, &info, null, &device);
            if (result < 0)
            {
                return $"vkCreateDevice: {result}";
            }

            _device = device;
        }

        D = VulkanLibrary.Device(Instance, _device);
        VkQueue game;
        VkQueue layer;
        D.GetDeviceQueue(_device, QueueFamily, 0, &game);
        D.GetDeviceQueue(_device, QueueFamily, 1, &layer);
        Queue = game;
        VkPhysicalDeviceMemoryProperties memory;
        Instance.GetPhysicalDeviceMemoryProperties(PhysicalDevice, &memory);
        Chain = new ChainDevice(_device, D, memory);
        Span<byte> uuid = stackalloc byte[16];
        if (!GenerationDevice.TryReadUuid(Instance, PhysicalDevice, uuid))
        {
            return "no vkGetPhysicalDeviceProperties2";
        }

        Generation = new GenerationDevice(Chain, Instance, PhysicalDevice, layer, QueueFamily, [QueueFamily], uuid, presentWait: PresentWait, presentTiming: PresentTiming);
        return null;
    }
}
