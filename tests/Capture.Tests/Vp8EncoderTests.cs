using System.Runtime.InteropServices;
using Capture.Interop;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// VP8 for viewers below the pipeline: libvpx's structs and constants as <see cref="Vpx"/> declares
/// them, against what the shipped library's headers have (native/libvpx/layout.c's output, made when
/// it was built); NV12 to I420, with BT.709 made BT.601
/// (<see cref="Nv12ToI420"/>); and the encoder (<see cref="Vp8Encoder"/>): its frames decode (with
/// the same package's decoder) to the picture it was given, it makes a key frame when asked, and it
/// takes another bit rate without one.
/// </summary>
public sealed unsafe class Vp8EncoderTests
{
    private const int Width = 320;
    private const int Height = 192;

    [Fact]
    public void The_structs_and_constants_are_as_the_headers_of_the_shipped_libvpx_have_them()
    {
        // What layout.c printed when native/libvpx/build.ps1 built the library.
        var sizes = new Dictionary<string, int>();
        var offsets = new Dictionary<string, int>();
        var values = new Dictionary<string, int>();
        foreach (string line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "libvpx-layout.txt")))
        {
            string[] parts = line.Split(' ');
            switch (parts[0])
            {
                case "size": sizes[parts[1]] = int.Parse(parts[2]); break;
                case "offset": offsets[$"{parts[1]}.{parts[2]}"] = int.Parse(parts[3]); break;
                case "value": values[parts[1]] = int.Parse(parts[2]); break;
            }
        }

        // Each field Vpx declares is where libvpx has it. Where C has an array or a struct of two,
        // Vpx has a field for each part: (the C member, how far into it).
        void Check<T>(string type, Dictionary<string, (string Member, int Into)>? split = null)
            where T : unmanaged
        {
            Assert.Equal((type, sizes[type]), (type, sizeof(T)));
            foreach (System.Reflection.FieldInfo field in typeof(T).GetFields())
            {
                (string member, int into) = split is not null && split.TryGetValue(field.Name, out var part) ? part : (field.Name, 0);
                Assert.True(offsets.TryGetValue($"{type}.{member}", out int offset), $"layout.c prints no offset of {type}.{member}");
                Assert.Equal((type, field.Name, offset + into), (type, field.Name, (int)Marshal.OffsetOf<T>(field.Name)));
            }
        }

        Check<Vpx.CodecContext>("vpx_codec_ctx_t");
        Check<Vpx.EncoderConfig>("vpx_codec_enc_cfg_t", new()
        {
            ["g_timebase_num"] = ("g_timebase", 0),
            ["g_timebase_den"] = ("g_timebase", 4),
            ["rc_twopass_stats_in_buf"] = ("rc_twopass_stats_in", 0),
            ["rc_twopass_stats_in_sz"] = ("rc_twopass_stats_in", 8),
            ["rc_firstpass_mb_stats_in_buf"] = ("rc_firstpass_mb_stats_in", 0),
            ["rc_firstpass_mb_stats_in_sz"] = ("rc_firstpass_mb_stats_in", 8),
        });
        Check<Vpx.Image>("vpx_image_t", new()
        {
            ["planeY"] = ("planes", 0),
            ["planeU"] = ("planes", 8),
            ["planeV"] = ("planes", 16),
            ["planeAlpha"] = ("planes", 24),
            ["strideY"] = ("stride", 0),
            ["strideU"] = ("stride", 4),
            ["strideV"] = ("stride", 8),
            ["strideAlpha"] = ("stride", 12),
        });
        Check<Vpx.Packet>("vpx_codec_cx_pkt_t", new()
        {
            ["buf"] = ("data.frame.buf", 0),
            ["sz"] = ("data.frame.sz", 0),
            ["pts"] = ("data.frame.pts", 0),
            ["duration"] = ("data.frame.duration", 0),
            ["flags"] = ("data.frame.flags", 0),
            ["partition_id"] = ("data.frame.partition_id", 0),
        });

        Assert.Equal(
            new Dictionary<string, int>
            {
                ["VPX_ENCODER_ABI_VERSION"] = Vpx.EncoderAbiVersion,
                ["VPX_IMG_FMT_I420"] = Vpx.ImageFormatI420,
                ["VPX_DL_REALTIME"] = (int)Vpx.DeadlineRealtime,
                ["VPX_EFLAG_FORCE_KF"] = Vpx.ForceKeyFrame,
                ["VPX_FRAME_IS_KEY"] = (int)Vpx.FrameIsKey,
                ["VPX_CODEC_CX_FRAME_PKT"] = Vpx.FramePacket,
                ["VPX_CBR"] = Vpx.ConstantBitrate,
                ["VPX_ERROR_RESILIENT_DEFAULT"] = (int)Vpx.ErrorResilientDefault,
                ["VPX_KF_AUTO"] = Vpx.KeyFramesAuto,
                ["VPX_CODEC_OK"] = Vpx.Ok,
                ["VP8E_SET_CPUUSED"] = (int)Vpx.Control.CpuUsed,
                ["VP8E_SET_NOISE_SENSITIVITY"] = (int)Vpx.Control.NoiseSensitivity,
                ["VP8E_SET_STATIC_THRESHOLD"] = (int)Vpx.Control.StaticThreshold,
                ["VP8E_SET_TOKEN_PARTITIONS"] = (int)Vpx.Control.TokenPartitions,
                ["VP8E_SET_MAX_INTRA_BITRATE_PCT"] = (int)Vpx.Control.MaxIntraBitratePercent,
                ["VP8E_SET_SCREEN_CONTENT_MODE"] = (int)Vpx.Control.ScreenContentMode,
            },
            values);
    }

    [Fact]
    public void The_library_that_loads_is_libvpx_1_17()
    {
        Assert.Null(Vp8Support.Problem);
        Assert.Equal("v1.17.0", Vp8Support.Version);
    }

    [Fact]
    public void Nv12_becomes_i420_with_the_same_luma_and_its_colour_split_in_two()
    {
        byte[] nv12 = RandomNv12(Width, Height, seed: 1);
        (byte[] y, byte[] u, byte[] v) = Planes(Width, Height);

        Nv12ToI420.Convert(nv12, Width, Height, y, u, v, fromBt709: false);

        Assert.Equal(nv12[..(Width * Height)], y);
        for (int i = 0; i < u.Length; i++)
        {
            Assert.Equal((nv12[(Width * Height) + (2 * i)], nv12[(Width * Height) + (2 * i) + 1]), (u[i], v[i]));
        }
    }

    [Theory]
    [InlineData(320, 192)] // whole eights of colour pairs a row
    [InlineData(38, 6)]    // and a row that ends with pairs one at a time
    public void Bt709_becomes_bt601_within_a_level_of_the_two_matrices_worked_out_exactly(int width, int height)
    {
        byte[] nv12 = RandomNv12(width, height, seed: 2);
        (byte[] y, byte[] u, byte[] v) = Planes(width, height);

        Nv12ToI420.Convert(nv12, width, height, y, u, v, fromBt709: true);

        for (int row = 0; row < height / 2; row++)
        {
            for (int column = 0; column < width / 2; column++)
            {
                int chroma = (row * (width / 2)) + column;
                (double du, double dv) = (nv12[(width * height) + (chroma * 2)] - 128, nv12[(width * height) + (chroma * 2) + 1] - 128);
                AssertNear(128 + (0.98985 * du) - (0.11067 * dv), u[chroma]);
                AssertNear(128 + (0.98338 * dv) - (0.07246 * du), v[chroma]);
                foreach (int at in new[] { (2 * row * width) + (2 * column), (2 * row * width) + (2 * column) + 1, (((2 * row) + 1) * width) + (2 * column), (((2 * row) + 1) * width) + (2 * column) + 1 })
                {
                    AssertNear(nv12[at] + (0.09932 * du) + (0.19172 * dv), y[at]);
                }
            }
        }
    }

    [Fact]
    public void Bt709_red_becomes_bt601_red_and_grey_stays_grey()
    {
        // Limited-range red: (63, 102, 240) in BT.709, (81, 90, 240) in BT.601.
        (byte[] y, byte[] u, byte[] v) = Planes(16, 2);
        Nv12ToI420.Convert(Uniform(16, 2, 63, 102, 240), 16, 2, y, u, v, fromBt709: true);
        Assert.InRange(y[0], 81, 82);
        Assert.Equal((90, 240), (u[0], v[0]));

        Nv12ToI420.Convert(Uniform(16, 2, 180, 128, 128), 16, 2, y, u, v, fromBt709: true);
        Assert.All(y, luma => Assert.Equal(180, luma));
        Assert.Equal((128, 128), (u[7], v[7]));
    }

    [Fact]
    public void What_it_encodes_decodes_to_the_same_picture_beginning_with_a_key_frame()
    {
        using var encoder = new Vp8Encoder(Width, Height, 1_000_000, keyFrameInterval: 60);
        using var decoder = new TestVp8Decoder();
        List<(byte[] Data, bool IsKeyFrame)> frames = Encode(encoder, 5);

        Assert.True(frames[0].IsKeyFrame, "the first frame has to be a key frame");
        Assert.All(frames.Skip(1), frame => Assert.False(frame.IsKeyFrame));
        foreach ((byte[] data, _) in frames)
        {
            Assert.True(decoder.Decode(data), "a frame did not decode");
        }

        Assert.Equal((Width, Height), (decoder.Width, decoder.Height));
        AssertColour(decoder.AverageColour(16, 16, 64, 64), red: true, green: false, blue: false);
        AssertColour(decoder.AverageColour(Width - 80, 16, 64, 64), red: false, green: true, blue: false);
        AssertColour(decoder.AverageColour(16, Height - 80, 64, 64), red: false, green: false, blue: true);
        AssertColour(decoder.AverageColour(Width - 80, Height - 80, 64, 64), red: true, green: true, blue: true);
    }

    [Fact]
    public void It_makes_a_key_frame_when_asked_and_takes_another_bit_rate_without_one()
    {
        using var encoder = new Vp8Encoder(Width, Height, 1_000_000, keyFrameInterval: 600);
        using var decoder = new TestVp8Decoder();
        Assert.True(Encode(encoder, 3, decoder)[0].IsKeyFrame);

        Assert.True(Encode(encoder, 1, decoder, keyFrame: true, first: 3)[0].IsKeyFrame, "no key frame when asked for one");

        encoder.SetBitrate(300_000);
        Assert.Equal(300_000, encoder.BitrateBps);
        List<(byte[] Data, bool IsKeyFrame)> after = Encode(encoder, 5, decoder, first: 4);
        Assert.All(after, frame => Assert.False(frame.IsKeyFrame));
        Assert.Equal(9, decoder.Pictures); // every one decoded, across the change
    }

    [Theory]
    [InlineData(320, 180, 1)]
    [InlineData(640, 480, 2)]
    [InlineData(1920, 1080, 2)]
    [InlineData(2560, 1440, 2)]
    [InlineData(3840, 2160, 4)]
    public void Larger_pictures_are_encoded_on_more_threads_but_never_more_than_half_the_processors(int width, int height, int wanted)
    {
        Assert.Equal(Math.Clamp(Math.Min(wanted, Environment.ProcessorCount / 2), 1, wanted), Vp8Encoder.ThreadsFor(width, height));
    }

    /// <summary>Encodes <paramref name="count"/> pictures of four coloured quadrants, a frame apart at 30 fps; decodes each if given a decoder.</summary>
    private static List<(byte[] Data, bool IsKeyFrame)> Encode(Vp8Encoder encoder, int count, TestVp8Decoder? decoder = null, bool keyFrame = false, int first = 0)
    {
        (byte[] y, byte[] u, byte[] v) = Quadrants();
        var frames = new List<(byte[] Data, bool IsKeyFrame)>();
        for (int i = first; i < first + count; i++)
        {
            y[(Height / 2 * Width) + (i * 4 % Width)] ^= 0x40; // a little change each time
            fixed (byte* py = y)
            fixed (byte* pu = u)
            fixed (byte* pv = v)
            {
                (byte[] Data, bool IsKeyFrame) frame = encoder.Encode(py, pu, pv, Width, Width / 2, i * 333_333L, 333_333, keyFrame && i == first)
                    ?? throw new Xunit.Sdk.XunitException("the encoder left a picture out");
                frames.Add(frame);
                if (decoder is not null)
                {
                    Assert.True(decoder.Decode(frame.Data), "a frame did not decode");
                }
            }
        }

        return frames;
    }

    /// <summary>I420 of red, green, blue and white quadrants (BT.601, limited range), like the test frames.</summary>
    private static (byte[] Y, byte[] U, byte[] V) Quadrants()
    {
        (byte[] y, byte[] u, byte[] v) = Planes(Width, Height);
        (byte Y, byte U, byte V)[] colours = [(81, 90, 240), (145, 54, 34), (41, 240, 110), (235, 128, 128)]; // red, green, blue, white
        for (int row = 0; row < Height; row++)
        {
            for (int column = 0; column < Width; column++)
            {
                (byte cy, byte cu, byte cv) = colours[(row < Height / 2 ? 0 : 2) + (column < Width / 2 ? 0 : 1)];
                y[(row * Width) + column] = cy;
                if (row % 2 == 0 && column % 2 == 0)
                {
                    u[(row / 2 * (Width / 2)) + (column / 2)] = cu;
                    v[(row / 2 * (Width / 2)) + (column / 2)] = cv;
                }
            }
        }

        return (y, u, v);
    }

    private static (byte[] Y, byte[] U, byte[] V) Planes(int width, int height) =>
        (new byte[width * height], new byte[width / 2 * (height / 2)], new byte[width / 2 * (height / 2)]);

    private static byte[] RandomNv12(int width, int height, int seed)
    {
        byte[] nv12 = new byte[Nv12ToI420.Length(width, height)];
        new Random(seed).NextBytes(nv12);
        return nv12;
    }

    private static byte[] Uniform(int width, int height, byte y, byte u, byte v)
    {
        byte[] nv12 = new byte[Nv12ToI420.Length(width, height)];
        nv12.AsSpan(0, width * height).Fill(y);
        for (int i = width * height; i < nv12.Length; i += 2)
        {
            (nv12[i], nv12[i + 1]) = (u, v);
        }

        return nv12;
    }

    private static void AssertNear(double expected, byte actual) =>
        Assert.InRange(actual, Math.Clamp((int)Math.Round(expected) - 1, 0, 255), Math.Clamp((int)Math.Round(expected) + 1, 0, 255));

    /// <summary>Each of red, green and blue strong (above 180) or weak (below 50): the decoder's colours are not exactly the encoder's, but they are those.</summary>
    private static void AssertColour((double Blue, double Green, double Red) colour, bool red, bool green, bool blue)
    {
        foreach ((string name, double value, bool strong) in new[] { ("red", colour.Red, red), ("green", colour.Green, green), ("blue", colour.Blue, blue) })
        {
            Assert.True(strong ? value > 180 : value < 50, $"{name} is {value:0} in {colour}");
        }
    }
}
