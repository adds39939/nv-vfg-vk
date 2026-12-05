using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NvVfgVk.Cuda.Kernels;

/// <summary>
/// The matrix of <c>nvvfg_half_to_rgb10a2</c> and <c>nvvfg_rgb10a2_to_half</c> (native/kernels/hdr.cu,
/// <c>nvvfg_half_matrix</c>), passed by value: nine 32-bit coefficients, rows first, in the fixed point of
/// <see cref="Core.Frames.HalfConversion.MatrixBits"/> fractional bits.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct HalfMatrix
{
    private Coefficients _m;

    /// <summary>The matrix of <paramref name="rows"/>, nine coefficients (<see cref="Core.Frames.HalfConversion.ToVfg"/> or <see cref="Core.Frames.HalfConversion.FromVfg"/>).</summary>
    public static HalfMatrix Of(ReadOnlySpan<int> rows)
    {
        if (rows.Length != 9)
        {
            throw new ArgumentException($"A matrix has nine coefficients, not {rows.Length}.", nameof(rows));
        }

        var matrix = default(HalfMatrix);
        rows.CopyTo(matrix._m);
        return matrix;
    }

    [InlineArray(9)]
    private struct Coefficients
    {
        private int _element;
    }
}
