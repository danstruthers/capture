using Capture.Interop;r
using Capture.Video;r
using TerraFX.Interop.DirectX;r
using TerraFX.Interop.Windows;r
using static TerraFX.Interop.Windows.Windows;r
r
namespace Capture.Tests;r
r
/// <summary>r
/// How a camera's picture is copied out of the buffer Media Foundation hands over: which way upr
/// its rows are, rows padded past the picture's width, and buffers too small for the picture,r
/// which must be refused rather than read past their end. No camera is needed.r
/// </summary>r
[Collection(MediaFoundationCollection.Name)]r
public sealed unsafe class CameraRowCopyTestsr
{r
    private const int Width = 4;r
    private const int Height = 3;r
    private const int RowBytes = Width * 4;r
r
    [TheoryNeeding(Needs.MediaFoundation)]r
    [InlineData(RowBytes)]r
    [InlineData(RowBytes + 8)] // rows padded past the picturer
    public void Top_down_rows_are_copied_in_order_without_their_padding(int stride)r
    {r
        IMFMediaBuffer* buffer = Contiguous(stride, Height, memoryRow => (byte)(memoryRow + 1));r
r
        Assert.Equal([1, 2, 3], RowsAfterCopy(buffer, stride));r
    }r
r
    [FactNeeding(Needs.MediaFoundation)]r
    public void Bottom_up_rows_come_out_top_row_first()r
    {r
        // A negative stride: the bottom row is first in memory.r
        IMFMediaBuffer* buffer = Contiguous(RowBytes, Height, memoryRow => (byte)(Height - memoryRow));r
r
        Assert.Equal([1, 2, 3], RowsAfterCopy(buffer, -RowBytes));r
    }r
r
    [TheoryNeeding(Needs.MediaFoundation)]r
    [InlineData(false)]r
    [InlineData(true)]r
    public void A_two_dimensional_buffer_says_itself_which_way_up_its_rows_are(bool bottomUp)r
    {r
        IMFMediaBuffer* buffer = null;r
        Mf.Check(MFCreate2DMediaBuffer(Width, Height, (uint)D3DFORMAT.D3DFMT_X8R8G8B8, bottomUp ? TRUE : FALSE, &buffer), "MFCreate2DMediaBuffer");r
        IMF2DBuffer* buffer2D = Com.QueryInterface<IMF2DBuffer>((IUnknown*)buffer);r
        byte* scan0 = null;r
        int pitch = 0;r
        Mf.Check(buffer2D->Lock2D(&scan0, &pitch), "Lock2D");r
        for (int y = 0; y < Height; y++)r
        {r
            new Span<byte>(scan0 + y * pitch, RowBytes).Fill((byte)(y + 1)); // scan0 is the top row, whichever way the memory runsr
        }r
r
        buffer2D->Unlock2D();r
        Com.Release(buffer2D);r
        Assert.Equal(bottomUp, pitch < 0);r
r
        // The default stride is ignored: the buffer knows better.r
        Assert.Equal([1, 2, 3], RowsAfterCopy(buffer, defaultStride: 12345));r
    }r
r
    [FactNeeding(Needs.MediaFoundation)]r
    public void A_buffer_too_short_for_the_picture_is_refused_and_nothing_is_copied()r
    {r
        IMFMediaBuffer* buffer = Contiguous(RowBytes, Height - 1, memoryRow => 1);r
r
        Assert.Contains("were expected", RefusalOf(buffer, RowBytes));r
    }r
r
    [FactNeeding(Needs.MediaFoundation)]r
    public void Rows_narrower_than_the_picture_are_refused_and_nothing_is_copied()r
    {r
        IMFMediaBuffer* buffer = Contiguous(RowBytes / 2, Height * 2, memoryRow => 1);r
r
        Assert.Contains($"rows of {RowBytes / 2} bytes where {RowBytes} were expected", RefusalOf(buffer, RowBytes / 2));r
    }r
r
    /// <summary>A plain memory buffer of <paramref name="rows"/> rows of <paramref name="stride"/> bytes, each filled with a value of its own.</summary>r
    private static IMFMediaBuffer* Contiguous(int stride, int rows, Func<int, byte> valueOfRow)r
    {r
        IMFMediaBuffer* buffer = Mf.CreateBuffer(stride * rows);r
        byte* memory = null;r
        Mf.Check(buffer->Lock(&memory, null, null), "Lock");r
        for (int row = 0; row < rows; row++)r
        {r
            new Span<byte>(memory + row * stride, stride).Fill(valueOfRow(row));r
        }r
r
        buffer->Unlock();r
        Mf.Check(buffer->SetCurrentLength((uint)(stride * rows)), "SetCurrentLength");r
        return buffer;r
    }r
r
    /// <summary>Copies the picture and returns the value each row came out with (every byte of a row has to agree).</summary>r
    private static int[] RowsAfterCopy(IMFMediaBuffer* buffer, int defaultStride)r
    {r
        byte[] picture = new byte[RowBytes * Height];r
        tryr
        {r
            fixed (byte* destination = picture)r
            {r
                CameraCapturer.CopyRows(buffer, defaultStride, Width, Height, destination);r
            }r
        }r
        finallyr
        {r
            Com.Release(buffer);r
        }r
r
        return [.. Enumerable.Range(0, Height).Select(y =>r
        {r
            byte[] row = picture[(y * RowBytes)..((y + 1) * RowBytes)];r
            Assert.All(row, value => Assert.Equal(row[0], value));r
            return (int)row[0];r
        })];r
    }r
r
    private static string RefusalOf(IMFMediaBuffer* buffer, int defaultStride)r
    {r
        byte[] picture = new byte[RowBytes * Height];r
        Array.Fill(picture, (byte)0xEE);r
        tryr
        {r
            InvalidOperationException refusal = Assert.Throws<InvalidOperationException>(() =>r
            {r
                fixed (byte* destination = picture)r
                {r
                    CameraCapturer.CopyRows(buffer, defaultStride, Width, Height, destination);r
                }r
            });r
r
            Assert.All(picture, value => Assert.Equal(0xEE, value));r
            return refusal.Message;r
        }r
        finallyr
        {r
            Com.Release(buffer);r
        }r
    }r
}r
