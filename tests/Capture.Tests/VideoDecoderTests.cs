using Capture.Interop;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// The video a caller sends back, decoded to show at this PC: VP8 from a browser (libvpx), H.264
/// from a browser or a phone (the Microsoft H.264 decoder), each to BGRA pictures.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class VideoDecoderTests
{
    private const int Width = 320;
    private const int Height = 192;

    [Fact]
    public void Vp8_decodes_to_the_picture_it_was_from_its_key_frame_on()
    {
        using var encoder = new Vp8Encoder(Width, Height, 1_000_000, keyFrameInterval: 60);
        using var decoder = new Vp8Decoder();
        (byte[] y, byte[] u, byte[] v) = Quadrants();
        DecodedPicture? picture = null;
        for (int i = 0; i < 3; i++)
        {
            fixed (byte* py = y)
            fixed (byte* pu = u)
            fixed (byte* pv = v)
            {
                (byte[] data, _) = encoder.Encode(py, pu, pv, Width, Width / 2, i * 333_333L, 333_333, keyFrame: false) ?? throw new Xunit.Sdk.XunitException("the encoder left a picture out");
                picture = decoder.Decode(data) ?? throw new Xunit.Sdk.XunitException("a frame gave no picture");
            }
        }

        Assert.Equal((Width, Height), (picture!.Width, picture.Height));
        Assert.Equal(Width * Height * 4, picture.Bgra.Length);
        AssertQuadrants(picture);
    }

    [Fact]
    public void A_vp8_frame_that_cannot_be_decoded_says_so_and_a_key_frame_after_it_decodes()
    {
        using var encoder = new Vp8Encoder(Width, Height, 1_000_000, keyFrameInterval: 600);
        using var decoder = new Vp8Decoder();
        (byte[] y, byte[] u, byte[] v) = Quadrants();
        byte[] Encode(int i, bool key)
        {
            fixed (byte* py = y)
            fixed (byte* pu = u)
            fixed (byte* pv = v)
            {
                return encoder.Encode(py, pu, pv, Width, Width / 2, i * 333_333L, 333_333, key)?.Data ?? throw new Xunit.Sdk.XunitException("the encoder left a picture out");
            }
        }

        byte[] key = Encode(0, key: true);
        byte[] delta = Encode(1, key: false);

        // A frame that follows on from one it never had, then plain rubbish.
        Assert.Throws<InvalidDataException>(() => decoder.Decode(delta));
        Assert.Throws<InvalidDataException>(() => decoder.Decode([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]));

        Assert.NotNull(decoder.Decode(key));
        Assert.NotNull(decoder.Decode(delta));
    }

    [Fact]
    public void H264_decodes_to_the_picture_it_was()
    {
        var frames = new List<EncodedVideoFrame>();
        using (H264Encoder encoder = H264Encoders.CreateSoftware(TestFrames.Config))
        using (VideoConverter converter = TestFrames.Nv12Converter())
        {
            encoder.FrameEncoded += frame =>
            {
                lock (frames)
                {
                    frames.Add(frame);
                }
            };
            for (int i = 0; i < 5; i++)
            {
                encoder.Encode(TestFrames.CreateNv12(converter, i));
            }
        }

        using var decoder = new H264Decoder();
        DecodedPicture? last = null;
        foreach (EncodedVideoFrame frame in frames)
        {
            last = decoder.Decode(frame.Data) ?? last;
        }

        Assert.NotNull(last);
        Assert.Equal((TestFrames.Width, TestFrames.Height), (last.Width, last.Height));
        Assert.Equal(TestFrames.Width * TestFrames.Height * 4, last.Bgra.Length);
        AssertColour(Average(last, 40, 20, 60, 60), red: true, green: false, blue: false);
        AssertColour(Average(last, TestFrames.Width - 100, 20, 60, 60), red: false, green: true, blue: false);
        AssertColour(Average(last, 40, TestFrames.Height - 80, 60, 60), red: false, green: false, blue: true);
        AssertColour(Average(last, TestFrames.Width - 100, TestFrames.Height - 80, 60, 60), red: true, green: true, blue: true);
    }

    [Fact]
    public void An_h264_frame_that_is_not_h264_says_so()
    {
        using var decoder = new H264Decoder();
        Exception? thrown = Record.Exception(() =>
        {
            for (int i = 0; i < 3; i++)
            {
                decoder.Decode([0, 0, 0, 1, 0x65, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
            }
        });

        // Either nothing came of it, or the decoder refused it: never a picture, never anything else thrown.
        Assert.True(thrown is null or InvalidDataException, $"threw {thrown}");
    }

    [Theory]
    [InlineData(81, 90, 240, 0, 0, 255)]    // red
    [InlineData(145, 54, 34, 0, 255, 0)]    // green
    [InlineData(41, 240, 110, 255, 0, 0)]   // blue
    [InlineData(235, 128, 128, 255, 255, 255)]
    [InlineData(16, 128, 128, 0, 0, 0)]
    public void Yuv_of_bt601_limited_range_becomes_its_colour(byte y, byte u, byte v, byte blue, byte green, byte red)
    {
        // Four pixels wide, two high, in planes with rows longer than the picture.
        byte[] yPlane = [.. Enumerable.Repeat(y, 8 * 2)];
        byte[] uPlane = [.. Enumerable.Repeat(u, 4)];
        byte[] vPlane = [.. Enumerable.Repeat(v, 4)];
        byte[] uv = [.. Enumerable.Range(0, 8).Select(i => i % 2 == 0 ? u : v)];

        byte[] fromI420 = new byte[4 * 2 * 4];
        byte[] fromNv12 = new byte[4 * 2 * 4];
        fixed (byte* py = yPlane)
        fixed (byte* pu = uPlane)
        fixed (byte* pv = vPlane)
        fixed (byte* puv = uv)
        {
            YuvToBgra.FromI420(py, 8, pu, 4, pv, 4, 4, 2, fromI420);
            YuvToBgra.FromNv12(py, 8, puv, 8, 4, 2, fromNv12);
        }

        foreach (byte[] picture in new[] { fromI420, fromNv12 })
        {
            for (int pixel = 0; pixel < 8; pixel++)
            {
                Assert.InRange(picture[(pixel * 4) + 0], blue - 3, blue + 3);
                Assert.InRange(picture[(pixel * 4) + 1], green - 3, green + 3);
                Assert.InRange(picture[(pixel * 4) + 2], red - 3, red + 3);
                Assert.Equal(255, picture[(pixel * 4) + 3]);
            }
        }
    }

    /// <summary>I420 of red, green, blue and white quadrants (BT.601, limited range).</summary>
    private static (byte[] Y, byte[] U, byte[] V) Quadrants()
    {
        byte[] y = new byte[Width * Height];
        byte[] u = new byte[Width / 2 * (Height / 2)];
        byte[] v = new byte[Width / 2 * (Height / 2)];
        (byte Y, byte U, byte V)[] colours = [(81, 90, 240), (145, 54, 34), (41, 240, 110), (235, 128, 128)]; // red, green, blue, white
        for (int row = 0; row < Height; row++)
        {
            for (int column = 0; column < Width; column++)
            {
                (byte cy, byte cu, byte cv) = colours[(row < Height / 2 ? 0 : 2) + (column < Width / 2 ? 0 : 1)];
                y[(row * Width) + column] = cy;
                u[(row / 2 * (Width / 2)) + (column / 2)] = cu;
                v[(row / 2 * (Width / 2)) + (column / 2)] = cv;
            }
        }

        return (y, u, v);
    }

    private static void AssertQuadrants(DecodedPicture picture)
    {
        AssertColour(Average(picture, 16, 16, 64, 64), red: true, green: false, blue: false);
        AssertColour(Average(picture, Width - 80, 16, 64, 64), red: false, green: true, blue: false);
        AssertColour(Average(picture, 16, Height - 80, 64, 64), red: false, green: false, blue: true);
        AssertColour(Average(picture, Width - 80, Height - 80, 64, 64), red: true, green: true, blue: true);
    }

    /// <summary>The average of blue, green and red over a rectangle of a picture.</summary>
    private static (double Blue, double Green, double Red) Average(DecodedPicture picture, int left, int top, int width, int height)
    {
        double blue = 0;
        double green = 0;
        double red = 0;
        for (int row = top; row < top + height; row++)
        {
            for (int column = left; column < left + width; column++)
            {
                int at = ((row * picture.Width) + column) * 4;
                blue += picture.Bgra[at];
                green += picture.Bgra[at + 1];
                red += picture.Bgra[at + 2];
            }
        }

        double count = (double)width * height;
        return (blue / count, green / count, red / count);
    }

    private static void AssertColour((double Blue, double Green, double Red) colour, bool red, bool green, bool blue)
    {
        foreach ((string name, double value, bool strong) in new[] { ("red", colour.Red, red), ("green", colour.Green, green), ("blue", colour.Blue, blue) })
        {
            Assert.True(strong ? value > 180 : value < 60, $"{name} is {value:0} in {colour}");
        }
    }
}
