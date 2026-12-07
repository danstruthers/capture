using System.Buffers;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Capture.Video;

/// <summary>
/// Scales part of a top-down BGRX picture into part of another, on the CPU: a window larger than its
/// stream into the stream's fixed size, and the camera into its inset. Each pixel drawn is the
/// average of exactly the part of the source it covers, its footprint: with S source columns drawn
/// as P, column x drawn covers source columns x * S / P up to (x + 1) * S / P, and a source column
/// only partly inside that counts for as much of it as is inside (rows likewise). So text made
/// smaller is even, with no column dropped or doubled; a picture halved is the plain average of
/// each 2x2 block; and a pixel drawn only ever takes from the source pixels its footprint covers,
/// which are the ones <see cref="DesktopView.ToPicture"/> says it shows: no weight reaches past
/// them, as a wider filter's (bilinear, bicubic) would. A part drawn at its own size is copied as
/// it is. Where the part reaches past the edges of its picture (a window partly off the screens),
/// what is past them counts as black.
/// </summary>
internal static unsafe class PictureScaler
{
    // The weights are fixed point, those of each column (or row) drawn adding up to exactly One, so
    // that an area of one colour stays exactly that colour.
    private const int WeightBits = 14;
    private const int One = 1 << WeightBits;

    // Between the two passes each value keeps 8 bits below the level (at most 255 << 8), so that
    // the second pass's sums (at most that times One) fit in an int.
    private const int BetweenShift = WeightBits - 8;
    private const int OutShift = WeightBits + 8;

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

        if (inside.IsEmpty)
        {
            Clear(destination, destinationStride, to);
            return;
        }

        // In two passes: for each row drawn, the source rows it covers are blended into one line
        // (each column inside the source, each of its four bytes), then the line's columns are
        // blended into the row drawn.
        Footprints columns = Footprints.Of(from.Left, from.Width, to.Width, inside.Left, inside.Right);
        Footprints rows = Footprints.Of(from.Top, from.Height, to.Height, inside.Top, inside.Bottom);
        int values = inside.Width * 4;
        int[] lineArray = ArrayPool<int>.Shared.Rent(values);
        try
        {
            fixed (int* line = lineArray)
            fixed (int* rowStarts = rows.Starts, rowIndexes = rows.Indexes, rowWeights = rows.Weights)
            fixed (int* columnStarts = columns.Starts, columnIndexes = columns.Indexes, columnWeights = columns.Weights)
            {
                byte* first = source + (long)inside.Top * sourceStride + inside.Left * 4;
                for (int y = 0; y < to.Height; y++)
                {
                    int start = rowStarts[y];
                    BlendRows(first, sourceStride, rowIndexes + start, rowWeights + start, rowStarts[y + 1] - start, line, values);
                    BlendColumns(line, columnStarts, columnIndexes, columnWeights, destination + (long)(to.Top + y) * destinationStride + to.Left * 4, to.Width);
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(lineArray);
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
    /// Blends <paramref name="count"/> rows of the source, <paramref name="indexes"/> rows below
    /// <paramref name="first"/> (the first row and column inside the source), each weighted by
    /// <paramref name="weights"/>, into <paramref name="line"/>: <paramref name="values"/> values,
    /// each with 8 bits below the level. No rows (all of them past the source's edges) is black.
    /// </summary>
    private static void BlendRows(byte* first, int stride, int* indexes, int* weights, int count, int* line, int values)
    {
        const int Half = 1 << (BetweenShift - 1);
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i + 8 <= values; i += 8)
            {
                Vector256<int> sum = Vector256.Create(Half);
                for (int r = 0; r < count; r++)
                {
                    Vector256<int> pixels = Avx2.ConvertToVector256Int32(first + (long)indexes[r] * stride + i);
                    sum = Avx2.Add(sum, Avx2.MultiplyLow(pixels, Vector256.Create(weights[r])));
                }

                Avx.Store(line + i, Avx2.ShiftRightArithmetic(sum, BetweenShift));
            }
        }

        for (; i < values; i++)
        {
            int sum = Half;
            for (int r = 0; r < count; r++)
            {
                sum += first[(long)indexes[r] * stride + i] * weights[r];
            }

            line[i] = sum >> BetweenShift;
        }
    }

    /// <summary>Blends the columns of <paramref name="line"/> into <paramref name="width"/> pixels drawn at <paramref name="target"/>, each with its footprint's columns and weights.</summary>
    private static void BlendColumns(int* line, int* starts, int* indexes, int* weights, byte* target, int width)
    {
        const int Half = 1 << (OutShift - 1);
        for (int x = 0; x < width; x++, target += 4)
        {
            Vector128<int> sum = Vector128.Create(Half);
            for (int c = starts[x]; c < starts[x + 1]; c++)
            {
                sum += Vector128.Load(line + indexes[c] * 4) * weights[c];
            }

            // Each level is 0 to 255, as no weight is below 0 and they add up to at most One.
            Vector128<int> level = Vector128.ShiftRightArithmetic(sum, OutShift);
            target[0] = (byte)level.GetElement(0);
            target[1] = (byte)level.GetElement(1);
            target[2] = (byte)level.GetElement(2);
            target[3] = 0xFF;
        }
    }

    /// <summary>
    /// For each column (or row) drawn, the source columns its footprint covers that lie inside the
    /// source picture, and how much each one counts: for column x drawn, the entries from
    /// <see cref="Starts"/>[x] up to <see cref="Starts"/>[x + 1] of <see cref="Indexes"/> and <see cref="Weights"/>.
    /// </summary>
    private sealed class Footprints
    {
        private Footprints(int[] starts, int[] indexes, int[] weights)
        {
            Starts = starts;
            Indexes = indexes;
            Weights = weights;
        }

        /// <summary>Where each column drawn begins in <see cref="Indexes"/> and <see cref="Weights"/>, and after the last, where they end.</summary>
        public int[] Starts { get; }

        /// <summary>The source columns covered, counted from the first one inside the source picture.</summary>
        public int[] Indexes { get; }

        /// <summary>How much each one counts, in fixed point: those of a footprint add up to <see cref="One"/>, less those past the source's edges.</summary>
        public int[] Weights { get; }

        /// <summary>
        /// The footprints of <paramref name="drawn"/> columns (or rows) showing the
        /// <paramref name="size"/> from <paramref name="start"/>, of which those from
        /// <paramref name="insideStart"/> up to <paramref name="insideEnd"/> are in the source
        /// picture; the others count as black, so they are left out, their weight with them.
        /// </summary>
        public static Footprints Of(int start, int size, int drawn, int insideStart, int insideEnd)
        {
            // Measured in 1/drawn of a source column, so that every edge is a whole number: source
            // column i (from start) is i * drawn up to (i + 1) * drawn, and column x drawn covers
            // x * size up to (x + 1) * size, exactly. Each source column the footprint overlaps
            // counts for the length of the overlap over size. In fixed point each weight is the
            // running total after it, rounded, less that before it, so that a footprint's weights
            // add up to exactly One, none is below 0, and a column not overlapped is never given any.
            int[] starts = new int[drawn + 1];
            int[] indexes = new int[size + (2 * drawn)];
            int[] weights = new int[indexes.Length];
            int count = 0;
            for (int x = 0; x < drawn; x++)
            {
                starts[x] = count;
                long begin = (long)x * size;
                long end = begin + size;
                long covered = 0;
                int given = 0;
                for (int i = (int)(begin / drawn); (long)i * drawn < end; i++)
                {
                    covered += Math.Min((long)(i + 1) * drawn, end) - Math.Max((long)i * drawn, begin);
                    int upTo = (int)(((covered * One) + (size / 2)) / size);
                    int weight = upTo - given;
                    given = upTo;
                    int column = start + i;
                    if (weight > 0 && column >= insideStart && column < insideEnd)
                    {
                        indexes[count] = column - insideStart;
                        weights[count] = weight;
                        count++;
                    }
                }
            }

            starts[drawn] = count;
            return new Footprints(starts, indexes, weights);
        }
    }
}
