using NvVfgVk.Core.Frames;
using NvVfgVk.Cuda;
using NvVfgVk.Vfx;
using NvVfgVk.Vulkan;
using NvVfgVk.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>Draws the menu over one of a frame-generation swapchain's images, in a command buffer of the presenting queue.</summary>
/// <param name="commands">Recording, on a queue of <paramref name="queueFamily"/>.</param>
/// <param name="imageIndex">The image, which is in <c>VK_IMAGE_LAYOUT_PRESENT_SRC_KHR</c> and must be left so.</param>
/// <param name="queueFamily">The family of the queue the commands are submitted on.</param>
/// <returns>True when something was recorded.</returns>
public delegate bool OverlayRecorder(VkCommandBuffer commands, uint imageIndex, uint queueFamily);

/// <summary>What a frame-generation swapchain is given besides the game's create info.</summary>
public sealed class FrameGenSettings
{
    /// <summary>The settings as they are now; read once for every frame the game presents.</summary>
    public required Func<GenerationOptions> Options { get; init; }

    /// <summary>Where NVIDIA's VFX SDK is, when it was found already; null looks where <see cref="VfxSdkLocator"/> does.</summary>
    public VfxSdkLocation? Sdk { get; init; }

    /// <summary>Where the swapchain says what happened to it (loads, failures). Called on any of its threads.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// A swapchain the layer stands in for, so that frames can be shown between the game's. The game is given the layer's
/// own images (proxies) for a swapchain whose handle is the real one's; it acquires them from the layer and presents
/// them to the layer. A presented frame is copied into memory CUDA shares; a pacing thread of the swapchain's own has
/// VFG make the frames between it and the one before, and shows them and then it on the real swapchain, from the
/// layer's own queue, spaced evenly over the time between the game's frames.
/// <para>
/// Interpolating needs the frame after, so a frame is shown later than without frame generation: by the
/// generated frames before it, at most one game frame, plus the time VFG takes. The game is held back at
/// acquire so that it is never more than one presented frame ahead of what is shown: that bounds the
/// latency and paces a game that could run faster than the display to the display's rate divided by the
/// multiplier.
/// </para>
/// <para>
/// Threads: the game calls <see cref="Acquire"/>, <see cref="Present"/>, <see cref="Release"/>,
/// <see cref="WaitForPresent"/> and the rest from any of its threads, as Vulkan allows for one swapchain; the pacing
/// thread alone acquires and presents the real swapchain and runs VFG; a set-up thread starts CUDA and the SDK and
/// imports the shared memory, and VFG loads on a thread of its own. Until all that is done, and whenever frame
/// generation is off, the game's frames are shown alone, still through the pacing thread.
/// </para>
/// </summary>
public sealed unsafe partial class FrameGenSwapchain : IDisposable
{
    /// <summary>Frames copied but not yet free for the next copy: one shown, one being made between, a few presented.</summary>
    private const int ExtraInputs = 3;

    /// <summary>The real frame of a game frame is acquired with this limit: a hidden window may not free an image for long.</summary>
    private const long RealAcquireTimeoutNs = 250_000_000;

    /// <summary><c>VK_SWAPCHAIN_CREATE_PRESENT_TIMING_BIT_EXT</c>: the real swapchain tells the display's refresh duration.</summary>
    private const VkSwapchainCreateFlagsKHR PresentTimingBit = (VkSwapchainCreateFlagsKHR)0x200;

    /// <summary>How often the real swapchain is asked for the display's refresh duration.</summary>
    private const long RefreshAskNs = 250_000_000;

    /// <summary>A refresh duration shorter than a 500 Hz display's, or longer than a 20 Hz one's, is not used.</summary>
    private const ulong ShortestRefreshNs = 2_000_000;
    private const ulong LongestRefreshNs = 50_000_000;

    /// <summary>How often frames are made again, to measure VFG, while the game's come too fast for it.</summary>
    private const long TooFastRetryNs = 1_000_000_000;

    /// <summary>Presents of the real swapchain queued and not yet shown, at most, where presents can be waited for.</summary>
    private const ulong PresentLead = 2;

    /// <summary>How long the pacing thread waits for a presented frame's copy before it is dropped.</summary>
    private const long CopyTimeoutNs = 1_000_000_000;

    private readonly GenerationDevice _device;
    private readonly FrameGenSettings _settings;
    private readonly object _gate = new();
    private VkAllocationCallbacks* _allocator;

    // The game's images.
    private readonly DeviceImage[] _proxies;
    private readonly ProxyState[] _proxyState;
    private readonly ulong[] _proxyInputValue;
    private readonly Queue<int> _freeProxies = new();
    private readonly Dictionary<uint, GameCommands> _gameCommands = [];

    // Frames copied for VFG and for showing, and the frames VFG makes.
    private readonly InteropBuffer[] _inputs;
    private readonly int[] _inputHolds;
    private readonly ulong[] _inputGeneratedRead;
    private readonly ulong[] _inputConsumedRead;
    private readonly InteropBuffer[][] _outputs;
    private readonly ulong[] _outputSetConsumed;
    private InteropTimeline? _input;
    private InteropTimeline? _consumed;
    private InteropTimeline? _generated;
    private ulong _inputValue;
    private ulong _consumedValue;
    private ulong _generatedValue;
    private int _nextInput;

    // The real swapchain and what showing a frame on it uses.
    private VkImage[] _realImages = [];
    private VkCommandPool _layerPool;
    private VkCommandBuffer[] _copyCommands = [];
    private VkFence[] _copyFences = [];
    private VkFence[] _acquireFences = [];
    private bool[] _acquireFencePending = [];
    private VkSemaphore[] _acquireSemaphores = [];

    /// <summary>The real swapchain was made with present timing, and can be asked for the refresh duration.</summary>
    private bool _realTiming;

    /// <summary>
    /// The display's refresh duration, in nanoseconds, as the real swapchain told it; 0 while it is not known (or
    /// cannot be: without present timing). Pacing thread only.
    /// </summary>
    private long _refreshNs;
    private long _refreshAskedNs;

    /// <summary>The id of the real swapchain's last present (pacing thread only).</summary>
    private ulong _realPresentId;
    private VkSemaphore[] _presentSemaphores = [];
    private VkSwapchainKHR _real;

    // Frames presented and not yet taken by the pacing thread.
    private readonly Queue<PendingFrame> _pending = new();

    /// <summary>How long the game has been held at acquire in all, in nanoseconds (under <see cref="_gate"/>).</summary>
    private long _heldNs;

    private Thread? _pacer;
    private Task _setUp = Task.CompletedTask;
    private VfgHost? _vfg;
    private volatile string? _setUpFailure;
    private GenerationProblem _setUpProblem;
    private volatile bool _stopping;
    private bool _retired;
    private bool _disposed;
    private VkResult _status = VkResult.Success;
    private ulong _presentedId;
    private VkHdrMetadataEXT _hdrMetadata;
    private bool _hdrMetadataPending;

    private FrameGenSwapchain(GenerationDevice device, FrameGenSettings settings, VkSwapchainCreateInfoKHR* info, VkAllocationCallbacks* allocator, int proxyCount, GenerationFormat format)
    {
        _device = device;
        _settings = settings;
        _allocator = allocator;
        Width = (int)info->imageExtent.width;
        Height = (int)info->imageExtent.height;
        Format = info->imageFormat;
        ColorSpace = info->imageColorSpace;
        Encoding = format;
        _proxies = new DeviceImage[proxyCount];
        _proxyState = new ProxyState[proxyCount];
        _proxyInputValue = new ulong[proxyCount];
        _inputs = new InteropBuffer[proxyCount + ExtraInputs];
        _inputHolds = new int[_inputs.Length];
        _inputGeneratedRead = new ulong[_inputs.Length];
        _inputConsumedRead = new ulong[_inputs.Length];
        _outputs = [new InteropBuffer[GenerationOptions.MaxMultiplier - 1], new InteropBuffer[GenerationOptions.MaxMultiplier - 1]];
        _outputSetConsumed = new ulong[2];
    }

    private enum ProxyState
    {
        Free = 0,
        Acquired,
        Presented,
    }

    /// <summary>The real swapchain: the handle the game is given for this one.</summary>
    public VkSwapchainKHR Handle => _real;

    /// <summary>The images the game draws to, in the order <c>vkGetSwapchainImagesKHR</c> returns them.</summary>
    public VkImage[] Images { get; private set; } = [];

    public int Width { get; }

    public int Height { get; }

    public VkFormat Format { get; }

    public VkColorSpaceKHR ColorSpace { get; }

    /// <summary>What the frames are to VFG: the format it is given, and whether half floats are turned into it.</summary>
    public GenerationFormat Encoding { get; }

    /// <summary>The real swapchain's present mode.</summary>
    public VkPresentModeKHR PresentMode { get; private set; }

    /// <summary>Draws the menu over a frame before it is copied. Set once the menu has images to draw to.</summary>
    public OverlayRecorder? Overlay { get; set; }

    /// <summary>
    /// True when the GPU has finished every copy of a presented frame, and with it whatever <see cref="Overlay"/>
    /// recorded: what the menu drew with may be destroyed. Waits for nothing.
    /// </summary>
    public bool CopiesFinished
    {
        get
        {
            ulong submitted;
            lock (_gate)
            {
                submitted = _inputValue;
            }

            return _input is null || _input.Value >= submitted;
        }
    }

    /// <summary>Waits up to <paramref name="timeoutNs"/> for <see cref="CopiesFinished"/>. False when it did not come.</summary>
    public bool WaitForCopies(long timeoutNs)
    {
        ulong submitted;
        lock (_gate)
        {
            submitted = _inputValue;
        }

        return _input is null || submitted == 0 || _input.Wait(submitted, timeoutNs);
    }

    /// <summary>
    /// Null when a swapchain like <paramref name="info"/> asks for can stand in for the game's on this device;
    /// otherwise why not, in words for the log and the menu.
    /// </summary>
    public static string? Refusal(GenerationDevice device, VkSwapchainCreateInfoKHR* info)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (info == null)
        {
            return "no create info";
        }

        if (!device.Dispatch.HasCudaInterop)
        {
            return "the device has no memory or timeline semaphores to share with CUDA";
        }

        if (GenerationFormat.Of(info->imageFormat, info->imageColorSpace) is null)
        {
            return $"VFG does not take {info->imageFormat} in {info->imageColorSpace} (8-bit RGBA or BGRA, 10-bit A2B10G10R10 in SDR or HDR10, or 16-bit float)";
        }

        if (info->imageArrayLayers != 1)
        {
            return $"the swapchain has {info->imageArrayLayers} layers";
        }

        // VK_SWAPCHAIN_CREATE_SPLIT_INSTANCE_BIND_REGIONS_BIT_KHR | VK_SWAPCHAIN_CREATE_PROTECTED_BIT_KHR.
        if (((uint)info->flags & 0x3u) != 0)
        {
            return "the swapchain is protected or split across devices";
        }

        var instance = device.Instance;
        VkSurfaceCapabilitiesKHR capabilities;
        if (instance.GetPhysicalDeviceSurfaceCapabilitiesKHR(device.PhysicalDevice, info->surface, &capabilities) != VkResult.Success)
        {
            return "the surface's capabilities could not be read";
        }

        if ((capabilities.supportedUsageFlags & VkImageUsageFlags.TransferDst) == 0)
        {
            return "the surface's images cannot be copied to";
        }

        VkBool32 supported = false;
        if (instance.GetPhysicalDeviceSurfaceSupportKHR(device.PhysicalDevice, device.QueueFamily, info->surface, &supported) != VkResult.Success || !supported)
        {
            return "the layer's queue cannot present to the surface";
        }

        VkImageFormatProperties properties;
        if (instance.GetPhysicalDeviceImageFormatProperties(device.PhysicalDevice, info->imageFormat, VkImageType.Image2D, VkImageTiling.Optimal, ProxyUsage(info), ProxyFlags(info), &properties) != VkResult.Success
            || properties.maxExtent.width < info->imageExtent.width || properties.maxExtent.height < info->imageExtent.height)
        {
            return $"an image of {info->imageFormat} with the swapchain's usage {info->imageUsage} cannot be made";
        }

        return null;
    }

    /// <summary>
    /// Makes the layer's images and buffers, then the real swapchain for <paramref name="info"/>'s surface (with
    /// <paramref name="oldReal"/> as its old swapchain), and starts the swapchain's threads. <see cref="Refusal"/> has
    /// returned null for <paramref name="info"/>.
    /// </summary>
    /// <param name="result">What <c>vkCreateSwapchainKHR</c> returned for the real swapchain, when it failed.</param>
    /// <returns>
    /// Null when the real swapchain, or what goes with it, could not be created (<paramref name="result"/> says why):
    /// <paramref name="oldReal"/> was passed to <c>vkCreateSwapchainKHR</c> and is retired. Nothing is left behind.
    /// </returns>
    /// <exception cref="VulkanException">
    /// The layer's own images or memory could not be made, before anything was asked of the surface: nothing is left
    /// behind and <paramref name="oldReal"/> is as it was.
    /// </exception>
    public static FrameGenSwapchain? Create(GenerationDevice device, VkSwapchainCreateInfoKHR* info, VkAllocationCallbacks* allocator, VkSwapchainKHR oldReal, FrameGenSettings settings, out VkResult result)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(settings);
        var proxyCount = (int)Math.Clamp(info->minImageCount, 3u, 8u);
        var format = GenerationFormat.Of(info->imageFormat, info->imageColorSpace)
            ?? throw new ArgumentException($"VFG does not take {info->imageFormat} in {info->imageColorSpace}.", nameof(info));
        var swapchain = new FrameGenSwapchain(device, settings, info, allocator, proxyCount, format);
        return swapchain.Build(info, oldReal, out result);
    }

    /// <summary>
    /// The game made a new swapchain with this one as its old one: the pacing thread stops, the real swapchain is
    /// handed on, and everything the game asks of this one from now on says it is out of date. Its images stay until
    /// the game destroys it.
    /// </summary>
    public VkSwapchainKHR Retire()
    {
        StopPacing();
        lock (_gate)
        {
            _retired = true;
            _status = VkResult.ErrorOutOfDateKHR;
            Monitor.PulseAll(_gate);
        }

        return _real;
    }

    /// <summary>
    /// <c>vkDestroySwapchainKHR</c>: as <see cref="Dispose"/>, with the allocator the game destroys the swapchain with
    /// (the one it was created with may be gone).
    /// </summary>
    public void Destroy(VkAllocationCallbacks* allocator)
    {
        _allocator = allocator;
        Dispose();
    }

    /// <summary>
    /// Stops the threads, waits for everything the layer submitted, and destroys every object of the swapchain,
    /// the real swapchain included.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopPacing();
        try
        {
            _setUp.Wait(TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
        }

        var d = _device.Dispatch;
        var device = _device.Handle;
        _input?.Wait(_inputValue, CopyTimeoutNs);
        _device.WaitIdle();
        _vfg?.Dispose();
        _vfg = null;

        foreach (var commands in _gameCommands.Values)
        {
            d.DestroyCommandPool(device, commands.Pool, null);
        }

        _gameCommands.Clear();
        foreach (var buffer in _inputs)
        {
            buffer?.Dispose();
        }

        foreach (var set in _outputs)
        {
            foreach (var buffer in set)
            {
                buffer?.Dispose();
            }
        }

        _input?.Dispose();
        _consumed?.Dispose();
        _generated?.Dispose();
        if (_layerPool.IsNotNull)
        {
            d.DestroyCommandPool(device, _layerPool, null);
        }

        foreach (var fence in _copyFences)
        {
            d.DestroyFence(device, fence, null);
        }

        foreach (var fence in _acquireFences)
        {
            d.DestroyFence(device, fence, null);
        }

        foreach (var semaphore in _acquireSemaphores)
        {
            d.DestroySemaphore(device, semaphore, null);
        }

        foreach (var semaphore in _presentSemaphores)
        {
            d.DestroySemaphore(device, semaphore, null);
        }

        foreach (var proxy in _proxies)
        {
            proxy?.Dispose();
        }

        if (_real.IsNotNull)
        {
            d.DestroySwapchainKHR(device, _real, _allocator);
            _real = default;
        }
    }

    private void StopPacing()
    {
        lock (_gate)
        {
            _stopping = true;
            Monitor.PulseAll(_gate);
        }

        if (_pacer is { IsAlive: true } pacer && pacer != Thread.CurrentThread)
        {
            pacer.Join(TimeSpan.FromSeconds(5));
        }
    }

    private static VkImageCreateFlags ProxyFlags(VkSwapchainCreateInfoKHR* info)
    {
        // VK_SWAPCHAIN_CREATE_MUTABLE_FORMAT_BIT_KHR: views of other formats, and usage only some of them allow.
        var mutable = ((uint)info->flags & 0x4u) != 0;
        var sibling = info->imageFormat is VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb or VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb;
        return mutable ? VkImageCreateFlags.MutableFormat | VkImageCreateFlags.ExtendedUsage : sibling ? VkImageCreateFlags.MutableFormat : 0;
    }

    private static VkImageUsageFlags ProxyUsage(VkSwapchainCreateInfoKHR* info) =>
        info->imageUsage | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled;

    private FrameGenSwapchain? Build(VkSwapchainCreateInfoKHR* info, VkSwapchainKHR oldReal, out VkResult result)
    {
        result = VkResult.Success;
        try
        {
            CreateProxies(info);
            CreateBuffers();
        }
        catch
        {
            Dispose();
            throw;
        }

        // From here the old swapchain is retired whatever happens, and a failure says so by returning null.
        try
        {
            CreateRealSwapchain(info, oldReal, out result);
            if (result != VkResult.Success)
            {
                Dispose();
                return null;
            }

            CreateRealResources();
            Start();
            return this;
        }
        catch (Exception e)
        {
            Dispose();
            result = e is VulkanException { Result: < 0 } v ? v.Result : VkResult.ErrorInitializationFailed;
            return null;
        }
    }

    private void CreateProxies(VkSwapchainCreateInfoKHR* info)
    {
        // The game's own format list, where it gave one for a mutable swapchain, goes to its images too.
        VkImageFormatListCreateInfo* list = null;
        for (var item = (VkBaseInStructure*)info->pNext; item != null; item = item->pNext)
        {
            if (item->sType == VkStructureType.ImageFormatListCreateInfo)
            {
                list = (VkImageFormatListCreateInfo*)item;
            }
        }

        VkImageFormatListCreateInfo formats = list == null ? default : *list;
        formats.pNext = null;
        var image = new VkImageCreateInfo
        {
            pNext = list == null ? null : &formats,
            flags = ProxyFlags(info),
            imageType = VkImageType.Image2D,
            format = info->imageFormat,
            extent = new VkExtent3D(info->imageExtent.width, info->imageExtent.height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = ProxyUsage(info),
            sharingMode = info->imageSharingMode,
            queueFamilyIndexCount = info->imageSharingMode == VkSharingMode.Concurrent ? info->queueFamilyIndexCount : 0,
            pQueueFamilyIndices = info->imageSharingMode == VkSharingMode.Concurrent ? info->pQueueFamilyIndices : null,
            initialLayout = VkImageLayout.Undefined,
        };
        var images = new VkImage[_proxies.Length];
        for (var i = 0; i < _proxies.Length; i++)
        {
            _proxies[i] = DeviceImage.Create(_device.Device, &image);
            images[i] = _proxies[i].Image;
            _freeProxies.Enqueue(i);
        }

        Images = images;
    }

    private void CreateBuffers()
    {
        // Half floats are kept as they are, so that the game's own frames are shown untouched: VFG is given them in ten
        // bits, and its frames are turned back into half floats.
        var bufferFormat = Encoding.Half == HalfEncoding.None ? Encoding.Vfg : PixelFormat.Unknown;
        for (var i = 0; i < _inputs.Length; i++)
        {
            _inputs[i] = InteropBuffer.Create(_device, Width, Height, bufferFormat, Encoding.BytesPerPixel);
        }

        foreach (var set in _outputs)
        {
            for (var i = 0; i < set.Length; i++)
            {
                set[i] = InteropBuffer.Create(_device, Width, Height, bufferFormat, Encoding.BytesPerPixel);
            }
        }

        _input = InteropTimeline.Create(_device);
        _consumed = InteropTimeline.Create(_device);
        _generated = InteropTimeline.Create(_device);
    }
}
