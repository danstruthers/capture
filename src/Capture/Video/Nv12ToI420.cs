using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Capture.Video;

/// <summary>
/// NV12 to I420, for the VP8 encoder: NV12 has the Y plane and then U and V interleaved (U, V, U,
/// V...) in one plane at half the width and height; I420 has the same Y plane, then all of U, then
/// all of V. Both are limited range (Y 16-235).
/// <para>
/// VP8 cannot say which colour matrix its pictures are in, and browsers show it as BT.601. A
/// stream's NV12 is BT.709 from 720 lines up (<see cref="H264EncoderConfig.Bt709"/>, which H.264
/// can say), so such a picture is converted to BT.601 on the way: each pixel's Y takes a share of
/// its colour, and U and V a little of each other, worked out from the two matrices (BT.709 Y'CbCr
/// to R'G'B', and R'G'B' to BT.601 Y'CbCr). Grey (U = V = 128) stays as it is. Eight colour pairs
/// (and their 32 pixels) at a time with SSSE3, in 15-bit fixed point, which every 64-bit PC this
/// runs on has; one at a time otherwise. The two ways agree within one level.
/// </para>
/// </summary>
internal static class Nv12ToI420
{
    // BT.709 to BT.601, both limited range: Y' = Y + 0.09932 (U - 128) + 0.19172 (V - 128);
    // U' - 128 = 0.98985 (U - 128) - 0.11067 (V - 128); V' - 128 = 0.98338 (V - 128) - 0.07246 (U - 128).
    // Times 32768, for SSSE3's multiply-high-round-scale (a * b + 16384) >> 15, and the one-at-a-time way.
    private const short YFromU = 3254;
    private const short YFromV = 6282;
    private const short UFromU = 32435;
    private const short UFromV = -3626;
    private const short VFromV = 32223;
    private const short VFromU = -2374;

    /// <summary>The bytes of an NV12 or I420 picture of this size, laid out without padding.</summary>
    public static int Length(int width, int height) => (width * height) + (width * height / 2);

    /// <summary>
    /// Converts an NV12 picture laid out without padding (<paramref name="nv12"/>: Y, then the
    /// interleaved colour) into I420 planes of rows <paramref name="width"/> and half that wide; from
    /// BT.709 to BT.601 if <paramref name="fromBt709"/>, otherwise as it is. The sides are even.
    /// </summary>
    public static void Convert(ReadOnlySpan<byte> nv12, int width, int height, Span<byte> y, Span<byte> u, Span<byte> v, bool fromBt709)
    {
        int lumaLength = width * height;
        int pairs = width / 2 * (height / 2);
        if (width % 2 != 0 || height % 2 != 0 || nv12.Length < lumaLength + (pairs * 2) || y.Length < lumaLength || u.Length < pairs || v.Length < pairs)
        {
            throw new ArgumentException($"A {width}x{height} picture does not fit the planes given.");
        }

        ReadOnlySpan<byte> sourceY = nv12[..lumaLength];
        ReadOnlySpan<byte> sourceUv = nv12.Slice(lumaLength, pairs * 2);
        if (!fromBt709)
        {
            sourceY.CopyTo(y);
            ReadOnlySpan<ushort> both = MemoryMarshal.Cast<byte, ushort>(sourceUv);
            for (int i = 0; i < both.Length; i++)
            {
                // Each U and V pair read as one 16-bit value: U is its low byte.
                ushort pair = both[i];
                u[i] = (byte)pair;
                v[i] = (byte)(pair >> 8);
            }

            return;
        }

        int chromaWidth = width / 2;
        for (int row = 0; row < height / 2; row++)
        {
            int column = Ssse3.IsSupported ? ConvertEights(sourceY, sourceUv, width, row, y, u, v) : 0;
            for (; column < chromaWidth; column++)
            {
                ConvertPair(sourceY, sourceUv, width, row, column, y, u, v);
            }
        }
    }

    /// <summary>One colour pair and its four pixels, from BT.709 to BT.601.</summary>
    private static void ConvertPair(ReadOnlySpan<byte> sourceY, ReadOnlySpan<byte> sourceUv, int width, int row, int column, Span<byte> y, Span<byte> u, Span<byte> v)
    {
        int chroma = (row * (width / 2)) + column;
        int du = sourceUv[chroma * 2] - 128;
        int dv = sourceUv[(chroma * 2) + 1] - 128;
        int dy = Scale(du, YFromU) + Scale(dv, YFromV);
        u[chroma] = Clamp(128 + Scale(du, UFromU) + Scale(dv, UFromV));
        v[chroma] = Clamp(128 + Scale(dv, VFromV) + Scale(du, VFromU));

        int top = (row * 2 * width) + (column * 2);
        foreach (int at in (ReadOnlySpan<int>)[top, top + 1, top + width, top + width + 1])
        {
            y[at] = Clamp(sourceY[at] + dy);
        }
    }

    /// <summary>
    /// The colour pairs of one row of colour, eight at a time, from BT.709 to BT.601 (with the two
    /// rows of pixels they colour), as far as whole eights go; returns where the rest begins.
    /// </summary>
    private static int ConvertEights(ReadOnlySpan<byte> sourceY, ReadOnlySpan<byte> sourceUv, int width, int row, Span<byte> y, Span<byte> u, Span<byte> v)
    {
        int chromaWidth = width / 2;
        Vector128<short> offset = Vector128.Create((short)128);
        Vector128<short> lowByte = Vector128.Create((short)0xFF);
        int column = 0;
        for (; column + 8 <= chromaWidth; column += 8)
        {
            // Eight U, V pairs as 16-bit values: U is the low byte.
            int chroma = (row * chromaWidth) + column;
            Vector128<short> pairs = Vector128.Create(sourceUv.Slice(chroma * 2, 16)).AsInt16();
            Vector128<short> du = Sse2.Subtract(Sse2.And(pairs, lowByte), offset);
            Vector128<short> dv = Sse2.Subtract(Sse2.ShiftRightLogical(pairs, 8), offset);

            Vector128<short> dy = Sse2.Add(Ssse3.MultiplyHighRoundScale(du, Vector128.Create(YFromU)), Ssse3.MultiplyHighRoundScale(dv, Vector128.Create(YFromV)));
            Vector128<short> newU = Sse2.Add(offset, Sse2.Add(Ssse3.MultiplyHighRoundScale(du, Vector128.Create(UFromU)), Ssse3.MultiplyHighRoundScale(dv, Vector128.Create(UFromV))));
            Vector128<short> newV = Sse2.Add(offset, Sse2.Add(Ssse3.MultiplyHighRoundScale(dv, Vector128.Create(VFromV)), Ssse3.MultiplyHighRoundScale(du, Vector128.Create(VFromU))));
            Vector128<byte> colour = Sse2.PackUnsignedSaturate(newU, newV); // eight U, then eight V
            BinaryPrimitives.WriteUInt64LittleEndian(u.Slice(chroma, 8), colour.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt64LittleEndian(v.Slice(chroma, 8), colour.AsUInt64().GetElement(1));

            // Each pair colours two pixels in each of two rows: its dy, twice over, for sixteen pixels a row.
            Vector128<short> dyLeft = Sse2.UnpackLow(dy, dy);
            Vector128<short> dyRight = Sse2.UnpackHigh(dy, dy);
            for (int line = row * 2; line <= (row * 2) + 1; line++)
            {
                int at = (line * width) + (column * 2);
                Vector128<byte> luma = Vector128.Create(sourceY.Slice(at, 16));
                Vector128<short> left = Sse2.Add(Sse2.UnpackLow(luma, Vector128<byte>.Zero).AsInt16(), dyLeft);
                Vector128<short> right = Sse2.Add(Sse2.UnpackHigh(luma, Vector128<byte>.Zero).AsInt16(), dyRight);
                Sse2.PackUnsignedSaturate(left, right).CopyTo(y.Slice(at, 16));
            }
        }

        return column;
    }

    /// <summary>(value * factor + 16384) >> 15, as SSSE3's multiply-high-round-scale does it.</summary>
    private static int Scale(int value, short factor) => ((value * factor) + (1 << 14)) >> 15;

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);
}

