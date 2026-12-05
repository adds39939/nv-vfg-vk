using System.Runtime.InteropServices;
using NvVfgVk.Cuda;
using NvVfgVk.Vulkan;
using NvVfgVk.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>
/// What every frame-generation swapchain of one game device shares: the device, the queue the layer added to it when
/// it was created (the game never sees that queue, so the layer's copies and presents never contend with the game for
/// one), and the CUDA context of the same GPU, made the first time a swapchain needs it.
/// <para>
/// The queue is the layer's alone, but several of the layer's threads use it (each swapchain's pacing thread, and a
/// game thread signalling an acquired image), so every submit and present on it is made under <see cref="Submit"/>'s
/// and <see cref="Present"/>'s lock, as Vulkan's external synchronisation of a queue requires.
/// </para>
/// </summary>
public sealed unsafe partial class GenerationDevice : IDisposable
{
    private readonly Lock _queueGate = new();
    private readonly Lock _cudaGate = new();
    private readonly byte[] _uuid;
    private CudaContext? _cuda;
    private string? _cudaFailure;
    private bool _disposed;

    /// <param name="device">The game's device and the functions of the chain below the layer.</param>
    /// <param name="instance">The functions of its instance.</param>
    /// <param name="physicalDevice">The physical device it was created on.</param>
    /// <param name="queue">The queue the layer added at the device's creation, already given the loader's dispatch.</param>
    /// <param name="queueFamily">That queue's family. It can draw, copy and present.</param>
    /// <param name="gameFamilies">The families of the game's own queues: the ones it may present from.</param>
    /// <param name="uuid">The physical device's <c>deviceUUID</c>, which CUDA reports for the same GPU.</param>
    /// <param name="setLoaderData">
    /// The loader's <c>pfnSetDeviceLoaderData</c> from the device's creation, or 0 (an application, which goes through
    /// the loader itself).
    /// </param>
    /// <param name="presentWait">The device has <c>presentId</c> and <c>presentWait</c> on: frames are shown in step with the display.</param>
    /// <param name="presentTiming">
    /// The device has <c>VK_EXT_present_timing</c> and <c>presentTiming</c> on, and the instance
    /// <c>VK_KHR_get_surface_capabilities2</c>: the display's refresh duration can be asked. Used with
    /// <paramref name="presentWait"/> only: the presents carry ids then, which is when a driver learns of the refresh.
    /// </param>
    public GenerationDevice(ChainDevice device, InstanceDispatch instance, VkPhysicalDevice physicalDevice, VkQueue queue, uint queueFamily, ReadOnlySpan<uint> gameFamilies, ReadOnlySpan<byte> uuid, nint setLoaderData = 0, bool presentWait = false, bool presentTiming = false)
    {
        HasPresentWait = presentWait && device is not null && device.Dispatch.WaitForPresentKHR != null;
        HasPresentTiming = HasPresentWait && presentTiming && device is not null && device.Dispatch.GetSwapchainTimingPropertiesEXT != null
            && instance is not null && instance.GetPhysicalDeviceSurfaceCapabilities2KHR != null;
        SetLoaderData = (delegate* unmanaged<VkDevice, nint, VkResult>)setLoaderData;
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(instance);
        if (uuid.Length != 16)
        {
            throw new ArgumentException("A device UUID is 16 bytes.", nameof(uuid));
        }

        Device = device;
        Instance = instance;
        PhysicalDevice = physicalDevice;
        Queue = queue;
        QueueFamily = queueFamily;
        _uuid = uuid.ToArray();
        Families = [.. new HashSet<uint>([.. gameFamilies, queueFamily]).Order()];
    }

    public ChainDevice Device { get; }

    /// <summary>
    /// Writes the loader's dispatch into a dispatchable handle the layer made itself (a command buffer), as the
    /// loader would have; null when there is no loader between (an application's own device).
    /// </summary>
#pragma warning disable CA1051 // A function pointer is called as a field.
    public readonly delegate* unmanaged<VkDevice, nint, VkResult> SetLoaderData;
#pragma warning restore CA1051

    public DeviceDispatch Dispatch => Device.Dispatch;

    /// <summary>
    /// The real swapchains' presents can be given ids and waited for (<c>VK_KHR_present_wait</c>): how far ahead of the
    /// display the frames are is bounded by that, and the refresh period is measured from it.
    /// </summary>
    public bool HasPresentWait { get; }

    /// <summary>
    /// The real swapchains can be made to tell the display's refresh duration (<c>VK_EXT_present_timing</c>), where
    /// their surface can: the game is then held to it with the frames made between its own.
    /// </summary>
    public bool HasPresentTiming { get; }

    public VkDevice Handle => Device.Handle;

    public InstanceDispatch Instance { get; }

    public VkPhysicalDevice PhysicalDevice { get; }

    /// <summary>The layer's queue.</summary>
    public VkQueue Queue { get; }

    public uint QueueFamily { get; }

    /// <summary>Every queue family the game or the layer submits on, in order, without repeats.</summary>
    public IReadOnlyList<uint> Families { get; }

    /// <summary>The physical device's UUID.</summary>
    public ReadOnlySpan<byte> Uuid => _uuid;

    /// <summary>
    /// The physical device's <c>deviceUUID</c> (<c>VkPhysicalDeviceIDProperties</c>), or false when the chain has no
    /// <c>vkGetPhysicalDeviceProperties2</c>.
    /// </summary>
    public static bool TryReadUuid(InstanceDispatch instance, VkPhysicalDevice physicalDevice, Span<byte> uuid)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (uuid.Length != 16 || instance.GetPhysicalDeviceProperties2 == null)
        {
            return false;
        }

        var id = new VkPhysicalDeviceIDProperties();
        var properties = new VkPhysicalDeviceProperties2 { pNext = &id };
        instance.GetPhysicalDeviceProperties2(physicalDevice, &properties);
        new ReadOnlySpan<byte>(id.deviceUUID, 16).CopyTo(uuid);
        return true;
    }

    /// <summary>
    /// The CUDA context of this GPU (its primary context, retained once for the device's life), made at the first call:
    /// CUDA is initialised, and the device whose UUID is this physical device's is looked for. Slow the first time (tens
    /// to hundreds of milliseconds), so never called on a game's thread. False, with the reason, when there is no CUDA
    /// driver or no CUDA device is this GPU; the answer is kept.
    /// </summary>
    public bool TryGetCuda(out CudaContext? context, out string? reason)
    {
        lock (_cudaGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cuda is null && _cudaFailure is null)
            {
                _cudaFailure = CreateCuda(out _cuda);
            }

            context = _cuda;
            reason = _cudaFailure;
            return context is not null;
        }
    }

    /// <summary><c>vkQueueSubmit</c> on the layer's queue.</summary>
    public VkResult Submit(VkSubmitInfo* info, VkFence fence)
    {
        lock (_queueGate)
        {
            return Dispatch.QueueSubmit(Queue, 1, info, fence);
        }
    }

    /// <summary><c>vkQueuePresentKHR</c> on the layer's queue.</summary>
    public VkResult Present(VkPresentInfoKHR* info)
    {
        lock (_queueGate)
        {
            return Dispatch.QueuePresentKHR(Queue, info);
        }
    }

    /// <summary><c>vkQueueWaitIdle</c> on the layer's queue: nothing the layer submitted is still running.</summary>
    public VkResult WaitIdle()
    {
        lock (_queueGate)
        {
            return Dispatch.QueueWaitIdle(Queue);
        }
    }

    /// <summary>
    /// <c>vkDeviceWaitIdle</c> for the game: it uses every queue of the device, the layer's too, which no other thread
    /// may use meanwhile, so the layer's threads wait for it at their next submission or present.
    /// </summary>
    public VkResult DeviceWaitIdle()
    {
        lock (_queueGate)
        {
            return Dispatch.DeviceWaitIdle(Handle);
        }
    }

    /// <summary>Releases the CUDA context. Every swapchain using it is gone.</summary>
    public void Dispose()
    {
        lock (_cudaGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cuda?.Dispose();
            _cuda = null;
        }
    }

    private string? CreateCuda(out CudaContext? context)
    {
        context = null;
        try
        {
            if (!CudaDriver.TryInitialize(out var reason))
            {
                return $"CUDA is not available: {reason}";
            }

            Span<byte> uuid = stackalloc byte[16];
            for (var i = 0; i < CudaDriver.DeviceCount; i++)
            {
                var device = CudaDriver.GetDevice(i);
                device.CopyUuid(uuid);
                if (uuid.SequenceEqual(_uuid))
                {
                    context = CudaContext.RetainPrimary(device);
                    return null;
                }
            }

            return "no CUDA device is the GPU the game draws on";
        }
        catch (Exception e) when (e is CudaException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return $"CUDA could not be started: {e.Message}";
        }
    }

    /// <summary>Closes a file descriptor nobody took (an export whose import failed).</summary>
    internal static void CloseDescriptor(int fd)
    {
        if (fd >= 0)
        {
            _ = Native.Close(fd);
        }
    }

    private static partial class Native
    {
        [LibraryImport("libc", EntryPoint = "close")]
        public static partial int Close(int fd);
    }
}
