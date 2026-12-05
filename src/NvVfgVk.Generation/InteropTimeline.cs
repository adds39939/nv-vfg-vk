using NvVfgVk.Cuda;
using NvVfgVk.Vulkan;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>
/// A timeline semaphore that Vulkan queues and a CUDA stream both wait on and signal: exported as an opaque file
/// descriptor and imported into CUDA. The value only rises; whoever signals it owns the next value.
/// <para>
/// One rule keeps a hung or failed CUDA from hanging the game: no Vulkan queue ever waits on a value CUDA signals. The
/// CPU waits for those (<see cref="Wait"/>, with a time limit) and submits only what is ready. CUDA does wait on values
/// Vulkan signals: if those never come, only frame generation stops.
/// </para>
/// </summary>
public sealed unsafe class InteropTimeline : IDisposable
{
    private readonly GenerationDevice _device;
    private VkSemaphore _semaphore;
    private CudaExternalSemaphore? _cuda;

    private InteropTimeline(GenerationDevice device) => _device = device;

    public VkSemaphore Semaphore => _semaphore;

    /// <summary>The semaphore in CUDA, once imported.</summary>
    public CudaExternalSemaphore Cuda => _cuda ?? throw new InvalidOperationException("The semaphore is not imported into CUDA.");

    /// <summary>Creates the semaphore at 0, exportable. CUDA does not see it until <see cref="ImportInto"/>.</summary>
    public static InteropTimeline Create(GenerationDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var created = new InteropTimeline(device);
        var d = device.Dispatch;
        var export = new VkExportSemaphoreCreateInfo { handleTypes = VkExternalSemaphoreHandleTypeFlags.OpaqueFD };
        var type = new VkSemaphoreTypeCreateInfo { pNext = &export, semaphoreType = VkSemaphoreType.Timeline, initialValue = 0 };
        var info = new VkSemaphoreCreateInfo { pNext = &type };
        VkSemaphore semaphore;
        Vk.Check(d.CreateSemaphore(device.Handle, &info, null, &semaphore), "vkCreateSemaphore");
        created._semaphore = semaphore;
        return created;
    }

    /// <summary>Exports the semaphore and imports it into <paramref name="cuda"/>, once.</summary>
    public void ImportInto(CudaContext cuda)
    {
        ArgumentNullException.ThrowIfNull(cuda);
        if (_cuda is not null)
        {
            return;
        }

        var fdInfo = new VkSemaphoreGetFdInfoKHR { semaphore = _semaphore, handleType = VkExternalSemaphoreHandleTypeFlags.OpaqueFD };
        var fd = -1;
        Vk.Check(_device.Dispatch.GetSemaphoreFdKHR(_device.Handle, &fdInfo, &fd), "vkGetSemaphoreFdKHR");
        try
        {
            _cuda = CudaExternalSemaphore.ImportTimelineFd(cuda, fd);
        }
        catch
        {
            GenerationDevice.CloseDescriptor(fd);
            throw;
        }
    }

    /// <summary>The value the semaphore has reached.</summary>
    public ulong Value
    {
        get
        {
            ulong value;
            Vk.Check(_device.Dispatch.GetSemaphoreCounterValue(_device.Handle, _semaphore, &value), "vkGetSemaphoreCounterValue");
            return value;
        }
    }

    /// <summary>
    /// Waits on the CPU until the semaphore reaches <paramref name="value"/>, for at most <paramref name="timeoutNs"/>.
    /// True when it did; false on the time limit or a lost device.
    /// </summary>
    public bool Wait(ulong value, long timeoutNs)
    {
        var semaphore = _semaphore;
        var info = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
        return _device.Dispatch.WaitSemaphores(_device.Handle, &info, (ulong)Math.Max(0, timeoutNs)) == VkResult.Success;
    }

    /// <summary>Frees the CUDA import and the semaphore. Nothing may still wait on or signal it.</summary>
    public void Dispose()
    {
        _cuda?.Dispose();
        _cuda = null;
        if (_semaphore.IsNotNull)
        {
            _device.Dispatch.DestroySemaphore(_device.Handle, _semaphore, null);
            _semaphore = default;
        }
    }
}
