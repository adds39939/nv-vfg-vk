using System.Diagnostics;
using Vortice.Vulkan;

namespace NvVfgVk.Generation.Tests.Support;

/// <summary>What a run of <see cref="TestGame"/> did.</summary>
/// <param name="Presented">Frames presented.</param>
/// <param name="Seconds">How long it ran.</param>
/// <param name="Stopped">What stopped it early (an acquire or present that failed); success when it ran its time.</param>
internal readonly record struct GameRun(int Presented, double Seconds, VkResult Stopped)
{
    public double Fps => Presented / Seconds;
}

/// <summary>
/// The plainest game: every frame it clears the image it acquired and copies a white bar into it, a little further
/// right each frame (motion for VFG to follow), and presents it, at a rate it sets or as fast as it is let.
/// </summary>
internal sealed unsafe class TestGame : IDisposable
{
    private const int InFlight = 3;
    private const int BarWidth = 64;
    private readonly GameRig _rig;
    private readonly VkCommandPool _pool;
    private readonly VkCommandBuffer[] _commands = new VkCommandBuffer[InFlight];
    private readonly VkFence[] _fences = new VkFence[InFlight];
    private readonly VkSemaphore[] _acquired = new VkSemaphore[InFlight];
    private readonly VkSemaphore[] _drawn = new VkSemaphore[InFlight];
    private readonly VkBuffer _bar;
    private readonly VkDeviceMemory _barMemory;
    private int _frame;

    public TestGame(GameRig rig, int height)
    {
        _rig = rig;
        var d = rig.D;
        var device = rig.Chain.Handle;
        var pool = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = rig.QueueFamily };
        VkCommandPool handle;
        GameRig.VulkanCheck(d.CreateCommandPool(device, &pool, null, &handle), "vkCreateCommandPool");
        _pool = handle;
        var allocate = new VkCommandBufferAllocateInfo { commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = InFlight };
        fixed (VkCommandBuffer* p = _commands)
        {
            GameRig.VulkanCheck(d.AllocateCommandBuffers(device, &allocate, p), "vkAllocateCommandBuffers");
        }

        var fence = new VkFenceCreateInfo { flags = VkFenceCreateFlags.Signaled };
        var semaphore = new VkSemaphoreCreateInfo();
        for (var i = 0; i < InFlight; i++)
        {
            VkFence f;
            GameRig.VulkanCheck(d.CreateFence(device, &fence, null, &f), "vkCreateFence");
            _fences[i] = f;
            VkSemaphore a;
            VkSemaphore b;
            GameRig.VulkanCheck(d.CreateSemaphore(device, &semaphore, null, &a), "vkCreateSemaphore");
            GameRig.VulkanCheck(d.CreateSemaphore(device, &semaphore, null, &b), "vkCreateSemaphore");
            _acquired[i] = a;
            _drawn[i] = b;
        }

        Height = height;
        var size = (ulong)BarWidth * (ulong)height * 4;
        var info = new VkBufferCreateInfo { size = size, usage = VkBufferUsageFlags.TransferSrc, sharingMode = VkSharingMode.Exclusive };
        VkBuffer bar;
        GameRig.VulkanCheck(d.CreateBuffer(device, &info, null, &bar), "vkCreateBuffer");
        _bar = bar;
        VkMemoryRequirements requirements;
        d.GetBufferMemoryRequirements(device, bar, &requirements);
        var memory = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = rig.Chain.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };
        VkDeviceMemory barMemory;
        GameRig.VulkanCheck(d.AllocateMemory(device, &memory, null, &barMemory), "vkAllocateMemory");
        _barMemory = barMemory;
        GameRig.VulkanCheck(d.BindBufferMemory(device, bar, barMemory, 0), "vkBindBufferMemory");
        void* mapped;
        GameRig.VulkanCheck(d.MapMemory(device, barMemory, 0, size, 0, &mapped), "vkMapMemory");
        new Span<uint>(mapped, (int)(size / 4)).Fill(0xFFFFFFFF);
        d.UnmapMemory(device, barMemory);
    }

    public int Height { get; }

    /// <summary>
    /// Draws and presents frames on <paramref name="swapchain"/> for <paramref name="duration"/>, at
    /// <paramref name="fps"/> (0: as fast as acquire lets it), calling <paramref name="each"/> after every present.
    /// </summary>
    public GameRun Run(FrameGenSwapchain swapchain, TimeSpan duration, double fps, Action<int>? each = null)
    {
        var started = Stopwatch.GetTimestamp();
        var period = fps > 0 ? TimeSpan.FromSeconds(1 / fps) : TimeSpan.Zero;
        var presented = 0;
        var stopped = VkResult.Success;
        while (Stopwatch.GetElapsedTime(started) < duration)
        {
            var result = Frame(swapchain);
            if (result < 0)
            {
                stopped = result;
                break;
            }

            presented++;
            each?.Invoke(presented);
            _ = _rig.Window.PumpEvents();
            if (fps > 0)
            {
                var wait = (started + (long)(presented * period.TotalSeconds * Stopwatch.Frequency) - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                if (wait > 0)
                {
                    Thread.Sleep((int)wait);
                }
            }
        }

        return new GameRun(presented, Stopwatch.GetElapsedTime(started).TotalSeconds, stopped);
    }

    public void Dispose()
    {
        var d = _rig.D;
        var device = _rig.Chain.Handle;
        _ = d.QueueWaitIdle(_rig.Queue);
        for (var i = 0; i < InFlight; i++)
        {
            d.DestroyFence(device, _fences[i], null);
            d.DestroySemaphore(device, _acquired[i], null);
            d.DestroySemaphore(device, _drawn[i], null);
        }

        d.DestroyCommandPool(device, _pool, null);
        d.DestroyBuffer(device, _bar, null);
        d.FreeMemory(device, _barMemory, null);
    }

    private VkResult Frame(FrameGenSwapchain swapchain)
    {
        var d = _rig.D;
        var device = _rig.Chain.Handle;
        var k = _frame % InFlight;
        var fence = _fences[k];
        GameRig.VulkanCheck(d.WaitForFences(device, 1, &fence, true, 5_000_000_000), "vkWaitForFences");
        var acquired = swapchain.Acquire(5_000_000_000, _acquired[k], default, out var index);
        if (acquired < 0 || acquired == VkResult.Timeout)
        {
            return acquired == VkResult.Timeout ? VkResult.ErrorDeviceLost : acquired;
        }

        GameRig.VulkanCheck(d.ResetFences(device, 1, &fence), "vkResetFences");
        var commands = _commands[k];
        var image = swapchain.Images[index];
        GameRig.VulkanCheck(d.ResetCommandBuffer(commands, 0), "vkResetCommandBuffer");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        GameRig.VulkanCheck(d.BeginCommandBuffer(commands, &begin), "vkBeginCommandBuffer");
        Barrier(commands, image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal, 0, VkAccessFlags.TransferWrite);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        var background = new VkClearColorValue(0.1f, 0.12f, 0.15f, 1f);
        d.CmdClearColorImage(commands, image, VkImageLayout.TransferDstOptimal, &background, 1, &range);
        Barrier(commands, image, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal, VkAccessFlags.TransferWrite, VkAccessFlags.TransferWrite);
        var width = swapchain.Width;
        var x = (_frame * 8) % Math.Max(1, width - BarWidth);
        var region = new VkBufferImageCopy
        {
            bufferRowLength = BarWidth,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageOffset = new VkOffset3D(x, 0, 0),
            imageExtent = new VkExtent3D(BarWidth, (uint)Math.Min(Height, swapchain.Height), 1),
        };
        d.CmdCopyBufferToImage(commands, _bar, image, VkImageLayout.TransferDstOptimal, 1, &region);
        Barrier(commands, image, VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR, VkAccessFlags.TransferWrite, 0);
        GameRig.VulkanCheck(d.EndCommandBuffer(commands), "vkEndCommandBuffer");

        var wait = _acquired[k];
        var signal = _drawn[k];
        var stage = VkPipelineStageFlags.Transfer;
        var submit = new VkSubmitInfo
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &wait,
            pWaitDstStageMask = &stage,
            commandBufferCount = 1,
            pCommandBuffers = &commands,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &signal,
        };
        GameRig.VulkanCheck(d.QueueSubmit(_rig.Queue, 1, &submit, fence), "vkQueueSubmit");
        _frame++;
        var presented = swapchain.Present(_rig.Queue, _rig.QueueFamily, index, [signal], (ulong)_frame, default);
        return presented;
    }

    private void Barrier(VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to, VkAccessFlags fromAccess, VkAccessFlags toAccess)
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
        _rig.D.CmdPipelineBarrier(commands, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Transfer | VkPipelineStageFlags.BottomOfPipe, 0, 0, null, 0, null, 1, &barrier);
    }
}
