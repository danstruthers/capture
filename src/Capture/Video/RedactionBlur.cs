namespace Capture.Video;

/// <summary>
/// Blurs an area of a picture beyond reading, and so that nothing can be got back from it.
/// <para>
/// A Gaussian blur can be undone well enough to read text again (most of all text in a known font,
/// such as a card number: draw each guess, blur it the same way, compare). This keeps nothing that
/// could be undone: the area is cut into blocks larger than a word's letters, each block becomes
/// its average colour, rounded to steps of <see cref="Step"/> so that the small change one letter
/// makes is lost, and only then is it smoothed, by blending between the averages of neighbouring
/// blocks. One rounded value per block is all that is left of the picture.
/// </para>
/// <para>
/// The blocks are fixed to the picture, not to the area, so that moving the area does not show the
/// same picture through a shifted grid. Blocks at the edge of the area average only what is inside
/// it, so moving the area a pixel at a time changes them a little, by about one column's share,
/// which the rounding mostly hides; a letter typed into an area changes its block's average
/// likewise. A blank redaction keeps nothing at all, and is the one for card details.
/// </para>
/// </summary>
internal static unsafe class RedactionBlur
{
    /// <summary>The colour steps averages are rounded to.</summary>
    public const int Step = 16;

    /// <summary>The smallest block, in pixels.</summary>
    public const int MinBlock = 32;

    /// <summary>
    /// The block size for screens this tall (the smallest one's height, for a stream of several):
    /// larger than a word's letters at any usual scaling.
    /// </summary>
    public static int BlockFor(int screenHeight) => Math.Max(MinBlock, screenHeight / 24);

    /// <summary>Blurs <paramref name="area"/> of a top-down BGRX picture whose rows are <paramref name="stride"/> bytes apart.</summary>
    public static void Apply(byte* pixels, int stride, DesktopRect area, int block)
    {
        if (area.IsEmpty)
        {
            return;
        }

        // The blocks the area touches, and each one's average over its part of the area.
        int firstColumn = area.Left / block;
        int firstRow = area.Top / block;
        int columns = ((area.Right - 1) / block) - firstColumn + 1;
        int rows = ((area.Bottom - 1) / block) - firstRow + 1;
        int[] averages = new int[columns * rows * 3];
        for (int by = 0; by < rows; by++)
        {
            int top = Math.Max(area.Top, (firstRow + by) * block);
            int bottom = Math.Min(area.Bottom, (firstRow + by + 1) * block);
            for (int bx = 0; bx < columns; bx++)
            {
                int left = Math.Max(area.Left, (firstColumn + bx) * block);
                int right = Math.Min(area.Right, (firstColumn + bx + 1) * block);
                long b = 0, g = 0, r = 0;
                for (int y = top; y < bottom; y++)
                {
                    byte* p = pixels + y * stride + left * 4;
                    for (int x = left; x < right; x++, p += 4)
                    {
                        b += p[0];
                        g += p[1];
                        r += p[2];
                    }
                }

                long count = (long)(bottom - top) * (right - left);
                int at = (by * columns + bx) * 3;
                averages[at] = Round(b, count);
                averages[at + 1] = Round(g, count);
                averages[at + 2] = Round(r, count);
            }
        }

        // Each pixel blends the four nearest block centres (clamped to the blocks of the area).
        (int[] x0, int[] x1, int[] wx) = Weights(area.Left, area.Width, block, firstColumn, columns);
        (int[] y0, int[] y1, int[] wy) = Weights(area.Top, area.Height, block, firstRow, rows);
        void Row(int i)
        {
            Span<int> line = stackalloc int[columns * 3]; // the averages blended down to this row
            int above = y0[i] * columns * 3;
            int below = y1[i] * columns * 3;
            int w = wy[i];
            for (int j = 0; j < line.Length; j++)
            {
                line[j] = (averages[above + j] * (256 - w) + averages[below + j] * w) >> 8;
            }

            byte* p = pixels + (area.Top + i) * stride + area.Left * 4;
            for (int x = 0; x < area.Width; x++, p += 4)
            {
                int left = x0[x] * 3;
                int right = x1[x] * 3;
                int v = wx[x];
                p[0] = (byte)((line[left] * (256 - v) + line[right] * v) >> 8);
                p[1] = (byte)((line[left + 1] * (256 - v) + line[right + 1] * v) >> 8);
                p[2] = (byte)((line[left + 2] * (256 - v) + line[right + 2] * v) >> 8);
            }
        }

        // A whole screen is millions of pixels: its rows are shared out.
        if ((long)area.Width * area.Height >= 500_000)
        {
            Parallel.For(0, area.Height, Row);
        }
        else
        {
            for (int i = 0; i < area.Height; i++)
            {
                Row(i);
            }
        }
    }

    private static int Round(long sum, long count)
    {
        int average = (int)(sum / count);
        return Math.Min(255, (average + Step / 2) / Step * Step);
    }

    /// <summary>
    /// For each pixel along one side of the area: the two blocks (of the area's, from 0) whose
    /// centres it lies between, and how far it is from the first, out of 256.
    /// </summary>
    private static (int[] First, int[] Second, int[] Weight) Weights(int start, int length, int block, int firstBlock, int blocks)
    {
        int[] first = new int[length];
        int[] second = new int[length];
        int[] weight = new int[length];
        for (int i = 0; i < length; i++)
        {
            // Where this pixel's centre is, in blocks, from the first block's centre.
            double position = (start + i + 0.5) / block - 0.5 - firstBlock;
            int index = (int)Math.Floor(position);
            double fraction = position - index;
            first[i] = Math.Clamp(index, 0, blocks - 1);
            second[i] = Math.Clamp(index + 1, 0, blocks - 1);
            weight[i] = (int)Math.Round(fraction * 256);
        }

        return (first, second, weight);
    }
}
