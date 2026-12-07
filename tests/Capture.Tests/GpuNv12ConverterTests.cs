using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit.Abstractions;

namespace Capture.Tests;

/// <summary>
/// The GPU path's NV12 (<see cref="GpuNv12Converter"/>, the Direct3D 11 video processor) against
/// the CPU path's (<see cref="VideoConverter.ToNv12"/>, the Media Foundation video processor in
/// software) for the same pictures. The two do their arithmetic differently, so they are not
/// expected to be identical: at the same size they may differ by one level (rounding), and scaled,
/// by what their filters differ by (see the tolerances below). They need a GPU's video processor.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class GpuNv12ConverterTests(ITestOutputHelper output) : IDisposable
{
    private readonly GpuDevice _device = TestGpu.Hardware();

    public void Dispose() => _device.Dispose();

    [TheoryNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    [InlineData(640, 360, false)]
    [InlineData(1280, 720, true)]
    [InlineData(1366, 768, true)] // a width that is no multiple of 16
    public void At_the_same_size_the_GPUs_NV12_is_the_CPUs_within_one_level(int width, int height, bool bt709)
    {
        foreach ((string name, byte[] picture) in Pictures(width, height))
        {
            Difference difference = Compare(picture, width, height, width, height, bt709);
            output.WriteLine($"{width}x{height} {(bt709 ? "BT.709" : "BT.601")} {name}: {difference}");

            // Rounding apart, the same arithmetic: no sample more than one level off, and few that are.
            Assert.True(difference.MaxLuma <= 1 && difference.MaxChroma <= 1, $"{name}: {difference}");
            Assert.True(difference.MeanLuma < 0.5 && difference.MeanChroma < 0.5, $"{name}: {difference}");
        }
    }

    [TheoryNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    [InlineData(1920, 1080, 1280, 720, true)]
    [InlineData(1280, 720, 640, 360, false)]
    [InlineData(2560, 1440, 1920, 1080, true)]
    public void Scaled_the_GPUs_NV12_is_as_good_as_the_CPUs(int width, int height, int videoWidth, int videoHeight, bool bt709)
    {
        // Smooth content comes out the same, within two levels.
        byte[] gradients = Pictures(width, height).Single(picture => picture.Name == "gradients").Bytes;
        Difference smooth = Compare(gradients, width, height, videoWidth, videoHeight, bt709);
        output.WriteLine($"{width}x{height} -> {videoWidth}x{videoHeight} gradients: {smooth}");
        Assert.True(smooth.MaxLuma <= 2 && smooth.MaxChroma <= 2 && smooth.MeanLuma < 0.5 && smooth.MeanChroma < 0.5, $"gradients: {smooth}");

        // Sharp one-pixel lines are where the two scalers' filters differ (by ten levels on average
        // on the development PC): neither is the CPU's copy, so each is held against the exact
        // average of the pixels each sample covers. The GPU's may be no worse than the CPU's.
        byte[] screen = Pictures(width, height).Single(picture => picture.Name == "screen").Bytes;
        (byte[] cpu, byte[] gpu) = Convert(screen, width, height, videoWidth, videoHeight, bt709);
        double[] exact = AreaAverageLuma(screen, width, height, videoWidth, videoHeight, bt709);
        double cpuError = MeanError(cpu, exact);
        double gpuError = MeanError(gpu, exact);
        output.WriteLine($"{width}x{height} -> {videoWidth}x{videoHeight} screen: {Measure(cpu, gpu, videoWidth * videoHeight)}; luma off the exact average by {cpuError:0.00} levels on the CPU, {gpuError:0.00} on the GPU");
        Assert.True(gpuError <= cpuError + 2, $"the GPU's scaling is {gpuError:0.00} levels off the exact average, the CPU's {cpuError:0.00}");
    }

    /// <summary>The luma (limited range) of each sample of a picture scaled to the video's size, as the exact average of the pixels it covers.</summary>
    private static double[] AreaAverageLuma(byte[] picture, int width, int height, int videoWidth, int videoHeight, bool bt709)
    {
        (double kr, double kb) = bt709 ? (0.2126, 0.0722) : (0.299, 0.114);
        double[] luma = new double[width * height];
        for (int i = 0; i < luma.Length; i++)
        {
            luma[i] = 16 + ((kr * picture[(i * 4) + 2]) + ((1 - kr - kb) * picture[(i * 4) + 1]) + (kb * picture[i * 4])) * 219 / 255;
        }

        double[] scaled = new double[videoWidth * videoHeight];
        for (int sy = 0; sy < videoHeight; sy++)
        {
            double top = sy * (double)height / videoHeight;
            double bottom = (sy + 1) * (double)height / videoHeight;
            for (int sx = 0; sx < videoWidth; sx++)
            {
                double left = sx * (double)width / videoWidth;
                double right = (sx + 1) * (double)width / videoWidth;
                double sum = 0;
                double area = 0;
                for (int y = (int)top; y < Math.Ceiling(bottom); y++)
                {
                    double rows = Math.Min(y + 1, bottom) - Math.Max(y, top);
                    for (int x = (int)left; x < Math.Ceiling(right); x++)
                    {
                        double share = rows * (Math.Min(x + 1, right) - Math.Max(x, left));
                        sum += luma[(y * width) + x] * share;
                        area += share;
                    }
                }

                scaled[(sy * videoWidth) + sx] = sum / area;
            }
        }

        return scaled;
    }

    private static double MeanError(byte[] nv12, double[] exactLuma)
    {
        double sum = 0;
        for (int i = 0; i < exactLuma.Length; i++)
        {
            sum += Math.Abs(nv12[i] - exactLuma[i]);
        }

        return sum / exactLuma.Length;
    }

    /// <summary>Pictures of the kinds a screen shows, each four bytes a pixel.</summary>
    private static IEnumerable<(string Name, byte[] Bytes)> Pictures(int width, int height)
    {
        yield return ("noise", TestGpu.Noise(width, height, 21));

        byte[] gradients = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int at = (y * width + x) * 4;
                gradients[at] = (byte)(x * 255 / width);
                gradients[at + 1] = (byte)(y * 255 / height);
                gradients[at + 2] = (byte)((x + y) * 255 / (width + height));
                gradients[at + 3] = 0xFF;
            }
        }

        yield return ("gradients", gradients);

        // Coloured blocks with one-pixel lines and dots across them, like text and window edges.
        byte[] screen = new byte[width * height * 4];
        (byte B, byte G, byte R)[] colours = [(0xFF, 0xFF, 0xFF), (0x00, 0x00, 0x00), (0x20, 0x60, 0xE0), (0xD0, 0x80, 0x10), (0x30, 0xC0, 0x30), (0xF0, 0xF0, 0xF0)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (byte b, byte g, byte r) = colours[(x / 97 + y / 61) % colours.Length];
                if (y % 13 == 0 || (x % 7 == 0 && y % 3 == 0))
                {
                    (b, g, r) = ((byte)(255 - b), (byte)(255 - g), (byte)(255 - r));
                }

                int at = (y * width + x) * 4;
                (screen[at], screen[at + 1], screen[at + 2], screen[at + 3]) = (b, g, r, 0xFF);
            }
        }

        yield return ("screen", screen);
    }

    private Difference Compare(byte[] picture, int width, int height, int videoWidth, int videoHeight, bool bt709)
    {
        (byte[] cpu, byte[] gpu) = Convert(picture, width, height, videoWidth, videoHeight, bt709);
        return Measure(cpu, gpu, videoWidth * videoHeight);
    }

    private static Difference Measure(byte[] cpu, byte[] gpu, int luma) =>
        new(Max(cpu, gpu, 0, luma), Max(cpu, gpu, luma, luma / 2), Mean(cpu, gpu, 0, luma), Mean(cpu, gpu, luma, luma / 2));

    /// <summary>The picture as NV12 of the video's size, converted on the CPU and on the GPU.</summary>
    private (byte[] Cpu, byte[] Gpu) Convert(byte[] picture, int width, int height, int videoWidth, int videoHeight, bool bt709)
    {
        byte[] cpu;
        using (VideoConverter converter = VideoConverter.ToNv12(width, height, videoWidth, videoHeight, bt709))
        {
            IMFSample* input = Mf.CreateSample(picture, 0, 1);
            IMFSample* converted = converter.Convert(input, 0, 1);
            cpu = TestGpu.Bytes(converted);
            Com.Release(converted);
            Com.Release(input);
        }

        byte[] gpu;
        using (var pool = new SurfacePool(_device, videoWidth, videoHeight))
        using (var converter = new GpuNv12Converter(_device, width, height, videoWidth, videoHeight, bt709))
        {
            ID3D11Texture2D* input = TestGpu.Upload(_device, picture, width, height);
            IMFSample* sample = pool.Take(0, 1, out ID3D11Texture2D* surface);
            using (_device.Lock())
            {
                converter.Convert(input, surface);
            }

            gpu = TestGpu.Read(_device, surface);
            Com.Release(sample);
            Com.Release(input);
        }

        return (cpu, gpu);
    }

    private static int Max(byte[] a, byte[] b, int start, int count)
    {
        int max = 0;
        for (int i = start; i < start + count; i++)
        {
            max = Math.Max(max, Math.Abs(a[i] - b[i]));
        }

        return max;
    }

    private static double Mean(byte[] a, byte[] b, int start, int count)
    {
        long sum = 0;
        for (int i = start; i < start + count; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }

        return sum / (double)count;
    }

    /// <summary>How far apart two NV12 pictures are: the largest and the average difference of a sample, in the luma plane and the chroma plane.</summary>
    private readonly record struct Difference(int MaxLuma, int MaxChroma, double MeanLuma, double MeanChroma)
    {
        public override string ToString() => $"luma at most {MaxLuma} off ({MeanLuma:0.000} on average), chroma at most {MaxChroma} off ({MeanChroma:0.000} on average)";
    }
}
