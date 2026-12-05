using System.Numerics;
using NvVfgVk.Core.Frames;

namespace NvVfgVk.Core.Tests.Frames;

/// <summary>
/// The arithmetic that turns half-float frames into the ten-bit frames VFG is given and back (the kernels in
/// native/kernels/hdr.cu do the same, and are tested against it bit for bit).
/// </summary>
public sealed class HalfConversionTests
{
    public static TheoryData<HalfEncoding> Encodings => [HalfEncoding.LinearBt709, HalfEncoding.LinearBt2020, HalfEncoding.Encoded];

    /// <summary>The thresholds rise strictly, and every code's value lies in its own interval: a code VFG makes comes back as itself.</summary>
    [Theory]
    [MemberData(nameof(Encodings))]
    public void Every_code_has_an_interval_of_its_own_that_holds_its_value(HalfEncoding encoding)
    {
        var conversion = HalfConversion.For(encoding);
        Assert.Equal(HalfConversion.Codes, conversion.Thresholds.Length);
        Assert.Equal(HalfConversion.Codes, conversion.Values.Length);
        Assert.Equal(0, conversion.Values[0]);
        Assert.True(conversion.Thresholds[1] > 0);
        for (var code = 2; code < HalfConversion.Codes; code++)
        {
            Assert.True(conversion.Thresholds[code] > conversion.Thresholds[code - 1], $"threshold {code}");
        }

        for (var code = 0u; code < HalfConversion.Codes; code++)
        {
            Assert.Equal(code, conversion.CodeOf(conversion.Values[code]));
        }

        Assert.Equal(0u, conversion.CodeOf(long.MinValue));
        Assert.Equal(1023u, conversion.CodeOf(HalfConversion.Limit));
        Assert.Same(conversion, HalfConversion.For(encoding));
    }

    /// <summary>Each matrix and its inverse make the identity, to the fixed point's last bits.</summary>
    [Theory]
    [MemberData(nameof(Encodings))]
    public void The_matrix_back_undoes_the_matrix_there(HalfEncoding encoding)
    {
        var conversion = HalfConversion.For(encoding);
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                long sum = 0;
                for (var k = 0; k < 3; k++)
                {
                    sum += (long)conversion.FromVfg[(row * 3) + k] * conversion.ToVfg[(k * 3) + column];
                }

                var expected = row == column ? 1L << (2 * HalfConversion.MatrixBits) : 0L;
                Assert.InRange(sum - expected, -(4L << HalfConversion.MatrixBits), 4L << HalfConversion.MatrixBits);
            }
        }

        // Rows of the matrix there add up to one: white stays white, and grey grey.
        for (var row = 0; row < 3; row++)
        {
            var total = conversion.ToVfg[row * 3] + conversion.ToVfg[(row * 3) + 1] + conversion.ToVfg[(row * 3) + 2];
            Assert.InRange(total, (1 << HalfConversion.MatrixBits) - 2, (1 << HalfConversion.MatrixBits) + 2);
        }
    }

    /// <summary>Every finite half float within the limit comes back as itself; negative zero as zero.</summary>
    [Fact]
    public void Every_half_float_within_the_limit_survives_fixed_point()
    {
        for (var bits = 0; bits <= ushort.MaxValue; bits++)
        {
            var half = BitConverter.UInt16BitsToHalf((ushort)bits);
            if (Half.IsNaN(half) || Half.IsInfinity(half) || Math.Abs((double)half) > 125.0)
            {
                continue;
            }

            var expected = bits == 0x8000 ? (ushort)0 : (ushort)bits;
            Assert.Equal(expected, HalfConversion.FixedToHalf(HalfConversion.HalfToFixed((ushort)bits)));
        }
    }

    /// <summary>Fixed point rounds to the nearest half float, ties to even, as .NET's own conversion does.</summary>
    [Fact]
    public void Fixed_point_rounds_to_the_nearest_half_float_as_dotnet_does()
    {
        var random = new Random(2084);
        for (var i = 0; i < 200_000; i++)
        {
            // Magnitudes spread over every power of two a half float has, and the ties between neighbours.
            var power = random.Next(0, 48);
            var value = (long)(random.NextInt64(1L << power, 2L << power) & long.MaxValue);
            if (i % 4 == 0)
            {
                value = (value >> 12) << 12 | (1L << 11);
            }

            if (random.Next(2) == 0)
            {
                value = -value;
            }

            var expected = BitConverter.HalfToUInt16Bits((Half)(value / 4294967296.0));
            if (expected == 0x8000)
            {
                // What rounds to nothing is +0 here, whichever side of it it was.
                expected = 0;
            }

            if (Half.IsInfinity(BitConverter.UInt16BitsToHalf(expected)))
            {
                expected = (ushort)(0x7BFF | (expected & 0x8000));
            }

            Assert.True(expected == HalfConversion.FixedToHalf(value), $"{value}: expected 0x{expected:x4}, got 0x{HalfConversion.FixedToHalf(value):x4}");
        }
    }

    /// <summary>Infinities are the limit, NaN is nothing, and what is past the limit is held to it.</summary>
    [Fact]
    public void Infinities_nans_and_large_values_are_held_to_the_limit()
    {
        Assert.Equal(HalfConversion.Limit, HalfConversion.HalfToFixed(0x7C00));
        Assert.Equal(-HalfConversion.Limit, HalfConversion.HalfToFixed(0xFC00));
        Assert.Equal(0, HalfConversion.HalfToFixed(0x7E00));
        Assert.Equal(HalfConversion.Limit, HalfConversion.HalfToFixed(BitConverter.HalfToUInt16Bits((Half)60000)));
        Assert.Equal((ushort)0x7BFF, HalfConversion.FixedToHalf(long.MaxValue));
        Assert.Equal((ushort)0xFBFF, HalfConversion.FixedToHalf(-long.MaxValue));
    }

    [Fact]
    public void Top_zeros_are_counted_as_the_processor_counts_them()
    {
        var random = new Random(16);
        for (var i = 0; i < 10_000; i++)
        {
            var value = (ulong)random.NextInt64() >> random.Next(0, 63) | 1UL;
            Assert.Equal(BitOperations.LeadingZeroCount(value), HalfConversion.TopZeros(value));
        }
    }

    /// <summary>The two bits of alpha come back as the half floats nearest a third, two thirds and one, and go there again.</summary>
    [Fact]
    public void Alpha_goes_as_thirds_and_comes_back_as_them()
    {
        var conversion = HalfConversion.For(HalfEncoding.LinearBt709);
        for (var a = 0; a < 4; a++)
        {
            Assert.Equal(BitConverter.HalfToUInt16Bits((Half)(a / 3.0)), HalfConversion.Alphas[a]);
            var pixel = conversion.Decode((uint)a << 30);
            Assert.Equal(HalfConversion.Alphas[a], (ushort)(pixel >> 48));
            Assert.Equal((uint)a, conversion.Encode(pixel) >> 30);
        }
    }

    /// <summary>
    /// scRGB goes to VFG as HDR10: white at 80 nits is PQ's code for 80 nits in every channel, and light from black to
    /// 10,000 nits comes back to within the step of ten bits of PQ.
    /// </summary>
    [Fact]
    public void ScRgb_goes_as_hdr10_and_comes_back_within_a_step_of_pq()
    {
        var conversion = HalfConversion.For(HalfEncoding.LinearBt709);
        var white = Pixel(1.0, 1.0, 1.0, 1.0);
        var code = conversion.Encode(white);
        var expected = (uint)Math.Round(PqEncode(80.0) * 1023);
        Assert.Equal(expected, code & 0x3FF);
        Assert.Equal(expected, (code >> 10) & 0x3FF);
        Assert.Equal(expected, (code >> 20) & 0x3FF);
        Assert.Equal(3u, code >> 30);

        // Grey, which the matrices leave grey: each half float becomes PQ's nearest code (either neighbour where it
        // lies within a hundredth of a step of the boundary between them), and comes back as that code's light.
        for (var nits = 0.05; nits <= 10000; nits *= 1.07)
        {
            var value = (double)(Half)(nits / 80.0);
            var encoded = conversion.Encode(Pixel(value, value, value, 1.0));
            var signal = PqEncode(value * 80.0) * 1023;
            var nearest = encoded & 0x3FF;
            if (Math.Abs(signal - Math.Floor(signal) - 0.5) > 0.01)
            {
                Assert.True(Math.Round(signal) == nearest, $"{value * 80.0} nits: PQ's code is {Math.Round(signal)}, not {nearest}");
            }
            else
            {
                Assert.InRange(nearest, Math.Floor(signal), Math.Ceiling(signal));
            }

            var light = PqDecode(nearest / 1023.0) / 80.0;
            var back = (double)BitConverter.UInt16BitsToHalf((ushort)conversion.Decode(encoded));
            Assert.InRange(back, light * (1 - (1 / 1024.0)), light * (1 + (1 / 1024.0)));
        }

        // A colour outside BT.709 (a negative channel) inside BT.2020 is kept.
        var saturated = Pixel(1.2, -0.05, -0.02, 1.0);
        var returned = conversion.Decode(conversion.Encode(saturated));
        Assert.InRange((double)BitConverter.UInt16BitsToHalf((ushort)(returned >> 16)), -0.06, -0.04);
    }

    /// <summary>Encoded values go as round(value × 1023) and come back as the half float nearest code / 1023.</summary>
    [Fact]
    public void Encoded_values_go_as_their_ten_bit_codes()
    {
        var conversion = HalfConversion.For(HalfEncoding.Encoded);
        for (var code = 0; code < 1024; code++)
        {
            var value = code / 1023.0;
            var encoded = conversion.Encode(Pixel(value, value, value, 1.0));
            Assert.Equal((uint)code, encoded & 0x3FF);
            var back = (ushort)conversion.Decode(encoded);
            Assert.Equal(BitConverter.HalfToUInt16Bits((Half)value), back);
        }

        Assert.Equal(1023u, conversion.Encode(Pixel(4.0, 0, 0, 1.0)) & 0x3FF);
        Assert.Equal(0u, conversion.Encode(Pixel(-1.0, 0, 0, 1.0)) & 0x3FF);
    }

    [Fact]
    public void Only_half_float_encodings_have_a_conversion() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => HalfConversion.For(HalfEncoding.None));

    private static ulong Pixel(double r, double g, double b, double a) =>
        Bits(r) | (Bits(g) << 16) | (Bits(b) << 32) | (Bits(a) << 48);

    private static ulong Bits(double value) => BitConverter.HalfToUInt16Bits((Half)value);

    private static double PqDecode(double signal)
    {
        const double M1 = 2610.0 / 16384.0;
        const double M2 = 2523.0 / 4096.0 * 128.0;
        const double C1 = 3424.0 / 4096.0;
        const double C2 = 2413.0 / 4096.0 * 32.0;
        const double C3 = 2392.0 / 4096.0 * 32.0;
        var p = Math.Pow(Math.Clamp(signal, 0, 1), 1 / M2);
        return 10000.0 * Math.Pow(Math.Max(p - C1, 0) / (C2 - (C3 * p)), 1 / M1);
    }

    private static double PqEncode(double nits)
    {
        const double M1 = 2610.0 / 16384.0;
        const double M2 = 2523.0 / 4096.0 * 128.0;
        const double C1 = 3424.0 / 4096.0;
        const double C2 = 2413.0 / 4096.0 * 32.0;
        const double C3 = 2392.0 / 4096.0 * 32.0;
        var y = Math.Pow(nits / 10000.0, M1);
        return Math.Pow((C1 + (C2 * y)) / (1 + (C3 * y)), M2);
    }
}
