using NvVfgVk.Core.Frames;
using NvVfgVk.Cuda;
using NvVfgVk.Vulkan;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>
/// A buffer the game's GPU work and CUDA both see: a <c>VkBuffer</c> with memory of its own, exported as an opaque file
/// descriptor and imported into CUDA, where it is one device pointer. A frame lies in it pitch-linear, row after row
/// <see cref="PitchBytes"/> apart, as VFG reads and writes frames and as <c>vkCmdCopyImageToBuffer</c> and
/// <c>vkCmdCopyBufferToImage</c> lay them out with a row length of <see cref="RowTexels"/>. A pixel is 4 bytes, or 8
/// for the half floats of a 16-bit floating-point swapchain, which VFG is given only once they are turned into ten bits.
/// </summary>
public sealed unsafe class InteropBuffer : IDisposable
{
    /// <summary>Rows start on this many bytes.</summary>
    public const int PitchAlignment = 256;

    private readonly GenerationDevice _device;
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;
    private CudaExternalMemory? _external;
    private CudaMappedBuffer? _mapped;
    private long _allocationSize;

    private InteropBuffer(GenerationDevice device, int width, int height, PixelFormat format, int bytesPerPixel)
    {
        _device = device;
        Width = width;
        Height = height;
        Format = format;
        BytesPerPixel = bytesPerPixel;
        PitchBytes = PitchOf(width, bytesPerPixel);
        SizeBytes = (long)PitchBytes * height;
    }

    public VkBuffer Buffer => _buffer;

    public int Width { get; }

    public int Height { get; }

    /// <summary>The format of the frame VFG is given; unknown for half floats, which it is not given as they are.</summary>
    public PixelFormat Format { get; }

    /// <summary>4, or 8 for half floats.</summary>
    public int BytesPerPixel { get; }

    public int PitchBytes { get; }

    /// <summary>The row length, in texels, of a copy between the buffer and an image.</summary>
    public uint RowTexels => (uint)(PitchBytes / BytesPerPixel);

    public long SizeBytes { get; }

    /// <summary>The buffer in CUDA.</summary>
    public ulong CudaAddress => _mapped?.Address ?? 0;

    /// <summary>The frame in the buffer, as VFG is given it.</summary>
    public GpuFrame Frame => new()
    {
        Domain = MemoryDomain.CudaDevice,
        Address = CudaAddress,
        SizeBytes = SizeBytes,
        Width = Width,
        Height = Height,
        PitchBytes = PitchBytes,
        Format = Format,
    };

    /// <summary>The pitch of a frame <paramref name="width"/> wide of <paramref name="bytesPerPixel"/>-byte pixels.</summary>
    public static int PitchOf(int width, int bytesPerPixel = 4) => (width * bytesPerPixel + PitchAlignment - 1) / PitchAlignment * PitchAlignment;

    /// <summary>
    /// Creates the buffer, shared by every queue family the device submits on, with memory that can be exported.
    /// CUDA does not see it until <see cref="ImportInto"/>.
    /// </summary>
    /// <exception cref="VulkanException">A Vulkan call failed. Nothing is left behind.</exception>
    public static InteropBuffer Create(GenerationDevice device, int width, int height, PixelFormat format, int bytesPerPixel = 4)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (bytesPerPixel is not (4 or 8))
        {
            throw new ArgumentOutOfRangeException(nameof(bytesPerPixel), bytesPerPixel, "A pixel is 4 or 8 bytes.");
        }

        var created = new InteropBuffer(device, width, height, format, bytesPerPixel);
        try
        {
            created.Allocate();
            return created;
        }
        catch
        {
            created.Dispose();
            throw;
        }
    }

    /// <summary>True once the buffer is in CUDA.</summary>
    public bool IsImported => _mapped is not null;

    /// <summary>Exports the memory and imports it into <paramref name="cuda"/>, once.</summary>
    /// <exception cref="VulkanException">The export failed.</exception>
    /// <exception cref="CudaException">The import failed.</exception>
    public void ImportInto(CudaContext cuda)
    {
        ArgumentNullException.ThrowIfNull(cuda);
        if (_mapped is not null)
        {
            return;
        }

        var d = _device.Dispatch;
        var fdInfo = new VkMemoryGetFdInfoKHR { memory = _memory, handleType = VkExternalMemoryHandleTypeFlags.OpaqueFD };
        var fd = -1;
        Vk.Check(d.GetMemoryFdKHR(_device.Handle, &fdInfo, &fd), "vkGetMemoryFdKHR");
        try
        {
            _external = CudaExternalMemory.ImportOpaqueFd(cuda, fd, _allocationSize, dedicated: true);
        }
        catch
        {
            GenerationDevice.CloseDescriptor(fd);
            throw;
        }

        _mapped = _external.MapBuffer(0, SizeBytes);
    }

    /// <summary>Frees the CUDA import and the buffer. Nothing that uses either may still be running.</summary>
    public void Dispose()
    {
        _mapped?.Dispose();
        _mapped = null;
        _external?.Dispose();
        _external = null;
        var d = _device.Dispatch;
        if (_buffer.IsNotNull)
        {
            d.DestroyBuffer(_device.Handle, _buffer, null);
            _buffer = default;
        }

        if (_memory.IsNotNull)
        {
            d.FreeMemory(_device.Handle, _memory, null);
            _memory = default;
        }
    }

    private void Allocate()
    {
        var d = _device.Dispatch;
        var families = _device.Families;
        var familyIndices = stackalloc uint[families.Count];
        for (var i = 0; i < families.Count; i++)
        {
            familyIndices[i] = families[i];
        }

        var external = new VkExternalMemoryBufferCreateInfo { handleTypes = VkExternalMemoryHandleTypeFlags.OpaqueFD };
        var info = new VkBufferCreateInfo
        {
            pNext = &external,
            size = (ulong)SizeBytes,
            usage = VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst,
            sharingMode = families.Count > 1 ? VkSharingMode.Concurrent : VkSharingMode.Exclusive,
            queueFamilyIndexCount = families.Count > 1 ? (uint)families.Count : 0,
            pQueueFamilyIndices = families.Count > 1 ? familyIndices : null,
        };
        VkBuffer buffer;
        Vk.Check(d.CreateBuffer(_device.Handle, &info, null, &buffer), "vkCreateBuffer");
        _buffer = buffer;

        VkMemoryRequirements requirements;
        d.GetBufferMemoryRequirements(_device.Handle, buffer, &requirements);
        var export = new VkExportMemoryAllocateInfo { handleTypes = VkExternalMemoryHandleTypeFlags.OpaqueFD };
        var dedicated = new VkMemoryDedicatedAllocateInfo { pNext = &export, buffer = buffer };
        var allocation = new VkMemoryAllocateInfo
        {
            pNext = &dedicated,
            allocationSize = requirements.size,
            memoryTypeIndex = _device.Device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
        };
        VkDeviceMemory memory;
        Vk.Check(d.AllocateMemory(_device.Handle, &allocation, null, &memory), "vkAllocateMemory");
        _memory = memory;
        Vk.Check(d.BindBufferMemory(_device.Handle, buffer, memory, 0), "vkBindBufferMemory");
        _allocationSize = (long)requirements.size;
    }
}
