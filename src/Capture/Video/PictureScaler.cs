namespace Capture.Video;

/// <summary>
/// Scales part of a top-down BGRX picture into part of another, on the CPU: a window into its
/// stream's fixed size, and the camera into its inset. Each pixel drawn is the average of the
/// pixels it covers (at least one), so text that is made smaller stays as readable as it can, and
/// a pixel drawn only ever takes from the pixels <see cref="DesktopView.ToPicture"/> says it shows.
/// A part drawn at its own size is copied as it is. Where the part reaches past the edges of its
/// picture (a window partly off the screens), what is past them counts as black.
/// </summary>
internal static unsafe class PictureScaler
{
    /// <summary>
    /// Draws <paramref name="from"/> of the picture at <paramref name="source"/> (<paramref name="sourceWidth"/>
    /// by <paramref name="sourceHeight"/>, rows <paramref name="sourceStride"/> bytes apart) into
    /// <paramref name="to"/> of the picture at <paramref name="destination"/> (rows
    /// <paramref name="destinationStride"/> bytes apart), which has to lie inside that picture.
    /// </summary>
    public static void Scale(byte* source, int sourceStride, int sourceWidth, int sourceHeight, DesktopRect from, byte* destination, int destinationStride, DesktopRect to)
    {
        if (from.IsEmpty || to.IsEmpty)
        {
            return;
        }

        DesktopRect inside = from.Intersect(new DesktopRect(0, 0, sourceWidth, sourceHeight));
        if (from.Width == to.Width && from.Height == to.Height)
        {
            if (inside != from)
            {
                Clear(destination, destinationStride, to);
            }

            int rowBytes = inside.Width * 4;
            for (int y = inside.Top; y < inside.Bottom; y++)
            {
                byte* target = destination + (long)(to.Top + y - from.Top) * destinationStride + (to.Left + inside.Left - from.Left) * 4;
                Buffer.MemoryCopy(source + (long)y * sourceStride + inside.Left * 4, target, rowBytes, rowBytes);
            }

            return;
        }

        // The columns and rows of the source that each column and row drawn covers, and of those
        // the ones inside the source picture.
        Covered[] columns = Spans(from.Left, from.Width, to.Width, sourceWidth);
        Covered[] rows = Spans(from.Top, from.Height, to.Height, sourceHeight);
        for (int y = 0; y < to.Height; y++)
        {
            byte* target = destination + (long)(to.Top + y) * destinationStride + to.Left * 4;
            Covered rowSpan = rows[y];
            for (int x = 0; x < to.Width; x++)
            {
                Covered columnSpan = columns[x];
                int blue = 0;
                int green = 0;
                int red = 0;
                byte* row = source + (long)rowSpan.First * sourceStride + columnSpan.First * 4;
                for (int r = 0; r < rowSpan.Inside; r++, row += sourceStride)
                {
                    byte* pixel = row;
                    for (int c = 0; c < columnSpan.Inside; c++, pixel += 4)
                    {
                        blue += pixel[0];
                        green += pixel[1];
                        red += pixel[2];
                    }
                }

                int count = rowSpan.Count * columnSpan.Count;
                int half = count / 2;
                target[0] = (byte)((blue + half) / count);
                target[1] = (byte)((green + half) / count);
                target[2] = (byte)((red + half) / count);
                target[3] = 0xFF;
                target += 4;
            }
        }
    }

    /// <summary>Makes <paramref name="rect"/> of a picture black.</summary>
    public static void Clear(byte* pixels, int stride, DesktopRect rect)
    {
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            new Span<byte>(pixels + (long)y * stride + rect.Left * 4, rect.Width * 4).Clear();
        }
    }

    /// <summary>
    /// For each of <paramref name="drawn"/> columns (or rows), the ones of the <paramref name="size"/>
    /// from <paramref name="start"/> that it covers: how many, and of those the first and how many
    /// lie inside a picture <paramref name="limit"/> wide (or tall).
    /// </summary>
    private static Covered[] Spans(int start, int size, int drawn, int limit)
    {
        var spans = new Covered[drawn];
        for (int i = 0; i < drawn; i++)
        {
            int first = start + (int)((long)i * size / drawn);
            int end = Math.Max(first + 1, start + (int)((long)(i + 1) * size / drawn));
            end = Math.Min(end, start + size);
            int insideFirst = Math.Clamp(first, 0, limit);
            int insideEnd = Math.Clamp(end, 0, limit);
            spans[i] = new Covered(end - first, insideFirst, Math.Max(0, insideEnd - insideFirst));
        }

        return spans;
    }

    /// <summary>The source columns (or rows) one drawn column covers: how many in all, and the first and how many of them inside the picture.</summary>
    private readonly record struct Covered(int Count, int First, int Inside);
}
