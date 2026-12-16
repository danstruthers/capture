namespace Capture.Video;

/// <summary>
/// Turns a decoded picture's YUV into BGRA to show: I420 (as libvpx decodes VP8 to) and NV12 (as
/// the Microsoft H.264 decoder does), BT.601 in limited range, as browsers and phones send. Each
/// row of the BGRA is the picture's width, top row first, every alpha 255.
/// </summary>
internal static unsafe class YuvToBgra
{
    // BT.601, limited range, in fixed point with 16 bits after the point.
    private const int Scale = 76309;      // 255 / 219
    private const int RedFromV = 104597;  // 1.596
    private const int GreenFromU = 25675; // 0.392
    private const int GreenFromV = 53279; // 0.813
    private const int BlueFromU = 132201; // 2.017
    private const int Half = 1 << 15;

    /// <summary>I420: the full-size Y plane, then U and V each half as wide and half as high.</summary>
    /// <param name="bgra">At least width × height × 4 bytes.</param>
    public static void FromI420(byte* y, int strideY, byte* u, int strideU, byte* v, int strideV, int width, int height, Span<byte> bgra)
    {
        Check(width, height, bgra);
        fixed (byte* output = bgra)
        {
            for (int row = 0; row < height; row++)
            {
                byte* lumaRow = y + (row * strideY);
                byte* uRow = u + (row / 2 * strideU);
                byte* vRow = v + (row / 2 * strideV);
                byte* pixel = output + (row * width * 4);
                for (int column = 0; column < width; column++, pixel += 4)
                {
                    Write(pixel, lumaRow[column], uRow[column / 2], vRow[column / 2]);
                }
            }
        }
    }

    /// <summary>NV12: the full-size Y plane, then U and V interleaved, half as high.</summary>
    /// <param name="bgra">At least width × height × 4 bytes.</param>
    public static void FromNv12(byte* y, int strideY, byte* uv, int strideUv, int width, int height, Span<byte> bgra)
    {
        Check(width, height, bgra);
        fixed (byte* output = bgra)
        {
            for (int row = 0; row < height; row++)
            {
                byte* lumaRow = y + (row * strideY);
                byte* chromaRow = uv + (row / 2 * strideUv);
                byte* pixel = output + (row * width * 4);
                for (int column = 0; column < width; column++, pixel += 4)
                {
                    int pair = column / 2 * 2;
                    Write(pixel, lumaRow[column], chromaRow[pair], chromaRow[pair + 1]);
                }
            }
        }
    }

    private static void Check(int width, int height, Span<byte> bgra)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
        {
            throw new ArgumentException($"A {width}x{height} picture needs {width * height * 4} bytes of BGRA, not {bgra.Length}.", nameof(bgra));
        }
    }

    private static void Write(byte* pixel, int luma, int u, int v)
    {
        int c = (luma - 16) * Scale;
        int d = u - 128;
        int e = v - 128;
        pixel[0] = Clamp(c + (BlueFromU * d) + Half);
        pixel[1] = Clamp(c - (GreenFromU * d) - (GreenFromV * e) + Half);
        pixel[2] = Clamp(c + (RedFromV * e) + Half);
        pixel[3] = 255;
    }

    private static byte Clamp(int value) => (byte)Math.Clamp(value >> 16, 0, 255);
}
