using NvVfgVk.Platform.Time;
using NvVfgVk.Vulkan;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>What the game calls: its images are the layer's, and acquiring and presenting them is the layer's business.</summary>
public sealed unsafe partial class FrameGenSwapchain
{
    /// <summary>
    /// <c>vkAcquireNextImageKHR</c> for the game: a free image of the layer's, once the frame the game presented last
    /// has been taken by the pacing thread (which is what holds a game back to the rate frames are shown at). The
    /// game's semaphore and fence are signalled from the layer's queue once the image's last copy is done.
    /// </summary>
    public VkResult Acquire(ulong timeoutNs, VkSemaphore semaphore, VkFence fence, out uint index)
    {
        index = 0;
        int proxy;
        ulong copied;
        VkResult status;
        var askedNs = Monotonic.NowNs;
        var held = false;
        lock (_gate)
        {
            var deadline = timeoutNs >= long.MaxValue / 2 ? long.MaxValue : Monotonic.NowNs + (long)timeoutNs;
            while (true)
            {
                if (_retired || _stopping)
                {
                    return VkResult.ErrorOutOfDateKHR;
                }

                if (_status < 0)
                {
                    return _status;
                }

                if (_freeProxies.Count > 0 && _pending.Count == 0)
                {
                    break;
                }

                if (timeoutNs == 0)
                {
                    return VkResult.NotReady;
                }

                var remaining = deadline == long.MaxValue ? 100_000_000 : deadline - Monotonic.NowNs;
                if (remaining <= 0)
                {
                    return VkResult.Timeout;
                }

                Monitor.Wait(_gate, TimeSpan.FromTicks(Math.Max(1, Math.Min(remaining, 100_000_000) / 100)));
                held = true;
            }

            // Time the game was held here is not its own: its frame time is what it takes without.
            if (held)
            {
                _heldNs += Monotonic.NowNs - askedNs;
            }

            proxy = _freeProxies.Dequeue();
            _proxyState[proxy] = ProxyState.Acquired;
            copied = _proxyInputValue[proxy];
            status = _status;
        }

        var result = SignalAcquired(semaphore, fence, copied);
        if (result != VkResult.Success)
        {
            lock (_gate)
            {
                _proxyState[proxy] = ProxyState.Free;
                _freeProxies.Enqueue(proxy);
                Monitor.PulseAll(_gate);
            }

            return result;
        }

        index = (uint)proxy;
        return status == VkResult.SuboptimalKHR ? VkResult.SuboptimalKHR : VkResult.Success;
    }

    /// <summary>
    /// <c>vkQueuePresentKHR</c> for one of this swapchain's images, on <paramref name="queue"/> (of
    /// <paramref name="queueFamily"/>): the menu is drawn over the frame, which is copied, once the game's
    /// <paramref name="waits"/> are signalled, into memory CUDA shares; the pacing thread takes it from there. The
    /// game's <paramref name="presentFence"/> (<c>VK_EXT_swapchain_maintenance1</c>) is signalled with the copy.
    /// </summary>
    public VkResult Present(VkQueue queue, uint queueFamily, uint index, ReadOnlySpan<VkSemaphore> waits, ulong presentId, VkFence presentFence)
    {
        if (index >= _proxies.Length)
        {
            return VkResult.ErrorUnknown;
        }

        // Presents of one swapchain never overlap (Vulkan has the game synchronise them), so the next input value is
        // this present's alone until it is taken. It is taken only once the copy that signals it is submitted: a value
        // never signalled would hold every later copy, which waits for the one before.
        var nowNs = Monotonic.NowNs;
        int slot;
        ulong value;
        ulong generatedRead;
        ulong consumedRead;
        VkResult status;
        lock (_gate)
        {
            status = _retired || _stopping ? VkResult.ErrorOutOfDateKHR : _status;
            slot = PickInput();
            _inputHolds[slot]++;
            value = _inputValue + 1;
            generatedRead = _inputGeneratedRead[slot];
            consumedRead = _inputConsumedRead[slot];
        }

        var submitted = SubmitCopy(queue, queueFamily, index, slot, waits, value, generatedRead, consumedRead, presentFence);
        lock (_gate)
        {
            if (submitted < 0)
            {
                // Nothing was submitted: the image is the game's as it was, free again, and so is the buffer.
                _inputHolds[slot]--;
                _proxyState[index] = ProxyState.Free;
                _freeProxies.Enqueue((int)index);
                Monitor.PulseAll(_gate);
                return submitted;
            }

            _inputValue = value;
            _proxyInputValue[index] = value;
            if (status < 0)
            {
                // Copied (the game's semaphores are waited for, as a present would) but not shown.
                _inputHolds[slot]--;
                _proxyState[index] = ProxyState.Free;
                _freeProxies.Enqueue((int)index);
                Monitor.PulseAll(_gate);
                return status;
            }

            _proxyState[index] = ProxyState.Presented;
            _pending.Enqueue(new PendingFrame((int)index, slot, value, nowNs, presentId, _heldNs));
            Monitor.PulseAll(_gate);
        }

        return status == VkResult.SuboptimalKHR ? VkResult.SuboptimalKHR : VkResult.Success;
    }

    /// <summary><c>vkReleaseSwapchainImagesKHR</c>: images the game acquired and will not present are free again.</summary>
    public VkResult Release(ReadOnlySpan<uint> indices)
    {
        lock (_gate)
        {
            foreach (var index in indices)
            {
                if (index < _proxies.Length && _proxyState[index] == ProxyState.Acquired)
                {
                    _proxyState[index] = ProxyState.Free;
                    _freeProxies.Enqueue((int)index);
                }
            }

            Monitor.PulseAll(_gate);
        }

        return VkResult.Success;
    }

    /// <summary>
    /// <c>vkWaitForPresentKHR</c>: until the game's frame with <paramref name="presentId"/> (or a later one) has been
    /// presented on the real swapchain, after the frames made before it.
    /// </summary>
    public VkResult WaitForPresent(ulong presentId, ulong timeoutNs)
    {
        lock (_gate)
        {
            var deadline = timeoutNs >= long.MaxValue / 2 ? long.MaxValue : Monotonic.NowNs + (long)timeoutNs;
            while (_presentedId < presentId)
            {
                if (_retired || _stopping)
                {
                    return VkResult.ErrorOutOfDateKHR;
                }

                if (_status < 0)
                {
                    return _status;
                }

                var remaining = deadline == long.MaxValue ? 100_000_000 : deadline - Monotonic.NowNs;
                if (remaining <= 0)
                {
                    return VkResult.Timeout;
                }

                Monitor.Wait(_gate, TimeSpan.FromTicks(Math.Max(1, Math.Min(remaining, 100_000_000) / 100)));
            }

            return VkResult.Success;
        }
    }

    /// <summary><c>vkGetSwapchainStatusKHR</c>: what the real swapchain last said.</summary>
    public VkResult Status
    {
        get
        {
            lock (_gate)
            {
                return _retired ? VkResult.ErrorOutOfDateKHR : _status;
            }
        }
    }

    /// <summary><c>vkSetHdrMetadataEXT</c>: given to the real swapchain by the pacing thread before its next present.</summary>
    public void SetHdrMetadata(in VkHdrMetadataEXT metadata)
    {
        lock (_gate)
        {
            _hdrMetadata = metadata;
            _hdrMetadata.pNext = null;
            _hdrMetadataPending = true;
        }
    }

    /// <summary>
    /// A buffer for the next copy, under the gate: the next one that no frame holds and whose last generation the CPU
    /// has seen finish. Should CUDA have stopped with a generation unfinished, a buffer only that holds is taken anyway:
    /// nothing will read it any more.
    /// </summary>
    private int PickInput()
    {
        var generated = _generated?.Value ?? 0;
        var count = _inputs.Length;
        for (var k = 0; k < count; k++)
        {
            var i = (_nextInput + k) % count;
            if (_inputHolds[i] == 0 && _inputGeneratedRead[i] <= generated)
            {
                _nextInput = (i + 1) % count;
                return i;
            }
        }

        for (var k = 0; k < count; k++)
        {
            var i = (_nextInput + k) % count;
            if (_inputHolds[i] == 0)
            {
                _inputGeneratedRead[i] = 0;
                _nextInput = (i + 1) % count;
                return i;
            }
        }

        // Every buffer is held: more frames are presented than the pacing thread lets through, which acquire prevents.
        var fallback = _nextInput;
        _nextInput = (fallback + 1) % count;
        return fallback;
    }

    /// <summary>An empty submit on the layer's queue that signals what the game's acquire asked, after the image's last copy.</summary>
    private VkResult SignalAcquired(VkSemaphore semaphore, VkFence fence, ulong copied)
    {
        if (semaphore.IsNull && fence.IsNull)
        {
            return VkResult.Success;
        }

        var input = _input!.Semaphore;
        var stage = VkPipelineStageFlags.AllCommands;
        var waitValue = copied;
        ulong signalValue = 0;
        var timeline = new VkTimelineSemaphoreSubmitInfo
        {
            waitSemaphoreValueCount = copied > 0 ? 1u : 0u,
            pWaitSemaphoreValues = &waitValue,
            signalSemaphoreValueCount = semaphore.IsNotNull ? 1u : 0u,
            pSignalSemaphoreValues = &signalValue,
        };
        var submit = new VkSubmitInfo
        {
            pNext = &timeline,
            waitSemaphoreCount = copied > 0 ? 1u : 0u,
            pWaitSemaphores = &input,
            pWaitDstStageMask = &stage,
            signalSemaphoreCount = semaphore.IsNotNull ? 1u : 0u,
            pSignalSemaphores = &semaphore,
        };
        return _device.Submit(&submit, fence);
    }

    /// <summary>
    /// The copy of a presented frame into input buffer <paramref name="slot"/>, submitted on the game's presenting queue
    /// (which the game holds for the present, as Vulkan requires): the menu, then the image into the buffer. It waits
    /// on the game's semaphores, on the copy of the frame before (so the timeline rises in order whatever queue
    /// presents), and on the last show and generation that read the buffer (values the CPU has seen reached, or
    /// signalled by Vulkan); it signals the input timeline with <paramref name="value"/>.
    /// </summary>
    private VkResult SubmitCopy(VkQueue queue, uint queueFamily, uint index, int slot, ReadOnlySpan<VkSemaphore> waits, ulong value, ulong generatedRead, ulong consumedRead, VkFence presentFence)
    {
        var d = _device.Dispatch;
        GameCommands game;
        try
        {
            game = GameCommandsFor(queueFamily);
        }
        catch (VulkanException e)
        {
            return e.Result < 0 ? e.Result : VkResult.ErrorOutOfHostMemory;
        }

        // The image's command buffer was last submitted with the image's last copy: done before it could be acquired.
        var commands = game.Buffers[index];
        if (game.Submitted[index] > 0 && !_input!.Wait(game.Submitted[index], CopyTimeoutNs))
        {
            return VkResult.ErrorDeviceLost;
        }

        var recorded = RecordCopy(commands, queueFamily, index, _inputs[slot]);
        if (recorded != VkResult.Success)
        {
            return recorded;
        }

        var count = waits.Length + 3;
        var semaphores = stackalloc VkSemaphore[count];
        var values = stackalloc ulong[count];
        var stages = stackalloc VkPipelineStageFlags[count];
        var n = 0;
        foreach (var wait in waits)
        {
            semaphores[n] = wait;
            values[n] = 0;
            stages[n] = VkPipelineStageFlags.AllCommands;
            n++;
        }

        if (value > 1)
        {
            semaphores[n] = _input!.Semaphore;
            values[n] = value - 1;
            stages[n] = VkPipelineStageFlags.Transfer;
            n++;
        }

        if (consumedRead > 0)
        {
            semaphores[n] = _consumed!.Semaphore;
            values[n] = consumedRead;
            stages[n] = VkPipelineStageFlags.Transfer;
            n++;
        }

        if (generatedRead > 0 && generatedRead <= _generated!.Value)
        {
            semaphores[n] = _generated.Semaphore;
            values[n] = generatedRead;
            stages[n] = VkPipelineStageFlags.Transfer;
            n++;
        }

        var signal = _input!.Semaphore;
        var signalValue = value;
        var timeline = new VkTimelineSemaphoreSubmitInfo
        {
            waitSemaphoreValueCount = (uint)n,
            pWaitSemaphoreValues = values,
            signalSemaphoreValueCount = 1,
            pSignalSemaphoreValues = &signalValue,
        };
        var submit = new VkSubmitInfo
        {
            pNext = &timeline,
            waitSemaphoreCount = (uint)n,
            pWaitSemaphores = semaphores,
            pWaitDstStageMask = stages,
            commandBufferCount = 1,
            pCommandBuffers = &commands,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &signal,
        };
        var result = d.QueueSubmit(queue, 1, &submit, presentFence);
        if (result == VkResult.Success)
        {
            game.Submitted[index] = value;
        }

        return result;
    }

    private VkResult RecordCopy(VkCommandBuffer commands, uint queueFamily, uint index, InteropBuffer buffer)
    {
        var d = _device.Dispatch;
        var image = _proxies[index].Image;
        var result = d.ResetCommandBuffer(commands, 0);
        if (result != VkResult.Success)
        {
            return result;
        }

        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        result = d.BeginCommandBuffer(commands, &begin);
        if (result != VkResult.Success)
        {
            return result;
        }

        _ = Overlay?.Invoke(commands, index, queueFamily);

        // The game's semaphores are waited at every stage, so its drawing is done and visible to the copy.
        Barrier(commands, image, VkImageLayout.PresentSrcKHR, VkImageLayout.TransferSrcOptimal, 0, VkAccessFlags.TransferRead, VkPipelineStageFlags.AllCommands, VkPipelineStageFlags.Transfer);
        var region = new VkBufferImageCopy
        {
            bufferOffset = 0,
            bufferRowLength = buffer.RowTexels,
            bufferImageHeight = 0,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageOffset = default,
            imageExtent = new VkExtent3D((uint)Width, (uint)Height, 1),
        };
        d.CmdCopyImageToBuffer(commands, image, VkImageLayout.TransferSrcOptimal, buffer.Buffer, 1, &region);
        Barrier(commands, image, VkImageLayout.TransferSrcOptimal, VkImageLayout.PresentSrcKHR, 0, 0, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.BottomOfPipe);
        return d.EndCommandBuffer(commands);
    }

    /// <summary>
    /// The command pool and per-image command buffers for copies on queues of <paramref name="queueFamily"/>, made the
    /// first time the game presents from one. Only called from a present, which the game does not make concurrently
    /// on one swapchain.
    /// </summary>
    private GameCommands GameCommandsFor(uint queueFamily)
    {
        lock (_gameCommands)
        {
            if (_gameCommands.TryGetValue(queueFamily, out var existing))
            {
                return existing;
            }

            var d = _device.Dispatch;
            var device = _device.Handle;
            var info = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = queueFamily };
            VkCommandPool pool;
            Vk.Check(d.CreateCommandPool(device, &info, null, &pool), "vkCreateCommandPool");
            var buffers = new VkCommandBuffer[_proxies.Length];
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = (uint)buffers.Length };
            fixed (VkCommandBuffer* p = buffers)
            {
                var result = d.AllocateCommandBuffers(device, &allocate, p);
                if (result != VkResult.Success)
                {
                    d.DestroyCommandPool(device, pool, null);
                    throw new VulkanException(result, "vkAllocateCommandBuffers");
                }
            }

            foreach (var buffer in buffers)
            {
                SetLoaderData(buffer.Handle);
            }

            var created = new GameCommands(pool, buffers, new ulong[buffers.Length]);
            _gameCommands[queueFamily] = created;
            return created;
        }
    }

    /// <summary>A frame the game presented, waiting for the pacing thread.</summary>
    /// <param name="HeldNs">How long the game had been held at acquire in all, when it presented the frame.</param>
    private readonly record struct PendingFrame(int Proxy, int Input, ulong InputValue, long PresentNs, ulong PresentId, long HeldNs);

    /// <summary>Copies on one queue family: a pool, a command buffer per image, and the input value each was last submitted with.</summary>
    private sealed record GameCommands(VkCommandPool Pool, VkCommandBuffer[] Buffers, ulong[] Submitted);
}
