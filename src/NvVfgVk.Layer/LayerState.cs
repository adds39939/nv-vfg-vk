using NvVfgVk.Core.Swapchains;
using NvVfgVk.Generation;
using NvVfgVk.Input;
using NvVfgVk.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>The window system a surface belongs to.</summary>
internal enum SurfaceKind
{
    Unknown = 0,
    Wayland,
    Xcb,
    Xlib,
}

/// <summary>
/// What the layer knows of a surface from its creation: which window system, and the game's connection to it and
/// window on it, which input is listened for on, and the window system named in the log.
/// </summary>
internal sealed class SurfaceState(SurfaceKind kind, nint display, nint window)
{
    public SurfaceKind Kind { get; } = kind;

    /// <summary>The game's <c>wl_display*</c>, <c>xcb_connection_t*</c> or <c>Display*</c>.</summary>
    public nint Display { get; } = display;

    /// <summary>The <c>wl_surface*</c>, or the X11 window's id.</summary>
    public nint Window { get; } = window;

    /// <summary>
    /// The keyboard of the game's window, for the hotkeys, once a swapchain on this surface has been made and when
    /// there is one to be had. <see cref="LayerControl"/> makes it and disposes of it.
    /// </summary>
    public GameKeyboard? Keyboard { get; set; }

    /// <summary>What the menu's pointer has shown of this surface's size in its own units. The menu's, under its gate.</summary>
    public SurfaceUnits Units;

    /// <summary>A keyboard has been asked for once: a surface that has none is not asked again at every swapchain.</summary>
    public bool KeyboardTried { get; set; }
}

/// <summary>What the layer keeps for one <c>VkInstance</c>: the chain below it and what its creation settled.</summary>
internal sealed class InstanceState(VkInstance instance, ProcAddr next)
{
    /// <summary>Which instance of this process it is, from 1.</summary>
    public int Number { get; } = LayerState.CountInstance();

    /// <summary>The first few are logged; a program that makes thousands does not get a line for each.</summary>
    public bool IsLogged => Number <= LayerLog.LifecyclesLogged;

    public VkInstance Instance { get; } = instance;

    /// <summary>The next layer's <c>vkGetInstanceProcAddr</c>, for every function this layer does not take.</summary>
    public ProcAddr Next { get; } = next;

    public InstanceDispatch Dispatch { get; } = new(instance, next);

    /// <summary>The surfaces created on this instance, by handle.</summary>
    public HandleTable<SurfaceState> Surfaces { get; } = new();

    /// <summary>The Vulkan version the game asked for with the instance: 1.0 when it named none.</summary>
    public VkVersion ApiVersion { get; init; } = VkVersion.Version_1_0;

    /// <summary><c>VK_KHR_get_surface_capabilities2</c> is on, the game's or the layer's: present timing depends on it.</summary>
    public bool SurfaceCapabilities2 { get; init; }
}

/// <summary>One entry of the game's <c>VkDeviceCreateInfo.pQueueCreateInfos</c>.</summary>
internal readonly record struct QueueRequest(uint Family, uint Count, uint Flags);

/// <summary>
/// What drawing on a device needs and is made only when the menu is first drawn there: launchers and translation layers
/// create devices only to look at them, and those cost nothing more than before.
/// </summary>
internal sealed unsafe class DeviceResources(ChainDevice device, nint setLoaderData, nint[] queues, uint[] queueFamilies, VkQueueFlags[] familyFlags)
{
    /// <summary>The families of the game's queues that can draw: the ones a frame drawn over can be submitted on.</summary>
    public uint[] DrawFamilies { get; } = [.. queueFamilies.Distinct().Where(f => f < (uint)familyFlags.Length && (familyFlags[f] & VkQueueFlags.Graphics) != 0)];

    public ChainDevice Device { get; } = device;

    /// <summary>The loader's <c>pfnSetDeviceLoaderData</c>, which what the layer allocates down the chain is shown to; null where there is none.</summary>
    public delegate* unmanaged<VkDevice, void*, VkResult> SetLoaderData { get; } = (delegate* unmanaged<VkDevice, void*, VkResult>)setLoaderData;

    /// <summary>What each queue family of the physical device can do, by family index.</summary>
    public VkQueueFlags[] FamilyFlags { get; } = familyFlags;

    /// <summary>The family of one of the device's queues. False for a queue the device's creation did not announce.</summary>
    public bool TryFamilyOf(VkQueue queue, out uint family)
    {
        for (var i = 0; i < queues.Length; i++)
        {
            if (queues[i] == queue.Handle)
            {
                family = queueFamilies[i];
                return true;
            }
        }

        family = 0;
        return false;
    }
}

/// <summary>What the layer keeps for one <c>VkDevice</c>.</summary>
internal sealed unsafe class DeviceState(VkDevice device, ProcAddr next)
{
    /// <summary>How long the presents a rate is worked out from span, at least.</summary>
    public const long RateWindowNs = 500_000_000;

    private long _rateStartNs;
    private long _rateStartPresents;
    private long _rateMilliHz;

    public int Number { get; } = LayerState.CountDevice();

    public bool IsLogged => Number <= LayerLog.LifecyclesLogged;

    public VkDevice Device { get; } = device;

    /// <summary>The next layer's <c>vkGetDeviceProcAddr</c>.</summary>
    public ProcAddr Next { get; } = next;

    public DeviceDispatch Dispatch { get; } = new(device, next);

    /// <summary>Every present the layer saw: how long its own code took, the menu's presents counted but not timed.</summary>
    public PresentStats Stats { get; } = new();

    /// <summary>
    /// The presents that had the menu drawn into them: what the layer's code took in those, the menu's frame and its
    /// drawing included. They are counted in <see cref="Stats"/>, but not timed there.
    /// </summary>
    public PresentStats MenuStats { get; } = new(bucketNs: 250);

    /// <summary>Generation 0 collections in the layer's runtime when the device was created.</summary>
    public int CollectionsAtStart { get; } = GC.CollectionCount(0);

    /// <summary>The instance the device was created on. Null only when its creation was not seen.</summary>
    public InstanceState? Instance { get; init; }

    public VkPhysicalDevice PhysicalDevice { get; init; }

    /// <summary>
    /// The loader's <c>pfnSetDeviceLoaderData</c>, from the device's create info. Every dispatchable object the layer
    /// itself gets from the chain below (a queue, a command buffer) goes through it, or nothing below recognises the
    /// object. Null when the loader passed none.
    /// </summary>
    public nint SetLoaderData { get; init; }

    /// <summary>The queues the game asked for.</summary>
    public QueueRequest[] QueueRequests { get; init; } = [];

    /// <summary>
    /// The device extensions the layer turned on that the game did not ask for (<see cref="ExtensionNames.ForDevice"/>),
    /// by name. Empty when it added none, or the driver refused them and the device was made as the game asked.
    /// </summary>
    public string[] AddedExtensions { get; init; } = [];

    /// <summary>
    /// The swapchains the layer left as the game asked, by handle, so that the menu can be drawn on one and say why
    /// frames are not generated for it. Those of a layer told to pass everything through are not here: nothing is
    /// known of them.
    /// </summary>
    public HandleTable<PlainSwapchain> Plain { get; } = new();

    /// <summary>The swapchains frames are generated for, by the handle the game holds (the real swapchain's).</summary>
    public HandleTable<GeneratedSwapchain> Generated { get; } = new();

    /// <summary>The queue frame generation shows frames from, added to the device at its creation; none when it was not.</summary>
    public VkQueue LayerQueue { get; init; }

    /// <summary>The family of <see cref="LayerQueue"/>.</summary>
    public uint LayerQueueFamily { get; init; }

    /// <summary>The device was made with <c>presentId</c> and <c>presentWait</c> on.</summary>
    public bool PresentWait { get; init; }

    /// <summary>The device was made with <c>VK_EXT_present_timing</c> and its <c>presentTiming</c> feature on.</summary>
    public bool PresentTiming { get; init; }

    /// <summary>Why frames cannot be generated on this device, said at its creation; null when they can.</summary>
    public string? NoGeneration { get; init; }

    /// <summary>Frame generation's own view of the device, made for its first generated swapchain. With <see cref="SetupLock"/> held.</summary>
    public GenerationDevice? Generation { get; set; }

    /// <summary>Guards <see cref="Resources"/> being made, and the counters below.</summary>
    public Lock SetupLock { get; } = new();

    public DeviceResources? Resources { get; set; }

    private int _swapchainNumbers;

    /// <summary>Swapchains the game has asked this device for.</summary>
    public int SwapchainsCreated => Volatile.Read(ref _swapchainNumbers);

    /// <summary>The number of the swapchain being created: each creation takes one, whatever thread it is on.</summary>
    public int NextSwapchainNumber() => Interlocked.Increment(ref _swapchainNumbers);

    /// <summary>
    /// The semaphores the menu's frames signalled on swapchains already destroyed, with when each was retired. The
    /// last present of a swapchain waits on one of them, and nothing tells the layer when the driver has finished
    /// that wait, so they outlive their swapchain by a moment. Guarded by <see cref="SetupLock"/>.
    /// </summary>
    public Queue<(VkSemaphore Semaphore, long RetiredNs)> RetiredSemaphores { get; } = new();

    /// <summary>Swapchains frames were generated for.</summary>
    public int SwapchainsGenerated { get; set; }

    /// <summary>The decision about the last swapchain, so that a storm of identical ones is logged once.</summary>
    public VfgRefusal? LastDecision { get; set; }

    /// <summary>What the log said in brackets about the last swapchain: the Vulkan error of a setup that failed, the structure that was not known.</summary>
    public string? LastDetail { get; set; }

    /// <summary>Swapchains whose creation was not logged because it repeated the one before.</summary>
    public int SwapchainsNotLogged { get; set; }

    /// <summary>Layer objects not destroyed because the GPU had not finished with them when their swapchain went.</summary>
    public int SwapchainsLeaked { get; set; }

    /// <summary>The fence waits of what drew on swapchains already destroyed.</summary>
    public long FenceWaits { get; set; }

    /// <summary>Presents a second on this device, over the last half second or more; 0 until that much has passed.</summary>
    public double PresentRate => Volatile.Read(ref _rateMilliHz) / 1000.0;

    /// <summary>
    /// The swapchain the menu may be drawn on and the status describes, by the game's handle: one frames are generated
    /// for, or one the layer left as the game asked. Allocates nothing.
    /// </summary>
    public MenuHost? FindHost(nint swapchain) =>
        (Generated.Count == 0 ? null : Generated.Find(swapchain)) ?? (Plain.Count == 0 ? null : (MenuHost?)Plain.Find(swapchain));

    /// <summary>
    /// Counts a present towards <see cref="PresentRate"/>, after <see cref="Stats"/> has: a comparison, and every half
    /// second a division. Any thread; two presenting at once may each start a window, which costs nothing but a
    /// window's figure.
    /// </summary>
    public void CountForRate(long nowNs)
    {
        var start = Volatile.Read(ref _rateStartNs);
        if (start != 0 && nowNs - start < RateWindowNs)
        {
            return;
        }

        var presents = Stats.Presents;
        if (start != 0 && nowNs > start)
        {
            Volatile.Write(ref _rateMilliHz, (presents - Volatile.Read(ref _rateStartPresents)) * 1_000_000_000_000L / (nowNs - start));
        }

        Volatile.Write(ref _rateStartPresents, presents);
        Volatile.Write(ref _rateStartNs, nowNs);
    }
}

/// <summary>Everything live in this process that the layer knows about.</summary>
internal static class LayerState
{
    public static readonly HandleTable<InstanceState> Instances = new();

    public static readonly HandleTable<DeviceState> Devices = new();

    private static int _instancesCreated;
    private static int _devicesCreated;
    private static int _fallbackLookups;

    public static int CountInstance() => Interlocked.Increment(ref _instancesCreated);

    public static int CountDevice() => Interlocked.Increment(ref _devicesCreated);

    /// <summary>True the first time only: a present whose queue's key matched no device and went to the only device there is.</summary>
    public static bool FirstFallbackLookup() => Interlocked.Increment(ref _fallbackLookups) == 1;
}
