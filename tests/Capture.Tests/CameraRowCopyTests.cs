using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>
/// How a camera's picture is copied out of the buffer Media Foundation hands over: which way up
/// its rows are, rows padded past the picture's width, and buffers too small for the picture,
/// which must be refused rather than read past their end. No camera is needed.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class CameraRowCopyTests
{
    private const int Width = 4;
    private const int Height = 3;
    private const int RowBytes = Width * 4;

    [TheoryNeeding(Needs.MediaFoundation)]
    [InlineData(RowBytes)]
    [InlineData(RowBytes + 8)] // rows padded past the picture
    public void Top_down_rows_are_copied_in_order_without_their_padding(int stride)
    {
        IMFMediaBuffer* buffer = Contiguous(stride, Height, memoryRow => (byte)(memoryRow + 1));

        Assert.Equal([1, 2, 3], RowsAfterCopy(buffer, stride));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Bottom_up_rows_come_out_top_row_first()
    {
        // A negative stride: the bottom row is first in memory.
        IMFMediaBuffer* buffer = Contiguous(RowBytes, Height, memoryRow => (byte)(Height - memoryRow));

        Assert.Equal([1, 2, 3], RowsAfterCopy(buffer, -RowBytes));
    }

    [TheoryNeeding(Needs.MediaFoundation)]
    [InlineData(false)]
    [InlineData(true)]
    public void A_two_dimensional_buffer_says_itself_which_way_up_its_rows_are(bool bottomUp)
    {
        IMFMediaBuffer* buffer = null;
        Mf.Check(MFCreate2DMediaBuffer(Width, Height, (uint)D3DFORMAT.D3DFMT_X8R8G8B8, bottomUp ? TRUE : FALSE, &buffer), "MFCreate2DMediaBuffer");
        IMF2DBuffer* buffer2D = Com.QueryInterface<IMF2DBuffer>((IUnknown*)buffer);
        byte* scan0 = null;
        int pitch = 0;
        Mf.Check(buffer2D->Lock2D(&scan0, &pitch), "Lock2D");
        for (int y = 0; y < Height; y++)
        {
            new Span<byte>(scan0 + y * pitch, RowBytes).Fill((byte)(y + 1)); // scan0 is the top row, whichever way the memory runs
        }

        buffer2D->Unlock2D();
        Com.Release(buffer2D);
        Assert.Equal(bottomUp, pitch < 0);

        // The default stride is ignored: the buffer knows better.
        Assert.Equal([1, 2, 3], RowsAfterCopy(buffer, defaultStride: 12345));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_buffer_too_short_for_the_picture_is_refused_and_nothing_is_copied()
    {
        IMFMediaBuffer* buffer = Contiguous(RowBytes, Height - 1, memoryRow => 1);

        Assert.Contains("were expected", RefusalOf(buffer, RowBytes));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Rows_narrower_than_the_picture_are_refused_and_nothing_is_copied()
    {
        IMFMediaBuffer* buffer = Contiguous(RowBytes / 2, Height * 2, memoryRow => 1);

        Assert.Contains($"rows of {RowBytes / 2} bytes where {RowBytes} were expected", RefusalOf(buffer, RowBytes / 2));
    }

    /// <summary>A plain memory buffer of <paramref name="rows"/> rows of <paramref name="stride"/> bytes, each filled with a value of its own.</summary>
    private static IMFMediaBuffer* Contiguous(int stride, int rows, Func<int, byte> valueOfRow)
    {
        IMFMediaBuffer* buffer = Mf.CreateBuffer(stride * rows);
        byte* memory = null;
        Mf.Check(buffer->Lock(&memory, null, null), "Lock");
        for (int row = 0; row < rows; row++)
        {
            new Span<byte>(memory + row * stride, stride).Fill(valueOfRow(row));
        }

        buffer->Unlock();
        Mf.Check(buffer->SetCurrentLength((uint)(stride * rows)), "SetCurrentLength");
        return buffer;
    }

    /// <summary>Copies the picture and returns the value each row came out with (every byte of a row has to agree).</summary>
    private static int[] RowsAfterCopy(IMFMediaBuffer* buffer, int defaultStride)
    {
        byte[] picture = new byte[RowBytes * Height];
        try
        {
            fixed (byte* destination = picture)
            {
                CameraCapturer.CopyRows(buffer, defaultStride, Width, Height, destination);
            }
        }
        finally
        {
            Com.Release(buffer);
        }

        return [.. Enumerable.Range(0, Height).Select(y =>
        {
            byte[] row = picture[(y * RowBytes)..((y + 1) * RowBytes)];
            Assert.All(row, value => Assert.Equal(row[0], value));
            return (int)row[0];
        })];
    }

    private static string RefusalOf(IMFMediaBuffer* buffer, int defaultStride)
    {
        byte[] picture = new byte[RowBytes * Height];
        Array.Fill(picture, (byte)0xEE);
        try
        {
            InvalidOperationException refusal = Assert.Throws<InvalidOperationException>(() =>
            {
                fixed (byte* destination = picture)
                {
                    CameraCapturer.CopyRows(buffer, defaultStride, Width, Height, destination);
                }
            });

            Assert.All(picture, value => Assert.Equal(0xEE, value));
            return refusal.Message;
        }
        finally
        {
            Com.Release(buffer);
        }
    }
}
