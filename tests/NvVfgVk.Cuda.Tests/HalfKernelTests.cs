using NvVfgVk.Core.Frames;
using NvVfgVk.Cuda.Kernels;
using NvVfgVk.Cuda.Tests.Support;

namespace NvVfgVk.Cuda.Tests;

/// <summary>
/// native/kernels/hdr.cu against <see cref="HalfConversion"/>, bit for bit: the half floats of a 16-bit floating-point
/// swapchain to the RGB10A2 VFG is given, and VFG's frames back.
/// </summary>
[Trait("Category", "Gpu")]
public sealed unsafe class HalfKernelTests
{
    private const int Width = 256;

    // 257 rows of 256: every one of the 65,536 half floats in each channel, and some over.
    private const int Height = 257;

    public static TheoryData<HalfEncoding> Encodings => [HalfEncoding.LinearBt709, HalfEncoding.LinearBt2020, HalfEncoding.Encoded];

    /// <summary>
    /// Every half float, in each channel, against what the reference makes of it: negatives, subnormals, values past
    /// PQ's peak, infinities and NaNs included, each beside different values in the other channels.
    /// </summary>
    [Theory]
    [MemberData(nameof(Encodings))]
    public void Half_floats_become_the_codes_the_reference_gives_them(HalfEncoding encoding)
    {
        var env = Gpu.Require();
        using var stream = CudaStream.Create(env.Context);
        var conversion = HalfConversion.For(encoding);
        var pixels = new ulong[Width * Height];
        for (var i = 0; i < pixels.Length; i++)
        {
            var n = (uint)i;
            ulong r = (ushort)n;
            ulong g = (ushort)((n * 40503u) + 7u);
            ulong b = (ushort)~n;
            ulong a = (ushort)((n * 2654435761u) >> 16);
            pixels[i] = r | (g << 16) | (b << 32) | (a << 48);
        }

        const int Pitch = (Width * 8) + 64;
        using var half = CudaDeviceBuffer.Allocate(env.Context, (long)Pitch * Height);
        using var table = Upload(env, stream, conversion.Thresholds);
        fixed (ulong* source = pixels)
        {
            stream.Copy2DFromHostAsync(half.Address, Pitch, source, Width * 8, Width * 8, Height);
        }

        using var d = env.PaddedImage(Width, Height, 24, out var destination, PixelFormat.Rgb10A2);
        env.Kernels.EnqueueHalfToRgb10A2(stream, half.Address, Pitch, destination, HalfMatrix.Of(conversion.ToVfg), table.Address);
        var actual = env.Read(stream, destination);
        var expected = pixels.Select(conversion.Encode).ToArray();
        Assert.True(expected.AsSpan().SequenceEqual(actual), Reference.FirstDifference(expected, actual, Width));
        env.AssertGuardsIntact(stream, d, destination);
    }

    /// <summary>Every code in each channel, with every alpha, back to the half floats the reference gives it.</summary>
    [Theory]
    [MemberData(nameof(Encodings))]
    public void Codes_become_the_half_floats_the_reference_gives_them(HalfEncoding encoding)
    {
        var env = Gpu.Require();
        using var stream = CudaStream.Create(env.Context);
        var conversion = HalfConversion.For(encoding);
        var pixels = new uint[Width * Height];
        for (var i = 0; i < pixels.Length; i++)
        {
            var n = (uint)i;
            pixels[i] = Reference.Pack10(n & 1023, ((n * 37u) + 11u) & 1023, (n >> 6) & 1023, (n >> 3) & 3);
        }

        using var s = env.PaddedImage(Width, Height, 8, out var source, PixelFormat.Rgb10A2, GpuEnvironment.InputGuard);
        using var table = Upload(env, stream, conversion.Values);
        stream.CopyFrameFromHost(pixels, source);
        const int Pitch = (Width * 8) + 128;
        using var half = CudaDeviceBuffer.Allocate(env.Context, (long)Pitch * Height);
        env.Kernels.EnqueueRgb10A2ToHalf(stream, source, half.Address, Pitch, HalfMatrix.Of(conversion.FromVfg), table.Address);
        var actual = new ulong[Width * Height];
        fixed (ulong* destination = actual)
        {
            stream.Copy2DToHostAsync(destination, Width * 8, half.Address, Pitch, Width * 8, Height);
        }

        stream.Synchronize();
        var expected = pixels.Select(conversion.Decode).ToArray();
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(expected[i] == actual[i], $"pixel {i} (0x{pixels[i]:x8}): expected 0x{expected[i]:x16}, got 0x{actual[i]:x16}");
        }

        env.AssertGuardsIntact(stream, s, source, GpuEnvironment.InputGuard);
    }

    /// <summary>A half-float frame given as something else, or a table that is not there, is refused before anything is launched.</summary>
    [Fact]
    public void Frames_and_tables_that_cannot_be_right_are_refused()
    {
        var env = Gpu.Require();
        using var stream = CudaStream.Create(env.Context);
        var matrix = HalfMatrix.Of(HalfConversion.For(HalfEncoding.LinearBt709).ToVfg);
        using var rgba = env.Image(16, 4, PixelFormat.Rgba8);
        using var ten = env.Image(16, 4, PixelFormat.Rgb10A2);
        using var half = CudaDeviceBuffer.Allocate(env.Context, 16 * 8 * 4);
        Assert.Throws<ArgumentException>(() => env.Kernels.EnqueueHalfToRgb10A2(stream, half.Address, 16 * 8, rgba.AsFrame(), matrix, half.Address));
        Assert.Throws<ArgumentException>(() => env.Kernels.EnqueueHalfToRgb10A2(stream, half.Address, 16 * 4, ten.AsFrame(), matrix, half.Address));
        Assert.Throws<ArgumentException>(() => env.Kernels.EnqueueHalfToRgb10A2(stream, half.Address, 16 * 8, ten.AsFrame(), matrix, 0));
        Assert.Throws<ArgumentException>(() => env.Kernels.EnqueueRgb10A2ToHalf(stream, ten.AsFrame(), half.Address + 4, 16 * 8, matrix, half.Address));
        Assert.Throws<ArgumentException>(() => HalfMatrix.Of([1, 2, 3]));
    }

    private static CudaDeviceBuffer Upload(GpuEnvironment env, CudaStream stream, long[] table)
    {
        var buffer = CudaDeviceBuffer.Allocate(env.Context, table.Length * sizeof(long));
        fixed (long* values = table)
        {
            stream.CopyFromHostAsync(buffer.Address, values, table.Length * sizeof(long));
            stream.Synchronize();
        }

        return buffer;
    }
}
