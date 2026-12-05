using System.Runtime.InteropServices;
using NvVfgVk.Core.Diagnostics;
using NvVfgVk.Core.Frames;
using NvVfgVk.Core.Swapchains;
using NvVfgVk.Core.Time;
using NvVfgVk.Generation;
using NvVfgVk.Vfx;
using NvVfgVk.Vulkan;
using NvVfgVk.Vulkan.Dispatch;
using NvVfgVk.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// The swapchain as the game sees it and as it is. Every swapchain is decided about once, as it is created
/// (<see cref="Decide"/>): frames are generated for it, or it is created exactly as the game asked and the layer only
/// draws its menu over the game's own images, before they are presented, while the menu is open.
/// <para>
/// A swapchain left as the game asked says why (<see cref="VfgRefusal"/>), in the log, in the menu and in
/// <c>nvvfg ctl status</c>. One frames are generated for is a <see cref="GeneratedSwapchain"/>, whose calls
/// <see cref="GeneratedHooks"/> takes.
/// </para>
/// </summary>
internal static unsafe class SwapchainHooks
{
    /// <summary><c>VK_SWAPCHAIN_CREATE_MUTABLE_FORMAT_BIT_KHR</c>.</summary>
    private const uint MutableFormatFlag = 0x4;

    /// <summary><c>VK_SWAPCHAIN_CREATE_DEFERRED_MEMORY_ALLOCATION_BIT_EXT</c>.</summary>
    private const uint DeferredAllocationFlag = 0x8;

    /// <summary>Present id 2 (0x40), present wait 2 (0x80) and present timing (0x200): about presenting, which goes to the real swapchain.</summary>
    private const uint PassedFlags = 0x40 | 0x80 | 0x200;

    /// <summary>How long a swapchain's destruction waits for the menu's last frames on it before giving up on freeing what drew them.</summary>
    private const ulong DestroyWaitNs = 2_000_000_000;

    /// <summary>
    /// How long a destroyed swapchain's menu semaphores are kept before they are destroyed: the last present waits on
    /// one, and its wait is over within a frame of the drawing finishing.
    /// </summary>
    private const long SemaphoreGraceNs = 1_000_000_000;

    /// <summary>The first swapchains of a device are each logged; after that only one that differs from the one before.</summary>
    private const int AlwaysLogged = 4;

    [UnmanagedCallersOnly]
    public static VkResult CreateSwapchain(VkDevice device, VkSwapchainCreateInfoKHR* createInfo, VkAllocationCallbacks* allocator, VkSwapchainKHR* swapchain)
    {
        var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
        if (state is null || state.Dispatch.CreateSwapchainKHR == null)
        {
            return VkResult.ErrorInitializationFailed;
        }

        if (createInfo == null || swapchain == null)
        {
            return state.Dispatch.CreateSwapchainKHR(device, createInfo, allocator, swapchain);
        }

        var refusal = VfgRefusal.SetupFailed;
        string? detail = null;
        var number = state.NextSwapchainNumber();
        var asked = createInfo;
        VkSwapchainCreateInfoKHR withoutOld;
        try
        {
            Sweep(state, all: false);

            // One frames were generated for stops here, whatever is made in its place: its real swapchain, whose
            // handle the game holds, is the old swapchain of the one made now, and it says out of date from now on.
            if (createInfo->oldSwapchain.Handle != 0 && state.Generated.Count != 0
                && state.Generated.Find((nint)createInfo->oldSwapchain.Handle) is { } old)
            {
                old.Engine.Retire();
            }

            // The one decision. Where it comes out None, frame generation makes the swapchain in the game's place,
            // here, and returns; a setup that fails turns it into SetupFailed and the game's swapchain is made as
            // asked below.
            refusal = Decide(state, createInfo, out detail);
            if (refusal == VfgRefusal.None)
            {
                var generated = Generate(state, createInfo, allocator, number, out var made, out var oldRetired, out detail);
                if (generated is not null)
                {
                    *swapchain = generated.Handle;
                    LogDecision(state, createInfo, number, VfgRefusal.None, null);
                    NoteGenerated(state, createInfo, generated);
                    return VkResult.Success;
                }

                if (made is VkResult.ErrorOutOfDateKHR or VkResult.ErrorSurfaceLostKHR or VkResult.ErrorNativeWindowInUseKHR or VkResult.ErrorDeviceLost)
                {
                    // What the surface or the device said, which the game's own swapchain would have been told too.
                    LogDecision(state, createInfo, number, VfgRefusal.SetupFailed, detail);
                    return made;
                }

                refusal = VfgRefusal.SetupFailed;
                if (oldRetired)
                {
                    // The old swapchain went with the attempt: the game's own is made without one.
                    withoutOld = *createInfo;
                    withoutOld.oldSwapchain = default;
                    asked = &withoutOld;
                }
            }
        }
#pragma warning disable CA1031 // Nothing is thrown into native code: whatever went wrong, the swapchain is created as asked.
        catch (Exception e)
#pragma warning restore CA1031
        {
            refusal = VfgRefusal.SetupFailed;
            detail = e.Message;
        }

        var result = state.Dispatch.CreateSwapchainKHR(device, asked, allocator, swapchain);
        LogDecision(state, createInfo, number, refusal, detail);
        if (result == VkResult.Success && swapchain->Handle != 0 && refusal != VfgRefusal.PassThrough)
        {
            NotePlain(state, createInfo, *swapchain, number, refusal, detail);
        }

        return result;
    }

    /// <summary>
    /// Whether frames are generated for a swapchain, and if not why. What the request alone rules out comes first; then
    /// what the device, the SDK and the surface lack. Makes frame generation's view of the device the first time, and
    /// nothing on the GPU.
    /// </summary>
    internal static VfgRefusal Decide(DeviceState state, VkSwapchainCreateInfoKHR* info, out string? detail)
    {
        detail = null;
        if (LayerRuntime.PassThrough)
        {
            return VfgRefusal.PassThrough;
        }

        var unknown = SwapchainChain.FirstUnknown(info->pNext);
        var request = new SwapchainRequest(
            TakesFormat(info->imageFormat, info->imageColorSpace),
            (int)Math.Min(info->imageExtent.width, int.MaxValue),
            (int)Math.Min(info->imageExtent.height, int.MaxValue),
            (int)Math.Min(info->imageArrayLayers, int.MaxValue),
            ((uint)info->flags & ~(MutableFormatFlag | DeferredAllocationFlag | PassedFlags)) != 0
                || info->presentMode is VkPresentModeKHR.SharedDemandRefresh or VkPresentModeKHR.SharedContinuousRefresh,
            unknown != 0,
            IsHdr(info->imageColorSpace));
        var refusal = VfgRefusals.OfRequest(request);
        if (refusal == VfgRefusal.UnknownStructure)
        {
            detail = unknown == SwapchainChain.TooLong ? "a pNext chain too long to look through" : $"sType {(int)unknown}";
        }

        if (refusal != VfgRefusal.None)
        {
            return refusal;
        }

        if (state.NoGeneration is { } why)
        {
            detail = why;
            return VfgRefusal.NoDeviceSupport;
        }

        if (LayerRuntime.Sdk.Location is null)
        {
            return VfgRefusal.NoSdk;
        }

        if (EnsureGeneration(state, out detail) is not { } generation)
        {
            return VfgRefusal.NoDeviceSupport;
        }

        // What the surface and the format need: the layer's queue presents to it, its images are copied to.
        detail = FrameGenSwapchain.Refusal(generation, info);
        return detail is null ? VfgRefusal.None : VfgRefusal.NoDeviceSupport;
    }

    /// <summary>
    /// An HDR colour space: the game's own HDR, or the HDR10 swapchain nv-hdr-vk makes of the game's when it is nearer
    /// the game than this layer. What says the pictures are HDR when they are in a format frames are not generated in.
    /// </summary>
    internal static bool IsHdr(VkColorSpaceKHR colorSpace) => colorSpace is VkColorSpaceKHR.Hdr10St2084EXT or VkColorSpaceKHR.Hdr10HlgEXT
        or VkColorSpaceKHR.ExtendedSrgbLinearEXT or VkColorSpaceKHR.ExtendedSrgbNonLinearEXT or VkColorSpaceKHR.Bt2020LinearEXT
        or VkColorSpaceKHR.Bt709LinearEXT or VkColorSpaceKHR.DolbyVisionEXT;

    /// <summary>
    /// The formats frames are generated in (<see cref="GenerationFormat.Of"/>): 8 bits a channel of RGBA or BGRA, 10 bits
    /// of A2B10G10R10 in SDR or HDR10, and half floats in scRGB, linear BT.2020 or SDR.
    /// </summary>
    internal static bool TakesFormat(VkFormat format, VkColorSpaceKHR colorSpace) => GenerationFormat.Of(format, colorSpace) is not null;

    /// <summary>Frame generation's view of the device, made once; null with why when the device does not tell which GPU it is.</summary>
    private static GenerationDevice? EnsureGeneration(DeviceState state, out string? why)
    {
        why = null;
        if (state.Generation is { } existing)
        {
            return existing;
        }

        var resources = EnsureResources(state);
        lock (state.SetupLock)
        {
            if (state.Generation is { } made)
            {
                return made;
            }

            Span<byte> uuid = stackalloc byte[16];
            if (state.Instance is not { } instance || !GenerationDevice.TryReadUuid(instance.Dispatch, state.PhysicalDevice, uuid))
            {
                why = "the device's UUID, which finds it among CUDA's, cannot be read";
                return null;
            }

            var families = new uint[state.QueueRequests.Length];
            for (var i = 0; i < families.Length; i++)
            {
                families[i] = state.QueueRequests[i].Family;
            }

            var generation = new GenerationDevice(resources.Device, instance.Dispatch, state.PhysicalDevice, state.LayerQueue, state.LayerQueueFamily, families, uuid, state.SetLoaderData, state.PresentWait, state.PresentTiming);
            state.Generation = generation;
            return generation;
        }
    }

    /// <summary>
    /// Makes the swapchain frames are generated for, with its real swapchain. Null when it could not be made, with
    /// <paramref name="result"/> from the real swapchain's creation and whether the game's old swapchain went with
    /// the attempt.
    /// </summary>
    private static GeneratedSwapchain? Generate(DeviceState state, VkSwapchainCreateInfoKHR* info, VkAllocationCallbacks* allocator, int number, out VkResult result, out bool oldRetired, out string? detail)
    {
        result = VkResult.ErrorInitializationFailed;
        oldRetired = false;
        detail = null;
        var sdk = LayerRuntime.Sdk.Location!;
        var deviceNumber = state.Number;
        var settings = new FrameGenSettings
        {
            Options = ReadOptions,
            Sdk = new VfxSdkLocation { Directory = sdk.CoreDirectory, FeatureDirectory = sdk.FeatureDirectory, Source = VfxSdkSource.Explicit },
            Log = line =>
            {
                LayerLog.Buffer.Write(LogLevel.Info, $"device {deviceNumber} swapchain {number}: {line}");
                LayerLog.Flush();
            },
        };

        FrameGenSwapchain? engine;
        try
        {
            engine = FrameGenSwapchain.Create(state.Generation!, info, allocator, info->oldSwapchain, settings, out result);
        }
        catch (VulkanException e)
        {
            // Before the surface was asked anything: the old swapchain is as it was.
            detail = e.Message;
            return null;
        }

        if (engine is null)
        {
            oldRetired = info->oldSwapchain.Handle != 0;
            detail = $"the real swapchain could not be made: {result}";
            return null;
        }

        return new GeneratedSwapchain(engine, number, info, state.Resources!.DrawFamilies);
    }

    /// <summary>The settings as they are now, as frame generation takes them: read for every frame the game presents.</summary>
    private static GenerationOptions ReadOptions()
    {
        var vfg = LayerRuntime.Settings.Current.Value.Vfg;
        return new GenerationOptions(vfg.Enabled, vfg.Multiplier, (VfgMode)(int)vfg.Quality, vfg.ShotChangeDetection);
    }

    /// <summary>A swapchain frames are generated for is remembered, by the handle the game holds; the game gets its socket and has its keyboard listened to.</summary>
    private static void NoteGenerated(DeviceState state, VkSwapchainCreateInfoKHR* info, GeneratedSwapchain swapchain)
    {
        try
        {
            var surface = state.Instance?.Surfaces.Find((nint)info->surface.Handle);
            swapchain.Surface = surface;
            var handle = (nint)swapchain.Handle.Handle;

            // A handle seen before is one the game destroyed where the layer did not see it.
            if (state.Generated.Add(handle, swapchain) is { } stale)
            {
                ReleaseGenerated(state, stale, null);
            }

            if (state.Plain.Count != 0 && state.Plain.Remove(handle) is { } plain)
            {
                ReleasePlain(state, plain);
            }

            LayerControl.OnSwapchain(surface);
        }
#pragma warning disable CA1031 // The game has its swapchain whether or not the layer can say anything about it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// A swapchain frames are generated for is going: the menu lets go of it once the GPU has finished its copies,
    /// and the engine destroys everything of it, the real swapchain too.
    /// </summary>
    public static void ReleaseGenerated(DeviceState state, GeneratedSwapchain swapchain, VkAllocationCallbacks* allocator)
    {
        // What it made, in name=value pairs that the tests and the benchmark notes read.
        var made = swapchain.Engine.Generation;
        if (state.IsLogged)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} swapchain {swapchain.Number} destroyed: frames_generated={made.Generated} frames_skipped={made.Skipped} multiplier={made.Multiplier} generation_us={(long)(made.GenerationMs * 1000)} refresh_us={(long)(made.RefreshMs * 1000)} state={made.Phase.ToString().ToLowerInvariant()}");
        }

        var idle = swapchain.Engine.WaitForCopies((long)DestroyWaitNs);
        LayerMenu.OnSwapchainReleased(swapchain, idle);
        if (!idle)
        {
            lock (state.SetupLock)
            {
                state.SwapchainsLeaked++;
            }

            LayerLog.Buffer.Write(LogLevel.Warning, $"device {state.Number} swapchain {swapchain.Number}: the GPU had not finished copying the game's last frames after {DestroyWaitNs / 1_000_000_000} s");
            LayerLog.Flush();
        }

        swapchain.Engine.Destroy(allocator);
    }

    /// <summary>
    /// A swapchain that is left as the game asked is remembered, with the reason, and the game gets its socket and
    /// has its keyboard listened to: the menu opens on it and says why frames are not generated, and so does
    /// <c>nvvfg ctl status</c>. Not one of a layer told to pass everything through, which does nothing at all.
    /// </summary>
    private static void NotePlain(DeviceState state, VkSwapchainCreateInfoKHR* info, VkSwapchainKHR swapchain, int number, VfgRefusal refusal, string? detail)
    {
        try
        {
            // A handle seen before is one the game destroyed where the layer did not see it.
            var surface = state.Instance?.Surfaces.Find((nint)info->surface.Handle);
            if (state.Plain.Add((nint)swapchain.Handle, new PlainSwapchain(swapchain, number, info, refusal, detail) { Surface = surface }) is { } stale)
            {
                ReleasePlain(state, stale);
            }

            LayerControl.OnSwapchain(surface);
        }
#pragma warning disable CA1031 // The game has its swapchain whether or not the layer can say anything about it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// A present while the menu is open: the menu's frame is drawn over the image of one of the present's swapchains,
    /// in a submission that waits on what the present was to wait on, and the present waits on that submission. When
    /// there is nothing to draw, or it cannot be drawn, the present goes down as the game made it.
    /// </summary>
    /// <param name="state">The device.</param>
    /// <param name="queue">The queue the game presents on.</param>
    /// <param name="info">The game's present info.</param>
    /// <param name="belowNs">Set to the time spent in the chain's own <c>vkQueuePresentKHR</c>.</param>
    /// <param name="asideAllocated">Set to the bytes the menu allocated: none, unless something was changed in it.</param>
    /// <param name="withMenu">Set to whether the menu's frame was made for this present.</param>
    public static VkResult PresentPlain(DeviceState state, VkQueue queue, VkPresentInfoKHR* info, long* belowNs, long* asideAllocated, bool* withMenu)
    {
        *asideAllocated = 0;
        *withMenu = false;
        VkSemaphore done = default;
        var drawn = false;
        try
        {
            drawn = info->pImageIndices != null && DrawOnPlain(state, queue, info, asideAllocated, &done, withMenu);
        }
#pragma warning disable CA1031 // A menu that cannot be drawn is a present without it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        var before = MonotonicTime.NowNs;
        VkResult presented;
        if (!drawn)
        {
            // As the game made it, to the pointer.
            presented = state.Dispatch.QueuePresentKHR(queue, info);
            *belowNs = MonotonicTime.NowNs - before;
            return presented;
        }

        // The submission has waited on the game's semaphores; the present waits on the submission.
        var below = *info;
        below.waitSemaphoreCount = 1;
        below.pWaitSemaphores = &done;
        presented = state.Dispatch.QueuePresentKHR(queue, &below);
        *belowNs = MonotonicTime.NowNs - before;
        if (presented is VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory)
        {
            // The present was not queued, so its wait will never happen.
            Drain(state, queue, &done, 1);
        }

        return presented;
    }

    /// <summary>True when the menu's frame was submitted: <paramref name="done"/> is then what the present waits on.</summary>
    private static bool DrawOnPlain(DeviceState state, VkQueue queue, VkPresentInfoKHR* info, long* asideAllocated, VkSemaphore* done, bool* withMenu)
    {
        if (LayerMenu.Begin(state, info, MonotonicTime.NowNs, out *asideAllocated) is not { } host)
        {
            return false;
        }

        *withMenu = true;
        try
        {
            if (host is not PlainSwapchain shown)
            {
                // A swapchain frames are generated for draws the menu into its own frames.
                return false;
            }

            if (shown.Drawing is not { } drawing || state.Resources is not { } resources)
            {
                LayerMenu.Refuse(state, shown, "nothing was made to draw it with");
                return false;
            }

            if (!resources.TryFamilyOf(queue, out var family) || Array.IndexOf(resources.DrawFamilies, family) < 0)
            {
                // Said, and not tried again: the menu is open and this is why it is not to be seen.
                LayerMenu.Refuse(state, shown, "the queue the game presents on cannot draw");
                return false;
            }

            for (var i = 0u; i < info->swapchainCount; i++)
            {
                if (info->pSwapchains[i].Handle == shown.Swapchain.Handle)
                {
                    var drawn = drawing.TryDraw(queue, family, info->pImageIndices[i], info->waitSemaphoreCount, info->pWaitSemaphores, LayerMenu.Overlay, out *done);
                    if (!drawn && drawing.LastDrawFailed)
                    {
                        LayerMenu.Refuse(state, shown, "a frame of it could not be submitted");
                    }

                    return drawn;
                }
            }

            return false;
        }
        finally
        {
            LayerMenu.End();
        }
    }

    /// <summary>Frees what was made to draw the menu on a swapchain the layer left alone. Nothing, for all but the one the menu was shown on.</summary>
    public static void ReleasePlain(DeviceState state, PlainSwapchain swapchain)
    {
        var drawing = swapchain.Drawing;
        var idle = drawing?.WaitIdle(DestroyWaitNs) ?? true;
        LayerMenu.OnSwapchainReleased(swapchain, idle);
        if (drawing is null)
        {
            return;
        }

        if (!idle)
        {
            lock (state.SetupLock)
            {
                state.SwapchainsLeaked++;
            }

            LayerLog.Buffer.Write(LogLevel.Warning, $"device {state.Number} swapchain {swapchain.Number}: the GPU had not finished the menu's last frames after {DestroyWaitNs / 1_000_000_000} s; what drew them is not freed");
            LayerLog.Flush();
            return;
        }

        var semaphores = new VkSemaphore[drawing.ImageCount];
        var detached = drawing.DetachSemaphores(semaphores);
        var now = MonotonicTime.NowNs;
        lock (state.SetupLock)
        {
            state.FenceWaits += drawing.FenceWaits;
            for (var i = 0; i < detached; i++)
            {
                state.RetiredSemaphores.Enqueue((semaphores[i], now));
            }
        }

        drawing.Dispose();
    }

    [UnmanagedCallersOnly]
    public static void DestroySwapchain(VkDevice device, VkSwapchainKHR swapchain, VkAllocationCallbacks* allocator)
    {
        var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
        if (state is null || state.Dispatch.DestroySwapchainKHR == null)
        {
            return;
        }

        try
        {
            if (swapchain.Handle != 0 && state.Generated.Count != 0 && state.Generated.Remove((nint)swapchain.Handle) is { } generated)
            {
                // The real swapchain is the engine's to destroy, with everything else of it.
                ReleaseGenerated(state, generated, allocator);
                Sweep(state, all: false);
                return;
            }

            if (swapchain.Handle != 0 && state.Plain.Count != 0 && state.Plain.Remove((nint)swapchain.Handle) is { } plain)
            {
                ReleasePlain(state, plain);
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        state.Dispatch.DestroySwapchainKHR(device, swapchain, allocator);
        try
        {
            Sweep(state, all: false);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// Destroys the semaphores of destroyed swapchains that have been kept long enough, or all of them when the device
    /// itself is going (the game has then finished with everything on it). Called where swapchains are made and
    /// destroyed, never at a present.
    /// </summary>
    public static void Sweep(DeviceState state, bool all)
    {
        if (state.Dispatch.DestroySemaphore == null)
        {
            return;
        }

        var now = MonotonicTime.NowNs;
        while (true)
        {
            VkSemaphore semaphore;
            lock (state.SetupLock)
            {
                if (!state.RetiredSemaphores.TryPeek(out var oldest) || (!all && now - oldest.RetiredNs < SemaphoreGraceNs))
                {
                    return;
                }

                semaphore = state.RetiredSemaphores.Dequeue().Semaphore;
            }

            state.Dispatch.DestroySemaphore(state.Device, semaphore, null);
        }
    }

    /// <summary>
    /// Waits, on the queue, on a semaphore that the menu's frame signals and that no present is going to wait on. An
    /// empty submission: it costs nothing and blocks nothing, and it leaves the semaphore unsignalled for its next use.
    /// </summary>
    private static void Drain(DeviceState state, VkQueue queue, VkSemaphore* semaphores, uint count)
    {
        var stages = stackalloc VkPipelineStageFlags[1];
        stages[0] = VkPipelineStageFlags.AllCommands;
        for (var i = 0u; i < count; i++)
        {
            var submit = new VkSubmitInfo { waitSemaphoreCount = 1, pWaitSemaphores = &semaphores[i], pWaitDstStageMask = stages };
            state.Dispatch.QueueSubmit(queue, 1, &submit, default);
        }
    }

    /// <summary>The device-wide things drawing needs, made the first time the menu is drawn on the device.</summary>
    internal static DeviceResources EnsureResources(DeviceState state)
    {
        lock (state.SetupLock)
        {
            if (state.Resources is { } existing)
            {
                return existing;
            }

            var instance = state.Instance!.Dispatch;
            var physical = state.PhysicalDevice;
            var device = state.Device;

            VkPhysicalDeviceMemoryProperties memory = default;
            instance.GetPhysicalDeviceMemoryProperties(physical, &memory);

            uint familyCount = 0;
            instance.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, null);
            familyCount = Math.Min(familyCount, 64);
            var families = stackalloc VkQueueFamilyProperties[(int)familyCount];
            new Span<VkQueueFamilyProperties>(families, (int)familyCount).Clear();
            instance.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, families);
            var flags = new VkQueueFlags[familyCount];
            for (var i = 0; i < flags.Length; i++)
            {
                flags[i] = families[i].queueFlags;
            }

            // Every queue the game can ever hold, so that a present's queue tells its family. A queue fetched down the
            // chain by a layer has to be shown to the loader before anything below will take it.
            var setLoaderData = (delegate* unmanaged<VkDevice, void*, VkResult>)state.SetLoaderData;
            var queues = new List<nint>();
            var queueFamilies = new List<uint>();
            foreach (var request in state.QueueRequests)
            {
                for (var index = 0u; request.Flags == 0 && index < Math.Min(request.Count, 256); index++)
                {
                    VkQueue queue = default;
                    state.Dispatch.GetDeviceQueue(device, request.Family, index, &queue);
                    if (queue.Handle == 0)
                    {
                        continue;
                    }

                    if (setLoaderData != null)
                    {
                        setLoaderData(device, (void*)queue.Handle);
                    }

                    queues.Add(queue.Handle);
                    queueFamilies.Add(request.Family);
                }
            }

            var resources = new DeviceResources(new ChainDevice(device, state.Dispatch, memory), state.SetLoaderData, [.. queues], [.. queueFamilies], flags);
            state.Resources = resources;
            return resources;
        }
    }

    internal static string SurfaceName(SurfaceKind kind) => kind switch
    {
        SurfaceKind.Wayland => "Wayland",
        SurfaceKind.Xcb => "X11 (xcb)",
        SurfaceKind.Xlib => "X11 (Xlib)",
        _ => "unknown",
    };

    /// <summary>
    /// One line for a swapchain's creation: what the game asked for and what became of it, in the words
    /// <see cref="LayerLogReport"/> reads back. A resize makes a swapchain for every size the window passes through,
    /// so after the first few only one whose outcome differs from the one before is logged; the rest are counted.
    /// </summary>
    internal static void LogDecision(DeviceState state, VkSwapchainCreateInfoKHR* info, int number, VfgRefusal refusal, string? detail)
    {
        try
        {
            bool logged;
            lock (state.SetupLock)
            {
                if (refusal == VfgRefusal.None)
                {
                    state.SwapchainsGenerated++;
                }

                logged = number <= AlwaysLogged || state.LastDecision != refusal;
                state.LastDecision = refusal;
                state.LastDetail = detail;
                if (!logged)
                {
                    state.SwapchainsNotLogged++;
                }
            }

            if (!logged)
            {
                return;
            }

            var asked = $"{info->imageExtent.width}x{info->imageExtent.height} {info->imageFormat} {info->imageColorSpace}";
            if (refusal == VfgRefusal.None)
            {
                LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} swapchain {number}: {asked}{LayerLogReport.Generated} ({detail})");
            }
            else
            {
                // A line holds 240 bytes: the reason's sentence always fits after what the swapchain is, the detail
                // (a structure's number, a Vulkan error) only sometimes, and then it has a line of its own.
                var level = refusal == VfgRefusal.SetupFailed ? LogLevel.Warning : LogLevel.Info;
                var left = $"device {state.Number} swapchain {number}: {asked}{LayerLogReport.WithoutGeneration}{refusal.Code()}: {refusal.Why()}";
                if (detail is null)
                {
                    LayerLog.Buffer.Write(level, $"{left}");
                }
                else if (System.Text.Encoding.UTF8.GetByteCount(left) + System.Text.Encoding.UTF8.GetByteCount(detail) + 3 <= LogMessage.Capacity)
                {
                    LayerLog.Buffer.Write(level, $"{left} ({detail})");
                }
                else
                {
                    LayerLog.Buffer.Write(level, $"{left}");
                    LayerLog.Buffer.Write(level, $"device {state.Number} swapchain {number}: {detail}");
                }

                if (refusal.Advice() is { Length: > 0 } advice)
                {
                    // A line of its own: a line holds 240 bytes, and after the reason there is no room for what to do.
                    LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} swapchain {number}: {advice}");
                }
            }

            LayerLog.Flush();
        }
#pragma warning disable CA1031 // A line in the log is never worth a swapchain.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
