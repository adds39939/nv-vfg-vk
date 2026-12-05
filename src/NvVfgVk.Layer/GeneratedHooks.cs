using System.Runtime.InteropServices;
using NvVfgVk.Core.Time;
using NvVfgVk.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// The swapchain functions a swapchain frames are generated for answers itself: the game's handle is the real
/// swapchain's, but its images are the layer's, acquired from and presented to the layer. Every one passes a
/// swapchain the layer left alone straight down the chain; each is offered only where the chain below has it, so a
/// function of an extension the game did not enable stays null. <c>vkDeviceWaitIdle</c> is here too: it uses the
/// layer's queue.
/// </summary>
internal static unsafe class GeneratedHooks
{
    /// <summary>How long a present naming several swapchains waits for the game's frame before it gives up.</summary>
    private const ulong SeveralWaitNs = 2_000_000_000;

    /// <summary>The device function this class takes by <paramref name="name"/>, or 0.</summary>
    public static nint Function(ReadOnlySpan<byte> name)
    {
        if (name.SequenceEqual("vkGetSwapchainImagesKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, uint*, VkImage*, VkResult>)&GetSwapchainImages;
        }

        if (name.SequenceEqual("vkAcquireNextImageKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, ulong, VkSemaphore, VkFence, uint*, VkResult>)&AcquireNextImage;
        }

        if (name.SequenceEqual("vkAcquireNextImage2KHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkAcquireNextImageInfoKHR*, uint*, VkResult>)&AcquireNextImage2;
        }

        if (name.SequenceEqual("vkReleaseSwapchainImagesEXT"u8) || name.SequenceEqual("vkReleaseSwapchainImagesKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkReleaseSwapchainImagesInfoKHR*, VkResult>)&ReleaseSwapchainImages;
        }

        if (name.SequenceEqual("vkWaitForPresentKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, ulong, ulong, VkResult>)&WaitForPresent;
        }

        if (name.SequenceEqual("vkWaitForPresent2KHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, PresentWait2Info*, VkResult>)&WaitForPresent2;
        }

        if (name.SequenceEqual("vkGetSwapchainStatusKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, VkResult>)&GetSwapchainStatus;
        }

        if (name.SequenceEqual("vkDeviceWaitIdle"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkResult>)&DeviceWaitIdle;
        }

        if (name.SequenceEqual("vkSetHdrMetadataEXT"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, uint, VkSwapchainKHR*, VkHdrMetadataEXT*, void>)&SetHdrMetadata;
        }

        return 0;
    }

    /// <summary>True when one of the swapchains <paramref name="info"/> presents is one frames are generated for. Allocates nothing.</summary>
    public static bool NamesGenerated(DeviceState state, VkPresentInfoKHR* info)
    {
        if (state.Generated.Count == 0 || info->pSwapchains == null)
        {
            return false;
        }

        for (var i = 0u; i < info->swapchainCount; i++)
        {
            if (state.Generated.Find((nint)info->pSwapchains[i].Handle) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A present that names a swapchain frames are generated for. Its frame goes to the engine, which copies it on
    /// <paramref name="queue"/> once the game's semaphores are signalled and shows it, and the frames made before it,
    /// from the layer's queue. While the menu is open on it, the menu is drawn over the frame in the same copy.
    /// </summary>
    /// <param name="state">The device.</param>
    /// <param name="queue">The queue the game presents on.</param>
    /// <param name="info">The game's present info.</param>
    /// <param name="asideAllocated">Set to the bytes the menu allocated: none, unless something was changed in it.</param>
    /// <param name="withMenu">Set to whether the menu's frame was made for this present.</param>
    public static VkResult Present(DeviceState state, VkQueue queue, VkPresentInfoKHR* info, long* asideAllocated, bool* withMenu)
    {
        *asideAllocated = 0;
        *withMenu = false;
        if (info->pImageIndices == null || info->swapchainCount == 0)
        {
            return VkResult.ErrorUnknown;
        }

        var family = FamilyOf(state, queue);
        GeneratedSwapchain? menuOn = null;
        try
        {
            if (LayerMenu.IsOpen && LayerMenu.Begin(state, info, MonotonicTime.NowNs, out *asideAllocated) is { } host)
            {
                *withMenu = true;
                if (host is GeneratedSwapchain generated)
                {
                    if (generated.Draws(family))
                    {
                        generated.MenuThisPresent = true;
                        menuOn = generated;
                    }
                    else
                    {
                        LayerMenu.Refuse(state, generated, "the queue the game presents on cannot draw");
                    }
                }
            }
        }
#pragma warning disable CA1031 // A menu that cannot be drawn is a present without it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        try
        {
            var chain = PresentChain.Of(info);
            if (info->swapchainCount == 1)
            {
                var result = state.Generated.Find((nint)info->pSwapchains[0].Handle) is { } only
                    ? only.Engine.Present(queue, family, info->pImageIndices[0], new ReadOnlySpan<VkSemaphore>(info->pWaitSemaphores, (int)info->waitSemaphoreCount), chain.Id(0), chain.Fence(0))
                    : state.Dispatch.QueuePresentKHR(queue, info);
                if (info->pResults != null)
                {
                    info->pResults[0] = result;
                }

                return result;
            }

            return PresentSeveral(state, queue, family, info, chain);
        }
        finally
        {
            if (menuOn is not null)
            {
                menuOn.MenuThisPresent = false;
            }

            if (*withMenu)
            {
                LayerMenu.End();
            }
        }
    }

    /// <summary>
    /// A present that names several swapchains, some of which frames are generated for: they go their separate ways,
    /// each on its own, so the game's semaphores (each of which only one wait may take) are waited for once, here, on
    /// the CPU. Rare enough that the wait costs nothing that matters.
    /// </summary>
    private static VkResult PresentSeveral(DeviceState state, VkQueue queue, uint family, VkPresentInfoKHR* info, PresentChain chain)
    {
        if (info->waitSemaphoreCount != 0)
        {
            var waited = WaitOnCpu(state, queue, info->waitSemaphoreCount, info->pWaitSemaphores);
            if (waited != VkResult.Success)
            {
                return waited;
            }
        }

        var worst = VkResult.Success;
        for (var i = 0u; i < info->swapchainCount; i++)
        {
            var handle = info->pSwapchains[i];
            VkResult result;
            if (state.Generated.Find((nint)handle.Handle) is { } generated)
            {
                result = generated.Engine.Present(queue, family, info->pImageIndices[i], default, chain.Id(i), chain.Fence(i));
            }
            else
            {
                // The game's own swapchain, alone, with its own entries of what the chain said for each swapchain.
                var id = chain.Id(i);
                var fence = chain.Fence(i);
                var ids = new VkPresentIdKHR { swapchainCount = 1, pPresentIds = &id };
                var fences = new VkSwapchainPresentFenceInfoKHR { swapchainCount = 1, pFences = &fence, pNext = id != 0 ? &ids : null };
                var one = new VkPresentInfoKHR
                {
                    pNext = fence.Handle != 0 ? &fences : id != 0 ? &ids : null,
                    swapchainCount = 1,
                    pSwapchains = &handle,
                    pImageIndices = &info->pImageIndices[i],
                };
                result = state.Dispatch.QueuePresentKHR(queue, &one);
            }

            if (info->pResults != null)
            {
                info->pResults[i] = result;
            }

            // An error over all else, the first one; then suboptimal over success.
            if (worst >= 0 && (result < 0 || (result > 0 && worst == VkResult.Success)))
            {
                worst = result;
            }
        }

        return worst;
    }

    /// <summary>Submits a batch that waits on <paramref name="semaphores"/> and waits for it on the CPU.</summary>
    private static VkResult WaitOnCpu(DeviceState state, VkQueue queue, uint count, VkSemaphore* semaphores)
    {
        var d = state.Dispatch;
        var fenceInfo = new VkFenceCreateInfo();
        VkFence fence;
        var result = d.CreateFence(state.Device, &fenceInfo, null, &fence);
        if (result != VkResult.Success)
        {
            return result;
        }

        try
        {
            var stages = stackalloc VkPipelineStageFlags[(int)count];
            for (var i = 0; i < count; i++)
            {
                stages[i] = VkPipelineStageFlags.AllCommands;
            }

            var submit = new VkSubmitInfo { waitSemaphoreCount = count, pWaitSemaphores = semaphores, pWaitDstStageMask = stages };
            result = d.QueueSubmit(queue, 1, &submit, fence);
            if (result != VkResult.Success)
            {
                return result;
            }

            result = d.WaitForFences(state.Device, 1, &fence, true, SeveralWaitNs);
            return result == VkResult.Timeout ? VkResult.ErrorDeviceLost : result;
        }
        finally
        {
            d.DestroyFence(state.Device, fence, null);
        }
    }

    /// <summary>The family of a queue of the game's; for one the device's creation did not announce, the family of the first the game asked for.</summary>
    private static uint FamilyOf(DeviceState state, VkQueue queue)
    {
        if (state.Resources is { } resources && resources.TryFamilyOf(queue, out var family))
        {
            return family;
        }

        return state.QueueRequests.Length != 0 ? state.QueueRequests[0].Family : state.LayerQueueFamily;
    }

    private static GeneratedSwapchain? Find(VkDevice device, VkSwapchainKHR swapchain, out DeviceState? state)
    {
        state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
        return state is null || state.Generated.Count == 0 ? null : state.Generated.Find((nint)swapchain.Handle);
    }

    [UnmanagedCallersOnly]
    private static VkResult GetSwapchainImages(VkDevice device, VkSwapchainKHR swapchain, uint* count, VkImage* images)
    {
        try
        {
            var generated = Find(device, swapchain, out var state);
            if (generated is null)
            {
                return state is null || state.Dispatch.GetSwapchainImagesKHR == null
                    ? VkResult.ErrorInitializationFailed
                    : state.Dispatch.GetSwapchainImagesKHR(device, swapchain, count, images);
            }

            var proxies = generated.Engine.Images;
            if (images == null)
            {
                *count = (uint)proxies.Length;
                return VkResult.Success;
            }

            var written = Math.Min(*count, (uint)proxies.Length);
            for (var i = 0; i < written; i++)
            {
                images[i] = proxies[i];
            }

            *count = written;
            return written < proxies.Length ? VkResult.Incomplete : VkResult.Success;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult AcquireNextImage(VkDevice device, VkSwapchainKHR swapchain, ulong timeout, VkSemaphore semaphore, VkFence fence, uint* index)
    {
        try
        {
            var generated = Find(device, swapchain, out var state);
            if (generated is null)
            {
                return state is null || state.Dispatch.AcquireNextImageKHR == null
                    ? VkResult.ErrorInitializationFailed
                    : state.Dispatch.AcquireNextImageKHR(device, swapchain, timeout, semaphore, fence, index);
            }

            var result = generated.Engine.Acquire(timeout, semaphore, fence, out var acquired);
            *index = acquired;
            return result;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult AcquireNextImage2(VkDevice device, VkAcquireNextImageInfoKHR* info, uint* index)
    {
        try
        {
            var generated = info == null ? null : Find(device, info->swapchain, out _);
            if (generated is null)
            {
                var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
                return state is null || state.Dispatch.AcquireNextImage2KHR == null
                    ? VkResult.ErrorInitializationFailed
                    : state.Dispatch.AcquireNextImage2KHR(device, info, index);
            }

            // One device of a group, always: the device mask has nothing else to say.
            var result = generated.Engine.Acquire(info->timeout, info->semaphore, info->fence, out var acquired);
            *index = acquired;
            return result;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult ReleaseSwapchainImages(VkDevice device, VkReleaseSwapchainImagesInfoKHR* info)
    {
        try
        {
            var generated = info == null ? null : Find(device, info->swapchain, out _);
            if (generated is null)
            {
                var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
                return state is null || state.Dispatch.ReleaseSwapchainImagesEXT == null
                    ? VkResult.ErrorInitializationFailed
                    : state.Dispatch.ReleaseSwapchainImagesEXT(device, info);
            }

            return generated.Engine.Release(new ReadOnlySpan<uint>(info->pImageIndices, (int)info->imageIndexCount));
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult WaitForPresent(VkDevice device, VkSwapchainKHR swapchain, ulong presentId, ulong timeout)
    {
        try
        {
            var generated = Find(device, swapchain, out var state);
            if (generated is null)
            {
                return state is null || state.Dispatch.WaitForPresentKHR == null
                    ? VkResult.ErrorInitializationFailed
                    : state.Dispatch.WaitForPresentKHR(device, swapchain, presentId, timeout);
            }

            return generated.Engine.WaitForPresent(presentId, timeout);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult WaitForPresent2(VkDevice device, VkSwapchainKHR swapchain, PresentWait2Info* info)
    {
        try
        {
            var generated = Find(device, swapchain, out var state);
            if (generated is null || info == null)
            {
                return state is null || state.Dispatch.WaitForPresent2KHR == null
                    ? VkResult.ErrorInitializationFailed
                    : state.Dispatch.WaitForPresent2KHR(device, swapchain, info);
            }

            return generated.Engine.WaitForPresent(info->PresentId, info->Timeout);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult GetSwapchainStatus(VkDevice device, VkSwapchainKHR swapchain)
    {
        try
        {
            var generated = Find(device, swapchain, out var state);
            if (generated is null)
            {
                return state is null || state.Dispatch.GetSwapchainStatusKHR == null
                    ? VkResult.ErrorInitializationFailed
                    : state.Dispatch.GetSwapchainStatusKHR(device, swapchain);
            }

            return generated.Engine.Status;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    /// <summary>
    /// The game waits for the whole device, which uses every queue of it: the layer's own queue is held for the call,
    /// so that its threads do not submit or present on it meanwhile (Vulkan has every queue synchronised for it).
    /// </summary>
    [UnmanagedCallersOnly]
    private static VkResult DeviceWaitIdle(VkDevice device)
    {
        try
        {
            var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
            if (state is null || state.Dispatch.DeviceWaitIdle == null)
            {
                return VkResult.ErrorDeviceLost;
            }

            return state.Generation is { } generation ? generation.DeviceWaitIdle() : state.Dispatch.DeviceWaitIdle(device);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorUnknown;
        }
    }

    [UnmanagedCallersOnly]
    private static void SetHdrMetadata(VkDevice device, uint count, VkSwapchainKHR* swapchains, VkHdrMetadataEXT* metadata)
    {
        try
        {
            var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
            if (state is null || state.Dispatch.SetHdrMetadataEXT == null || swapchains == null || metadata == null)
            {
                return;
            }

            // Each swapchain on its own: the engine keeps what was set for one of its own, which it sets on its real
            // swapchain, and the others go down as they came.
            for (var i = 0u; i < count; i++)
            {
                if (state.Generated.Count != 0 && state.Generated.Find((nint)swapchains[i].Handle) is { } generated)
                {
                    generated.Engine.SetHdrMetadata(metadata[i]);
                }
                else
                {
                    state.Dispatch.SetHdrMetadataEXT(device, 1, &swapchains[i], &metadata[i]);
                }
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary><c>VkPresentWait2InfoKHR</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PresentWait2Info
    {
        public VkStructureType SType;
        public void* PNext;
        public ulong PresentId;
        public ulong Timeout;
    }

    /// <summary>What a present's chain says for each of its swapchains: its present id, and the fence to signal when it is done with.</summary>
    private readonly struct PresentChain
    {
        private readonly ulong* _ids;
        private readonly VkFence* _fences;
        private readonly uint _count;

        private PresentChain(ulong* ids, VkFence* fences, uint count)
        {
            _ids = ids;
            _fences = fences;
            _count = count;
        }

        public static PresentChain Of(VkPresentInfoKHR* info)
        {
            ulong* ids = null;
            VkFence* fences = null;
            var links = 0;
            for (var item = (ChainHeader*)info->pNext; item != null && ++links <= SwapchainChain.MaxStructures; item = item->PNext)
            {
                // VkPresentIdKHR and VkPresentId2KHR have the same members; so do the swapchain_maintenance1 fences of
                // the extension and of the KHR extension.
                if (item->SType is VkStructureType.PresentIdKHR or VkStructureType.PresentId2KHR
                    && ((VkPresentIdKHR*)item)->swapchainCount == info->swapchainCount)
                {
                    ids = ((VkPresentIdKHR*)item)->pPresentIds;
                }
                else if (item->SType == VkStructureType.SwapchainPresentFenceInfoKHR
                    && ((VkSwapchainPresentFenceInfoKHR*)item)->swapchainCount == info->swapchainCount)
                {
                    fences = ((VkSwapchainPresentFenceInfoKHR*)item)->pFences;
                }
            }

            return new PresentChain(ids, fences, info->swapchainCount);
        }

        public ulong Id(uint i) => _ids == null || i >= _count ? 0 : _ids[i];

        public VkFence Fence(uint i) => _fences == null || i >= _count ? default : _fences[i];
    }
}
