using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Tests;

/// <summary>
/// Feeds the converter the scRGB values Windows composes SDR content into in HDR mode, and checks
/// that the original 8-bit values come back; and HDR highlights brighter than SDR white, which are
/// toned down (or clipped). They run on WARP, Windows' software rasterizer, so they need no
/// graphics adapter, let alone an HDR screen, and give the same answer on every machine.
/// </summary>
public sealed unsafe class HdrToSdrConverterTests : IDisposable
{
    // Not multiples of the shader's 16 x 16 thread groups, so the edges are covered too.
    private const int Width = 262;
    private const int Height = 3;

    /// <summary>Frames a sixtieth of a second apart, as a screen showing a video gives them.</summary>
    private const double FrameSeconds = 1.0 / 60;

    /// <summary>The brightest light in <see cref="Highlights"/>, in SDR whites: 1920 nits with white at 240.</summary>
    private const double Peak = 8;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;

    public HdrToSdrConverterTests()
    {
        HRESULT hr = Direct3D.CreateWarpDevice(out _device, out _context, out D3D_FEATURE_LEVEL featureLevel);
        Assert.True(hr.SUCCEEDED && featureLevel >= D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0, $"No feature level 11 WARP device (0x{hr.Value:X8}, level 0x{(int)featureLevel:X}).");
    }

    public void Dispose()
    {
        Com.Release(ref _context);
        Com.Release(ref _device);
    }

    [Theory]
    [InlineData(80, "compress")]   // SDR white at scRGB 1.0
    [InlineData(240, "compress")]  // this development machine's setting
    [InlineData(480, "compress")]
    [InlineData(80, "clip")]
    [InlineData(240, "clip")]
    [InlineData(480, "clip")]
    public void Sdr_content_comes_back_with_the_values_it_was_drawn_with(double whiteLevel, string highlights)
    {
        using var converter = new HdrToSdrConverter(_device, _context, Width, Height, Parse(highlights));
        byte[] picture = Convert(converter, Sdr(whiteLevel), whiteLevel, At(0));

        for (int y = 0; y < Height; y++)
        {
            for (int level = 0; level < 256; level++)
            {
                (int red, int green, int blue) = DrawnAt(level);
                AssertPixel(picture, level, y, red, green, blue);
            }

            AssertPixel(picture, 256, y, 0, 0, 0);                         // negative: a colour outside the sRGB gamut
            AssertPixel(picture, 257, y, 0, Encode(0.3), Encode(0.2));     // partly outside: its negative part is dropped
            AssertPixel(picture, 258, y, 255, 255, 255);
            AssertPixel(picture, 259, y, 255, 0, 0);
        }
    }

    [Theory]
    [InlineData(80)]
    [InlineData(240)]
    [InlineData(480)]
    public void Without_highlights_compressing_gives_exactly_what_clipping_does(double whiteLevel)
    {
        using var compress = new HdrToSdrConverter(_device, _context, Width, Height, HdrHighlights.Compress);
        using var clip = new HdrToSdrConverter(_device, _context, Width, Height, HdrHighlights.Clip);

        Assert.Equal(Convert(clip, Sdr(whiteLevel), whiteLevel, At(0)), Convert(compress, Sdr(whiteLevel), whiteLevel, At(0)));
        Assert.False(compress.Settling);
    }

    [Fact]
    public void Clipping_makes_light_beyond_sdr_white_white_and_colours_outside_srgb_black()
    {
        using var converter = new HdrToSdrConverter(_device, _context, Width, Height, HdrHighlights.Clip);
        byte[] picture = Convert(converter, Composed(240), 240, At(0));

        AssertPixel(picture, 256, 0, 255, 255, 255);           // twice as bright as SDR white
        AssertPixel(picture, 257, 0, 255, 255, 255);           // an HDR highlight of 1000 nits
        AssertPixel(picture, 258, 0, 0, 0, 0);                 // negative: a colour outside the sRGB gamut
        AssertPixel(picture, 259, 1, 255, 0, 0);               // pure red at SDR white
        AssertPixel(picture, 260, 2, 255, Encode(0.5), 255);   // each channel clipped on its own, as before

        // Nothing is carried from one picture to the next: SDR content right after is exact.
        byte[] after = Convert(converter, Sdr(240), 240, At(FrameSeconds));
        AssertPixel(after, 258, 0, 255, 255, 255);
        AssertPixel(after, 200, 1, DrawnAt(200).Red, DrawnAt(200).Green, DrawnAt(200).Blue);
        Assert.False(converter.Settling);
    }

    [Fact]
    public void Highlights_are_toned_down_to_fit_below_white()
    {
        using var converter = new HdrToSdrConverter(_device, _context, Width, Height);
        byte[] picture = Convert(converter, Highlights(240), 240, At(0));

        // The first picture takes its own peak: 8 SDR whites, so the knee is at half of white.
        for (int x = 0; x < Width; x++)
        {
            for (int y = 0; y < Height; y++)
            {
                (double red, double green, double blue) = HighlightsAt(x, y);
                int offset = (y * Width + x) * 4;
                (int r, int g, int b) = (picture[offset + 2], picture[offset + 1], picture[offset]);
                double brightest = Math.Max(red, Math.Max(green, blue));
                if (brightest <= 0.5)
                {
                    // Below the knee: as drawn.
                    AssertPixel(picture, x, y, Encode(red), Encode(green), Encode(blue));
                }
                else
                {
                    double scale = Curve(brightest, Peak) / brightest;
                    AssertPixel(picture, x, y, Encode(red * scale), Encode(green * scale), Encode(blue * scale));
                }
            }
        }

        // Brighter in, brighter or the same out; highlights well apart stay apart; the peak is white.
        int[] grey = [.. Enumerable.Range(0, Width).Select(x => (int)picture[(Width + x) * 4 + 2])];
        Assert.True(grey.Zip(grey.Skip(1)).All(pair => pair.First <= pair.Second), string.Join(" ", grey));
        int[] steps = [.. new[] { 1.0, 2, 4, 6, Peak }.Select(light => grey[RampColumn(light)])];
        Assert.True(steps.Zip(steps.Skip(1)).All(pair => pair.First < pair.Second), string.Join(" ", steps));
        AssertPixel(picture, Width - 1, 1, 255, 255, 255);

        // A bright orange keeps its hue: the same ratios of red, green and blue in linear light.
        int column = RampColumn(4);
        int at = (2 * Width + column) * 4;
        Assert.InRange(Decode(picture[at + 1]) / Decode(picture[at + 2]), 0.48, 0.52);
        Assert.InRange(Decode(picture[at]) / Decode(picture[at + 2]), 0.23, 0.27);
        Assert.True(picture[at + 2] < 255, "the orange is not clipped");

        // SDR white itself is dimmed to make room, colours outside sRGB are still black.
        AssertPixel(picture, 258, 0, Encode(Curve(1, Peak)), Encode(Curve(1, Peak)), Encode(Curve(1, Peak)));
        AssertPixel(picture, 256, 0, 0, 0, 0);
        Assert.False(converter.Settling);
    }

    [Fact]
    public void The_peak_rises_within_a_tenth_of_a_second()
    {
        using var reference = new HdrToSdrConverter(_device, _context, Width, Height);
        byte[] settled = Convert(reference, Highlights(240), 240, At(0)); // the first picture takes its own peak

        using var converter = new HdrToSdrConverter(_device, _context, Width, Height);
        Convert(converter, Sdr(240), 240, At(0));
        Convert(converter, Sdr(240), 240, At(FrameSeconds));

        // An HDR video starts: for a frame or two highlights are still clipped and SDR white still bright.
        double time = 2 * FrameSeconds;
        byte[] first = Convert(converter, Highlights(240), 240, At(time));
        Assert.True(MaxDifference(first, settled) >= 5, $"the peak rose in one frame ({MaxDifference(first, settled)})");
        Assert.True(converter.Settling);

        byte[] picture = first;
        for (; time < 2 * FrameSeconds + 0.1; time += FrameSeconds)
        {
            picture = ConvertAgain(converter, 240, At(time + FrameSeconds));
        }

        Assert.True(MaxDifference(picture, settled) <= 2, $"after 0.1 s, still {MaxDifference(picture, settled)} levels off");
    }

    [Fact]
    public void The_peak_falls_over_a_second_or_so_and_then_sdr_content_is_exact_again()
    {
        using var clip = new HdrToSdrConverter(_device, _context, Width, Height, HdrHighlights.Clip);
        byte[] exact = Convert(clip, Sdr(240), 240, At(0));

        using var converter = new HdrToSdrConverter(_device, _context, Width, Height);
        Convert(converter, Highlights(240), 240, At(0));
        ConvertAgain(converter, 240, At(FrameSeconds));

        // The HDR video ends; the still SDR screen is converted again while the peak is settling.
        Load(converter, Sdr(240));
        double time = FrameSeconds;
        byte[] picture = [];
        int differenceAfterATenth = 0;
        int differenceAfterHalf = 0;
        while (time < 3)
        {
            time += FrameSeconds;
            picture = ConvertAgain(converter, 240, At(time));
            if (time < FrameSeconds + 0.1)
            {
                differenceAfterATenth = MaxDifference(picture, exact);
                Assert.True(converter.Settling);
            }
            else if (time < FrameSeconds + 0.5)
            {
                differenceAfterHalf = MaxDifference(picture, exact);
                Assert.True(converter.Settling);
            }
        }

        Assert.True(differenceAfterATenth >= 20, $"after 0.1 s, only {differenceAfterATenth} levels off");
        Assert.True(differenceAfterHalf >= 5, $"after 0.5 s, only {differenceAfterHalf} levels off");
        Assert.Equal(exact, picture);
        Assert.False(converter.Settling);
    }

    [Fact]
    public void A_picture_long_after_the_last_takes_its_own_peak()
    {
        using var clip = new HdrToSdrConverter(_device, _context, Width, Height, HdrHighlights.Clip);
        byte[] exact = Convert(clip, Sdr(240), 240, At(0));

        using var converter = new HdrToSdrConverter(_device, _context, Width, Height);
        Convert(converter, Highlights(240), 240, At(0));
        Assert.Equal(exact, Convert(converter, Sdr(240), 240, At(60)));
        Assert.False(converter.Settling);
    }

    [Theory]
    [InlineData("compress")]
    [InlineData("clip")]
    public void A_change_of_white_level_applies_to_the_image_already_loaded(string highlights)
    {
        using var converter = new HdrToSdrConverter(_device, _context, Width, Height, Parse(highlights));
        Convert(converter, Sdr(240), 240, At(0));

        // Brighter SDR white: the same light is now half as bright relative to white.
        byte[] picture = ConvertAgain(converter, 480, At(1));

        foreach (int level in new[] { 0, 30, 128, 200, 255 })
        {
            int expected = Encode(Decode(level) / 2);
            Assert.InRange(picture[level * 4 + 2], expected - 1, expected + 1);
        }
    }

    private static HdrHighlights Parse(string highlights) => Enum.Parse<HdrHighlights>(highlights, ignoreCase: true);

    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>The colour drawn at column <paramref name="level"/>: three different ramps, so a swapped channel shows.</summary>
    private static (int Red, int Green, int Blue) DrawnAt(int level) => (level, 255 - level, level * 7 % 256);

    /// <summary>The light of the colour drawn at column <paramref name="level"/>, in SDR whites.</summary>
    private static (double Red, double Green, double Blue) LightAt(int level) => (Decode(DrawnAt(level).Red), Decode(DrawnAt(level).Green), Decode(DrawnAt(level).Blue));

    /// <summary>
    /// SDR content only, nothing brighter than white: the 256 colours of <see cref="DrawnAt"/>, then
    /// a colour outside sRGB, one partly outside, white, red, black and grey.
    /// </summary>
    private static float[,,] Sdr(double whiteLevel) => Desktop(whiteLevel, (x, _) => x switch
    {
        < 256 => LightAt(x),
        256 => (-0.2, -0.1, -0.3),
        257 => (-0.05, 0.3, 0.2),
        258 => (1, 1, 1),
        259 => (1, 0, 0),
        260 => (0, 0, 0),
        _ => (0.5, 0.5, 0.5),
    });

    /// <summary>
    /// The picture clipping was first tested with: the colours of <see cref="DrawnAt"/>, then light
    /// twice as bright as SDR white, 1000 nits, a colour outside sRGB, red at SDR white, and a pink
    /// highlight.
    /// </summary>
    private static float[,,] Composed(double whiteLevel) => Desktop(whiteLevel, (x, _) => x switch
    {
        < 256 => LightAt(x),
        256 => (2, 2, 2),
        257 => (1000 / whiteLevel, 1000 / whiteLevel, 1000 / whiteLevel),
        258 => (-0.2, -0.1, -0.3),
        259 => (1, 0, 0),
        _ => (2, 0.5, 2),
    });

    /// <summary>HDR content: SDR content in the first row, then grey and orange rising from SDR white to <see cref="Peak"/>.</summary>
    private static float[,,] Highlights(double whiteLevel) => Desktop(whiteLevel, HighlightsAt);

    private static (double Red, double Green, double Blue) HighlightsAt(int x, int y) => y switch
    {
        0 => SdrAt(x),
        1 => (Ramp(x), Ramp(x), Ramp(x)),
        _ => (Ramp(x), Ramp(x) / 2, Ramp(x) / 4),
    };

    private static (double Red, double Green, double Blue) SdrAt(int x) => x switch
    {
        < 256 => LightAt(x),
        256 => (-0.2, -0.1, -0.3),
        257 => (-0.05, 0.3, 0.2),
        258 => (1, 1, 1),
        259 => (1, 0, 0),
        260 => (0, 0, 0),
        _ => (0.5, 0.5, 0.5),
    };

    /// <summary>The light of the highlights' rows at column <paramref name="x"/>: SDR white at the left, <see cref="Peak"/> at the right.</summary>
    private static double Ramp(int x) => 1 + (Peak - 1) * x / (Width - 1);

    /// <summary>The column of <see cref="Ramp"/> nearest <paramref name="light"/>.</summary>
    private static int RampColumn(double light) => (int)Math.Round((light - 1) / (Peak - 1) * (Width - 1));

    /// <summary>The tone curve, as the shader has it: light in SDR whites in, 0-1 out.</summary>
    private static double Curve(double light, double peak)
    {
        if (peak <= 1.004)
        {
            return Math.Min(light, 1);
        }

        double knee = Math.Clamp(1 - 0.25 * Math.Log2(peak), 0.5, 1);
        if (light <= knee)
        {
            return light;
        }

        if (light >= peak)
        {
            return 1;
        }

        double span = 1 - knee;
        double e = (light - knee) / span;
        double excess = (peak - knee) / span;
        return knee + span * e * (1 + e / (excess * excess)) / (1 + e);
    }

    /// <summary>
    /// The desktop as Windows composes it in HDR mode: light in SDR whites, scaled so that white is
    /// <paramref name="whiteLevel"/> nits, as scRGB (1.0 = 80 nits).
    /// </summary>
    private static float[,,] Desktop(double whiteLevel, Func<int, int, (double Red, double Green, double Blue)> lightAt)
    {
        double scale = whiteLevel / DisplayConfig.ScRgbWhiteNits;
        var pixels = new float[Height, Width, 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                (double red, double green, double blue) = lightAt(x, y);
                pixels[y, x, 0] = (float)(red * scale);
                pixels[y, x, 1] = (float)(green * scale);
                pixels[y, x, 2] = (float)(blue * scale);
                pixels[y, x, 3] = 1;
            }
        }

        return pixels;
    }

    private static double Decode(int level)
    {
        double value = level / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private static int Encode(double light)
    {
        light = Math.Clamp(light, 0, 1);
        return (int)Math.Round(255 * (light <= 0.0031308 ? light * 12.92 : 1.055 * Math.Pow(light, 1 / 2.4) - 0.055));
    }

    private static void AssertPixel(byte[] picture, int x, int y, int red, int green, int blue)
    {
        int offset = (y * Width + x) * 4;
        (int b, int g, int r, int a) = (picture[offset], picture[offset + 1], picture[offset + 2], picture[offset + 3]);
        string actual = $"pixel ({x}, {y}) is R{r} G{g} B{b} A{a}, expected R{red} G{green} B{blue}";

        // Within one level: 16-bit floats and rounding; a wrong curve or scale misses by far more.
        Assert.True(Math.Abs(r - red) <= 1 && Math.Abs(g - green) <= 1 && Math.Abs(b - blue) <= 1 && a == 255, actual);
    }

    /// <summary>The most any byte of one picture differs from the other's.</summary>
    private static int MaxDifference(byte[] one, byte[] other) => one.Zip(other).Max(pair => Math.Abs(pair.First - pair.Second));

    private byte[] Convert(HdrToSdrConverter converter, float[,,] desktop, double whiteLevel, TimeSpan time)
    {
        Load(converter, desktop);
        return ConvertAgain(converter, whiteLevel, time);
    }

    private void Load(HdrToSdrConverter converter, float[,,] desktop)
    {
        ID3D11Texture2D* texture = CreateDesktopTexture(desktop);
        try
        {
            converter.Load(texture);
        }
        finally
        {
            Com.Release(ref texture);
        }
    }

    /// <summary>Converts the image loaded last and reads the picture back, which waits for the GPU, so that <see cref="HdrToSdrConverter.Settling"/> has its answer.</summary>
    private byte[] ConvertAgain(HdrToSdrConverter converter, double whiteLevel, TimeSpan time)
    {
        converter.Convert(whiteLevel, time);
        return ReadPicture(converter.Picture);
    }

    private ID3D11Texture2D* CreateDesktopTexture(float[,,] pixels)
    {
        ushort[] halves = new ushort[Height * Width * 4];
        int i = 0;
        foreach (float value in pixels)
        {
            halves[i++] = BitConverter.HalfToUInt16Bits((Half)value);
        }

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = Width,
            Height = Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R16G16B16A16_FLOAT,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };

        fixed (ushort* data = halves)
        {
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data, SysMemPitch = Width * 8 };
            ID3D11Texture2D* texture = null;
            Assert.True(_device->CreateTexture2D(&desc, &initial, &texture).SUCCEEDED);
            return texture;
        }
    }

    /// <summary>Reads the converter's output back as BGRA bytes, Width * 4 per row.</summary>
    private byte[] ReadPicture(ID3D11Texture2D* picture)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = Width,
            Height = Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        ID3D11Texture2D* staging = null;
        Assert.True(_device->CreateTexture2D(&desc, null, &staging).SUCCEEDED);

        try
        {
            _context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)picture);
            D3D11_MAPPED_SUBRESOURCE mapped = default;
            Assert.True(_context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped).SUCCEEDED);
            try
            {
                byte[] bytes = new byte[Width * Height * 4];
                for (int y = 0; y < Height; y++)
                {
                    new ReadOnlySpan<byte>((byte*)mapped.pData + y * mapped.RowPitch, Width * 4).CopyTo(bytes.AsSpan(y * Width * 4));
                }

                return bytes;
            }
            finally
            {
                _context->Unmap((ID3D11Resource*)staging, 0);
            }
        }
        finally
        {
            Com.Release(ref staging);
        }
    }
}
