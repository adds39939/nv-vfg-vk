namespace NvVfgVk.Core.Frames;

/// <summary>
/// What the half floats of a 16-bit floating-point swapchain (<c>R16G16B16A16_SFLOAT</c>) hold. VFG takes frames of 8
/// and 10 bits a channel only, so such a swapchain's frames are turned into RGB10A2 for it, and the frames it makes
/// back into half floats (<see cref="HalfConversion"/>).
/// </summary>
public enum HalfEncoding
{
    /// <summary>Not a half-float swapchain: its frames go to VFG as they are.</summary>
    None = 0,

    /// <summary>
    /// Linear light with BT.709 primaries, 1.0 at 80 nits: scRGB (<c>EXTENDED_SRGB_LINEAR</c>, <c>BT709_LINEAR</c>),
    /// and what Wine's Wayland driver presents a game's scRGB as (<c>PASS_THROUGH</c>). VFG is given HDR10 codes.
    /// </summary>
    LinearBt709 = 1,

    /// <summary>Linear light with BT.2020 primaries (<c>BT2020_LINEAR</c>), 1.0 at 80 nits. VFG is given HDR10 codes.</summary>
    LinearBt2020 = 2,

    /// <summary>Values already encoded, from 0 to 1 (<c>SRGB_NONLINEAR</c>): VFG is given the same values in ten bits.</summary>
    Encoded = 3,
}

/// <summary>
/// How half-float pixels become the RGB10A2 pixels VFG is given, and back: the tables and matrix the kernels in
/// native/kernels/hdr.cu are handed, and the same arithmetic in C# for the tests, bit for bit.
/// <para>
/// Every step is integer arithmetic, as in every kernel. A half float becomes a fixed-point value of
/// <see cref="FractionBits"/> fractional bits, clamped to ±<see cref="Limit"/>; a 3×3 matrix of
/// <see cref="MatrixBits"/>-bit fixed point takes it to the primaries VFG's frames are in; and the code is the one
/// whose interval of <see cref="Thresholds"/> holds the result, found by binary search. Back, a code stands for its
/// entry in <see cref="Values"/>, the inverse matrix takes it to the swapchain's primaries, and the result is rounded
/// to the nearest half float, ties to even.
/// </para>
/// <para>
/// For linear light the codes are SMPTE ST 2084's (PQ) with BT.2020 primaries: HDR10, the form of the frames VFG is
/// given from capture cards too, and in which ten bits are enough to show no steps. A frame the game made goes to the
/// display untouched; only the frames VFG makes between have been through ten bits.
/// </para>
/// </summary>
public sealed class HalfConversion
{
    /// <summary>The codes of a ten-bit channel.</summary>
    public const int Codes = 1024;

    /// <summary>Fractional bits of the fixed-point values: 1.0 is 2^32.</summary>
    public const int FractionBits = 32;

    /// <summary>Fractional bits of the matrices' coefficients.</summary>
    public const int MatrixBits = 20;

    /// <summary>What 1.0 of linear light is, in nits (scRGB's definition).</summary>
    public const double NitsPerUnit = 80.0;

    /// <summary>PQ's peak, in nits.</summary>
    public const double PqPeakNits = 10000.0;

    /// <summary>The largest magnitude a value is given: 125.0, PQ's peak of 10,000 nits at 80 nits a unit.</summary>
    public const long Limit = 125L << FractionBits;

    /// <summary>The half floats of an alpha of 0, 1/3, 2/3 and 1: what the two bits of RGB10A2's alpha become.</summary>
    public static ReadOnlySpan<ushort> Alphas => [0x0000, 0x3555, 0x3955, 0x3C00];

    // Linear BT.709 to linear BT.2020 (ITU-R BT.2087), rows: the matrix menu.frag has.
    private static readonly double[] _bt709ToBt2020 =
    [
        0.627403896, 0.329283038, 0.043313066,
        0.069097289, 0.919540395, 0.011362316,
        0.016391439, 0.088013308, 0.895595253,
    ];

    private static readonly double[] _identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    private static readonly HalfConversion?[] _cache = new HalfConversion?[4];

    private HalfConversion(HalfEncoding encoding, double[] toVfg, long[] thresholds, long[] values)
    {
        Encoding = encoding;
        ToVfg = Fixed(toVfg);
        FromVfg = Fixed(Invert(toVfg));
        Thresholds = thresholds;
        Values = values;
    }

    public HalfEncoding Encoding { get; }

    /// <summary>Rows of the matrix from the swapchain's primaries to VFG's frames', in <see cref="MatrixBits"/>-bit fixed point.</summary>
    public int[] ToVfg { get; }

    /// <summary>Its inverse: rows from VFG's frames' primaries back to the swapchain's.</summary>
    public int[] FromVfg { get; }

    /// <summary>
    /// For each code from 1, the least value that becomes it: strictly rising. Entry 0 is never read (every value
    /// below entry 1 becomes code 0).
    /// </summary>
    public long[] Thresholds { get; }

    /// <summary>For each code, the value it stands for.</summary>
    public long[] Values { get; }

    /// <summary>The conversion for <paramref name="encoding"/>, made once.</summary>
    public static HalfConversion For(HalfEncoding encoding)
    {
        if (encoding is not (HalfEncoding.LinearBt709 or HalfEncoding.LinearBt2020 or HalfEncoding.Encoded))
        {
            throw new ArgumentOutOfRangeException(nameof(encoding), encoding, "Not a half-float encoding.");
        }

        var cached = Volatile.Read(ref _cache[(int)encoding]);
        if (cached is not null)
        {
            return cached;
        }

        var made = encoding == HalfEncoding.Encoded ? MakeEncoded() : MakeLinear(encoding, encoding == HalfEncoding.LinearBt709 ? _bt709ToBt2020 : _identity);
        Volatile.Write(ref _cache[(int)encoding], made);
        return made;
    }

    /// <summary>
    /// One pixel to VFG: <paramref name="pixel"/> holds R, G, B and A as half floats from the low bits up (the
    /// little-endian layout of <c>R16G16B16A16_SFLOAT</c>); the result is RGB10A2 (R in bits 0-9).
    /// </summary>
    public uint Encode(ulong pixel)
    {
        var r = HalfToFixed((ushort)pixel);
        var g = HalfToFixed((ushort)(pixel >> 16));
        var b = HalfToFixed((ushort)(pixel >> 32));
        var a = Math.Clamp(HalfToFixed((ushort)(pixel >> 48)), 0L, 1L << FractionBits);
        var m = ToVfg;
        var cr = CodeOf(Apply(m, 0, r, g, b));
        var cg = CodeOf(Apply(m, 3, r, g, b));
        var cb = CodeOf(Apply(m, 6, r, g, b));
        var ca = (uint)((a * 3 + (1L << (FractionBits - 1))) >> FractionBits);
        return cr | (cg << 10) | (cb << 20) | (ca << 30);
    }

    /// <summary>One of VFG's RGB10A2 pixels back to half floats, laid out as <see cref="Encode"/> takes them.</summary>
    public ulong Decode(uint pixel)
    {
        var r = Values[pixel & 0x3FF];
        var g = Values[(pixel >> 10) & 0x3FF];
        var b = Values[(pixel >> 20) & 0x3FF];
        var m = FromVfg;
        ulong hr = FixedToHalf(Apply(m, 0, r, g, b));
        ulong hg = FixedToHalf(Apply(m, 3, r, g, b));
        ulong hb = FixedToHalf(Apply(m, 6, r, g, b));
        ulong ha = Alphas[(int)(pixel >> 30)];
        return hr | (hg << 16) | (hb << 32) | (ha << 48);
    }

    /// <summary>The code whose interval holds <paramref name="value"/>: ten halvings of the codes.</summary>
    public uint CodeOf(long value)
    {
        var code = 0u;
        for (var step = Codes / 2u; step != 0; step >>= 1)
        {
            if (Thresholds[code + step] <= value)
            {
                code += step;
            }
        }

        return code;
    }

    /// <summary>
    /// A half float as a fixed-point value of <see cref="FractionBits"/> fractional bits, clamped to ±<see cref="Limit"/>.
    /// Infinities are the limit; a NaN is 0.
    /// </summary>
    public static long HalfToFixed(ushort half)
    {
        var exponent = (half >> 10) & 31;
        var mantissa = half & 1023;
        long magnitude = exponent switch
        {
            31 => mantissa != 0 ? 0 : Limit,
            0 => (long)mantissa << 8,
            _ => (long)(1024 + mantissa) << (exponent + 7),
        };

        magnitude = Math.Min(magnitude, Limit);
        return (half & 0x8000) != 0 ? -magnitude : magnitude;
    }

    /// <summary>
    /// A fixed-point value as the nearest half float, ties to even. Beyond the largest finite half float it is that
    /// (0x7BFF), never infinity; zero is +0.
    /// </summary>
    public static ushort FixedToHalf(long value)
    {
        var magnitude = value < 0 ? (ulong)-value : (ulong)value;
        if (magnitude == 0)
        {
            return 0;
        }

        var top = 63 - TopZeros(magnitude);
        uint bits;
        if (top >= 18)
        {
            // Normal: 2^(top - 32) is at least 2^-14. The eleven bits from the top are the mantissa with its leading one.
            var shift = top - 10;
            var mantissa = magnitude >> shift;
            var rest = magnitude & ((1UL << shift) - 1);
            var half = 1UL << (shift - 1);
            if (rest > half || (rest == half && (mantissa & 1) != 0))
            {
                mantissa++;
            }

            var exponent = top - 17;
            if (mantissa == 2048)
            {
                mantissa = 1024;
                exponent++;
            }

            bits = exponent >= 31 ? 0x7BFFu : ((uint)exponent << 10) | (uint)(mantissa - 1024);
        }
        else
        {
            // Subnormal: steps of 2^-24, which is 2^8 here. 1024 of them is the least normal number, 0x0400.
            var steps = magnitude >> 8;
            var rest = magnitude & 255;
            if (rest > 128 || (rest == 128 && (steps & 1) != 0))
            {
                steps++;
            }

            bits = (uint)steps;
        }

        return bits == 0 ? (ushort)0 : (ushort)(bits | (value < 0 ? 0x8000u : 0u));
    }

    /// <summary>Leading zero bits of a 64-bit value that is not 0, by halving: as the kernel finds them.</summary>
    internal static int TopZeros(ulong value)
    {
        var top = 0;
        if ((value >> 32) != 0)
        {
            value >>= 32;
            top += 32;
        }

        if ((value >> 16) != 0)
        {
            value >>= 16;
            top += 16;
        }

        if ((value >> 8) != 0)
        {
            value >>= 8;
            top += 8;
        }

        if ((value >> 4) != 0)
        {
            value >>= 4;
            top += 4;
        }

        if ((value >> 2) != 0)
        {
            value >>= 2;
            top += 2;
        }

        if ((value >> 1) != 0)
        {
            top += 1;
        }

        return 63 - top;
    }

    /// <summary>Row <paramref name="row"/> (0, 3 or 6) of a fixed-point matrix applied to a value, rounded half up.</summary>
    private static long Apply(int[] m, int row, long r, long g, long b) =>
        ((m[row] * r) + (m[row + 1] * g) + (m[row + 2] * b) + (1L << (MatrixBits - 1))) >> MatrixBits;

    /// <summary>SMPTE ST 2084's EOTF: a signal from 0 to 1 to linear light from 0 to 1 of its peak.</summary>
    private static double PqEotf(double signal)
    {
        const double M1 = 2610.0 / 16384.0;
        const double M2 = 2523.0 / 4096.0 * 128.0;
        const double C1 = 3424.0 / 4096.0;
        const double C2 = 2413.0 / 4096.0 * 32.0;
        const double C3 = 2392.0 / 4096.0 * 32.0;
        var p = Math.Pow(Math.Clamp(signal, 0.0, 1.0), 1.0 / M2);
        return Math.Pow(Math.Max(p - C1, 0.0) / (C2 - (C3 * p)), 1.0 / M1);
    }

    private static HalfConversion MakeLinear(HalfEncoding encoding, double[] toVfg)
    {
        // A code stands for PQ's light at it, and takes every value nearer it than its neighbours, as PQ signals go.
        var scale = PqPeakNits / NitsPerUnit * (1L << FractionBits);
        var thresholds = new long[Codes];
        var values = new long[Codes];
        for (var code = 1; code < Codes; code++)
        {
            thresholds[code] = (long)Math.Ceiling(PqEotf((code - 0.5) / (Codes - 1)) * scale);
            values[code] = (long)Math.Round(PqEotf(code / (double)(Codes - 1)) * scale, MidpointRounding.ToEven);
        }

        return new HalfConversion(encoding, toVfg, thresholds, values);
    }

    private static HalfConversion MakeEncoded()
    {
        // code = round(value × 1023): the least value of code c is (c − ½) / 1023, rounded up.
        var thresholds = new long[Codes];
        var values = new long[Codes];
        for (var code = 1L; code < Codes; code++)
        {
            thresholds[code] = (((2 * code) - 1 << FractionBits) + 2045) / 2046;
            values[code] = ((code << FractionBits) + 511) / 1023;
        }

        return new HalfConversion(HalfEncoding.Encoded, _identity, thresholds, values);
    }

    private static int[] Fixed(double[] matrix)
    {
        var result = new int[9];
        for (var i = 0; i < 9; i++)
        {
            result[i] = (int)Math.Round(matrix[i] * (1 << MatrixBits), MidpointRounding.ToEven);
        }

        return result;
    }

    private static double[] Invert(double[] m)
    {
        // The adjugate over the determinant.
        var a = m[4] * m[8] - m[5] * m[7];
        var b = m[5] * m[6] - m[3] * m[8];
        var c = m[3] * m[7] - m[4] * m[6];
        var determinant = m[0] * a + m[1] * b + m[2] * c;
        return
        [
            a / determinant, (m[2] * m[7] - m[1] * m[8]) / determinant, (m[1] * m[5] - m[2] * m[4]) / determinant,
            b / determinant, (m[0] * m[8] - m[2] * m[6]) / determinant, (m[2] * m[3] - m[0] * m[5]) / determinant,
            c / determinant, (m[1] * m[6] - m[0] * m[7]) / determinant, (m[0] * m[4] - m[1] * m[3]) / determinant,
        ];
    }
}
