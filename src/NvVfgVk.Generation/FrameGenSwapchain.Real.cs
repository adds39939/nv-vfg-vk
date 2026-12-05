using NvVfgVk.Platform.Time;
using NvVfgVk.Vulkan;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>The real swapchain: made, and shown to, by the layer alone.</summary>
public sealed unsafe partial class FrameGenSwapchain
{
    private int _copySlot;

    /// <summary>
    /// The present mode of the real swapchain for the one the game asked for. FIFO stays FIFO (and FIFO relaxed stays
    /// relaxed): the display's refresh paces the frames, and holds the game back when it could draw faster. A game that
    /// asked for no vertical sync gets mailbox where there is one, which never waits and never tears.
    /// </summary>
    internal static VkPresentModeKHR RealPresentMode(VkPresentModeKHR asked, ReadOnlySpan<VkPresentModeKHR> available) => asked switch
    {
        VkPresentModeKHR.FifoRelaxed when available.Contains(VkPresentModeKHR.FifoRelaxed) => VkPresentModeKHR.FifoRelaxed,
        VkPresentModeKHR.Mailbox or VkPresentModeKHR.Immediate when available.Contains(VkPresentModeKHR.Mailbox) => VkPresentModeKHR.Mailbox,
        VkPresentModeKHR.Immediate when available.Contains(VkPresentModeKHR.Immediate) => VkPresentModeKHR.Immediate,
        _ => VkPresentModeKHR.Fifo,
    };

    /// <summary>
    /// How many images the real swapchain asks for: under FIFO three (one shown, one waiting, one being copied to), so
    /// that no more than one frame waits for the display; otherwise one more, so that the layer never waits for one.
    /// </summary>
    internal static uint RealImageCount(VkPresentModeKHR mode, in VkSurfaceCapabilitiesKHR capabilities)
    {
        var wanted = mode is VkPresentModeKHR.Fifo or VkPresentModeKHR.FifoRelaxed ? Math.Max(capabilities.minImageCount, 3u) : Math.Max(capabilities.minImageCount + 1, 4u);
        return capabilities.maxImageCount == 0 ? wanted : Math.Min(wanted, capabilities.maxImageCount);
    }

    private void CreateRealSwapchain(VkSwapchainCreateInfoKHR* info, VkSwapchainKHR oldReal, out VkResult result)
    {
        var instance = _device.Instance;
        VkSurfaceCapabilitiesKHR capabilities;
        result = instance.GetPhysicalDeviceSurfaceCapabilitiesKHR(_device.PhysicalDevice, info->surface, &capabilities);
        if (result != VkResult.Success)
        {
            return;
        }

        uint modeCount = 0;
        result = instance.GetPhysicalDeviceSurfacePresentModesKHR(_device.PhysicalDevice, info->surface, &modeCount, null);
        if (result != VkResult.Success)
        {
            return;
        }

        var modes = stackalloc VkPresentModeKHR[(int)Math.Min(modeCount, 16u)];
        modeCount = Math.Min(modeCount, 16u);
        result = instance.GetPhysicalDeviceSurfacePresentModesKHR(_device.PhysicalDevice, info->surface, &modeCount, modes);
        if (result < 0)
        {
            return;
        }

        PresentMode = RealPresentMode(info->presentMode, new ReadOnlySpan<VkPresentModeKHR>(modes, (int)modeCount));
        _realTiming = _device.HasPresentTiming && SurfaceTellsTiming(info->surface);
        var create = *info;
        create.pNext = null;
        create.flags = _realTiming ? PresentTimingBit : 0;
        create.minImageCount = RealImageCount(PresentMode, capabilities);
        create.imageArrayLayers = 1;
        create.imageUsage = VkImageUsageFlags.TransferDst;
        create.imageSharingMode = VkSharingMode.Exclusive;
        create.queueFamilyIndexCount = 0;
        create.pQueueFamilyIndices = null;
        create.presentMode = PresentMode;
        create.oldSwapchain = oldReal;
        VkSwapchainKHR real;
        result = _device.Dispatch.CreateSwapchainKHR(_device.Handle, &create, _allocator, &real);
        if (_realTiming && result < 0 && result is not (VkResult.ErrorOutOfDateKHR or VkResult.ErrorSurfaceLostKHR or VkResult.ErrorNativeWindowInUseKHR or VkResult.ErrorDeviceLost))
        {
            // Without timing, which frames can be made without: the old swapchain is retired by the call that failed,
            // and is not named again.
            _realTiming = false;
            create.flags = 0;
            create.oldSwapchain = default;
            result = _device.Dispatch.CreateSwapchainKHR(_device.Handle, &create, _allocator, &real);
        }

        if (result == VkResult.Success)
        {
            _real = real;
        }
    }

    /// <summary>True when the surface's swapchains can tell the display's refresh duration (<c>VK_EXT_present_timing</c>).</summary>
    private bool SurfaceTellsTiming(VkSurfaceKHR surface)
    {
        var surfaceInfo = new VkPhysicalDeviceSurfaceInfo2KHR { surface = surface };
        var timing = new VkPresentTimingSurfaceCapabilitiesEXT();
        var capabilities = new VkSurfaceCapabilities2KHR { pNext = &timing };
        return _device.Instance.GetPhysicalDeviceSurfaceCapabilities2KHR(_device.PhysicalDevice, &surfaceInfo, &capabilities) == VkResult.Success
            && timing.presentTimingSupported;
    }

    /// <summary>
    /// The display's refresh duration, asked of the real swapchain at every show until the driver knows it (frames
    /// are not held to the display until then), then now and then: it changes when the window goes to another display,
    /// or the display's mode changes.
    /// </summary>
    private void AskRefresh(long nowNs)
    {
        if (!_realTiming || (_refreshNs > 0 && nowNs - _refreshAskedNs < RefreshAskNs))
        {
            return;
        }

        _refreshAskedNs = nowNs;
        var properties = new VkSwapchainTimingPropertiesEXT();
        ulong counter;
        if (_device.Dispatch.GetSwapchainTimingPropertiesEXT(_device.Handle, _real, &properties, &counter) == VkResult.Success)
        {
            _refreshNs = properties.refreshDuration is >= ShortestRefreshNs and <= LongestRefreshNs ? (long)properties.refreshDuration : 0;
        }
    }

    private void CreateRealResources()
    {
        var d = _device.Dispatch;
        var device = _device.Handle;
        uint count = 0;
        Vk.Check(d.GetSwapchainImagesKHR(device, _real, &count, null), "vkGetSwapchainImagesKHR");
        var images = new VkImage[count];
        fixed (VkImage* p = images)
        {
            Vk.Check(d.GetSwapchainImagesKHR(device, _real, &count, p), "vkGetSwapchainImagesKHR");
        }

        _realImages = images;

        // One copy slot more than images, and one more again: a slot's fence is waited for before its acquire
        // semaphore is used again, and the slot after the one in flight is usually free.
        var slots = images.Length + 2;
        var pool = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = _device.QueueFamily };
        VkCommandPool layerPool;
        Vk.Check(d.CreateCommandPool(device, &pool, null, &layerPool), "vkCreateCommandPool");
        _layerPool = layerPool;

        _copyCommands = new VkCommandBuffer[slots];
        var allocate = new VkCommandBufferAllocateInfo { commandPool = layerPool, level = VkCommandBufferLevel.Primary, commandBufferCount = (uint)slots };
        fixed (VkCommandBuffer* p = _copyCommands)
        {
            Vk.Check(d.AllocateCommandBuffers(device, &allocate, p), "vkAllocateCommandBuffers");
        }

        foreach (var commands in _copyCommands)
        {
            SetLoaderData(commands.Handle);
        }

        _copyFences = new VkFence[slots];
        _acquireFences = new VkFence[slots];
        _acquireFencePending = new bool[slots];
        _acquireSemaphores = new VkSemaphore[slots];
        var fenceInfo = new VkFenceCreateInfo { flags = VkFenceCreateFlags.Signaled };
        var unsignalled = new VkFenceCreateInfo();
        var semaphoreInfo = new VkSemaphoreCreateInfo();
        for (var i = 0; i < slots; i++)
        {
            VkFence fence;
            Vk.Check(d.CreateFence(device, &fenceInfo, null, &fence), "vkCreateFence");
            _copyFences[i] = fence;
            Vk.Check(d.CreateFence(device, &unsignalled, null, &fence), "vkCreateFence");
            _acquireFences[i] = fence;
            VkSemaphore semaphore;
            Vk.Check(d.CreateSemaphore(device, &semaphoreInfo, null, &semaphore), "vkCreateSemaphore");
            _acquireSemaphores[i] = semaphore;
        }

        _presentSemaphores = new VkSemaphore[images.Length];
        for (var i = 0; i < images.Length; i++)
        {
            VkSemaphore semaphore;
            Vk.Check(d.CreateSemaphore(device, &semaphoreInfo, null, &semaphore), "vkCreateSemaphore");
            _presentSemaphores[i] = semaphore;
        }
    }

    /// <summary>
    /// A command buffer the layer allocated is a dispatchable handle the loader has not seen: the layer's chain must
    /// write the loader's dispatch into it before it is used (<c>pfnSetDeviceLoaderData</c>).
    /// </summary>
    private void SetLoaderData(nint handle)
    {
        var setLoaderData = _device.SetLoaderData;
        if (setLoaderData != null)
        {
            _ = setLoaderData(_device.Handle, handle);
        }
    }

    /// <summary>
    /// Shows <paramref name="buffer"/>'s frame on the real swapchain: acquires an image (for at most
    /// <paramref name="acquireTimeoutNs"/>), copies the frame into it on the layer's queue once
    /// <paramref name="ready"/> has reached <paramref name="readyValue"/> (a value the CPU has seen reached, so the
    /// wait only orders memory), and presents it. False when no image came in time or the swapchain is lost; the
    /// reason is kept in the status the game is told.
    /// </summary>
    private bool ShowBuffer(InteropBuffer buffer, long acquireTimeoutNs, InteropTimeline ready, ulong readyValue, out ulong consumedValue)
    {
        consumedValue = 0;
        var d = _device.Dispatch;
        var device = _device.Handle;
        var slot = _copySlot;
        var fence = _copyFences[slot];
        if (d.WaitForFences(device, 1, &fence, true, (ulong)CopyTimeoutNs) != VkResult.Success)
        {
            return false;
        }

        // An acquire fence left signalling by a wait that gave up is waited for before the fence is used again.
        var acquireFence = _acquireFences[slot];
        if (_acquireFencePending[slot])
        {
            if (d.WaitForFences(device, 1, &acquireFence, true, (ulong)CopyTimeoutNs) != VkResult.Success)
            {
                return false;
            }

            Vk.Check(d.ResetFences(device, 1, &acquireFence), "vkResetFences");
            _acquireFencePending[slot] = false;
        }

        // In step with the display, where presents can be waited for: no more than PresentLead of this swapchain's
        // presents are queued and not yet shown.
        if (_device.HasPresentWait && _realPresentId >= PresentLead)
        {
            var shown = d.WaitForPresentKHR(device, _real, _realPresentId + 1 - PresentLead, (ulong)Math.Max(0, acquireTimeoutNs));
            if (shown == VkResult.Timeout)
            {
                return false;
            }

            if (shown != VkResult.Success)
            {
                NoteResult(shown);
                if (shown < 0)
                {
                    return false;
                }
            }
        }

        uint index;
        var acquired = d.AcquireNextImageKHR(device, _real, (ulong)Math.Max(0, acquireTimeoutNs), _acquireSemaphores[slot], acquireFence, &index);
        if (acquired is VkResult.Timeout or VkResult.NotReady)
        {
            return false;
        }

        NoteResult(acquired);
        if (acquired < 0)
        {
            return false;
        }

        // The image is told free before the display has let go of it; the fence says when it has. Waited for here, so
        // that this thread runs no more than the swapchain's images ahead of the display where presents cannot be
        // waited for.
        if (d.WaitForFences(device, 1, &acquireFence, true, (ulong)CopyTimeoutNs) == VkResult.Success)
        {
            Vk.Check(d.ResetFences(device, 1, &acquireFence), "vkResetFences");
        }
        else
        {
            _acquireFencePending[slot] = true;
        }

        _copySlot = (slot + 1) % _copyFences.Length;
        Vk.Check(d.ResetFences(device, 1, &fence), "vkResetFences");
        var commands = _copyCommands[slot];
        RecordShow(commands, buffer, _realImages[index]);

        consumedValue = ++_consumedValue;
        var acquireSemaphore = _acquireSemaphores[slot];
        var readySemaphore = ready.Semaphore;
        var waits = stackalloc VkSemaphore[] { acquireSemaphore, readySemaphore };
        var waitValues = stackalloc ulong[] { 0, readyValue };
        var waitStages = stackalloc VkPipelineStageFlags[] { VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Transfer };
        var signals = stackalloc VkSemaphore[] { _presentSemaphores[index], _consumed!.Semaphore };
        var signalValues = stackalloc ulong[] { 0, consumedValue };
        var timeline = new VkTimelineSemaphoreSubmitInfo
        {
            waitSemaphoreValueCount = 2,
            pWaitSemaphoreValues = waitValues,
            signalSemaphoreValueCount = 2,
            pSignalSemaphoreValues = signalValues,
        };
        var submit = new VkSubmitInfo
        {
            pNext = &timeline,
            waitSemaphoreCount = 2,
            pWaitSemaphores = waits,
            pWaitDstStageMask = waitStages,
            commandBufferCount = 1,
            pCommandBuffers = &commands,
            signalSemaphoreCount = 2,
            pSignalSemaphores = signals,
        };
        var submitted = _device.Submit(&submit, fence);
        if (submitted != VkResult.Success)
        {
            NoteResult(submitted < 0 ? submitted : VkResult.ErrorDeviceLost);
            return false;
        }

        ApplyHdrMetadata();
        var real = _real;
        var presentSemaphore = _presentSemaphores[index];
        var presentId = _realPresentId + 1;
        var ids = new VkPresentIdKHR { swapchainCount = 1, pPresentIds = &presentId };
        var present = new VkPresentInfoKHR
        {
            pNext = _device.HasPresentWait ? &ids : null,
            waitSemaphoreCount = 1,
            pWaitSemaphores = &presentSemaphore,
            swapchainCount = 1,
            pSwapchains = &real,
            pImageIndices = &index,
        };
        var presented = _device.Present(&present);
        NoteResult(presented);
        if (presented >= 0)
        {
            _realPresentId = presentId;
            AskRefresh(Monotonic.NowNs);
        }

        return true;
    }

    private void RecordShow(VkCommandBuffer commands, InteropBuffer buffer, VkImage image)
    {
        var d = _device.Dispatch;
        Vk.Check(d.ResetCommandBuffer(commands, 0), "vkResetCommandBuffer");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Vk.Check(d.BeginCommandBuffer(commands, &begin), "vkBeginCommandBuffer");

        // What the image held is not wanted: every pixel is copied over.
        Barrier(commands, image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal, 0, VkAccessFlags.TransferWrite, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Transfer);
        var region = new VkBufferImageCopy
        {
            bufferOffset = 0,
            bufferRowLength = buffer.RowTexels,
            bufferImageHeight = 0,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageOffset = default,
            imageExtent = new VkExtent3D((uint)Width, (uint)Height, 1),
        };
        d.CmdCopyBufferToImage(commands, buffer.Buffer, image, VkImageLayout.TransferDstOptimal, 1, &region);
        Barrier(commands, image, VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR, VkAccessFlags.TransferWrite, 0, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.BottomOfPipe);
        Vk.Check(d.EndCommandBuffer(commands), "vkEndCommandBuffer");
    }

    private void Barrier(VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to, VkAccessFlags fromAccess, VkAccessFlags toAccess, VkPipelineStageFlags fromStage, VkPipelineStageFlags toStage)
    {
        var barrier = new VkImageMemoryBarrier
        {
            srcAccessMask = fromAccess,
            dstAccessMask = toAccess,
            oldLayout = from,
            newLayout = to,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        _device.Dispatch.CmdPipelineBarrier(commands, fromStage, toStage, 0, 0, null, 0, null, 1, &barrier);
    }

    /// <summary>
    /// Keeps what the real swapchain said, for the game's next call: an error or out-of-date stays; suboptimal is
    /// kept until something worse.
    /// </summary>
    private void NoteResult(VkResult result)
    {
        if (result == VkResult.Success)
        {
            return;
        }

        lock (_gate)
        {
            if (result < 0 && _status >= 0)
            {
                _status = result;
                _settings.Log?.Invoke($"the real swapchain said {result}");
                Monitor.PulseAll(_gate);
            }
            else if (result == VkResult.SuboptimalKHR && _status == VkResult.Success)
            {
                _status = result;
            }
        }
    }

    private void ApplyHdrMetadata()
    {
        VkHdrMetadataEXT metadata;
        lock (_gate)
        {
            if (!_hdrMetadataPending)
            {
                return;
            }

            _hdrMetadataPending = false;
            metadata = _hdrMetadata;
        }

        if (_device.Dispatch.SetHdrMetadataEXT != null)
        {
            var real = _real;
            _device.Dispatch.SetHdrMetadataEXT(_device.Handle, 1, &real, &metadata);
        }
    }
}
