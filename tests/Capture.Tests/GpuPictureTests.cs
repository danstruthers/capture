using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>
/// The GPU path's pictures, byte for byte against the CPU's: the screens put together
/// (<see cref="GpuComposer"/>), the pointer drawn over them, and the privacy painted over them
/// (<see cref="GpuPrivacyPainter"/>) for the same inputs as <see cref="StreamPrivacy"/>'s copies.
/// No tolerance anywhere: every step on both sides only copies bytes the CPU drew, or swaps
/// channels (exact for 8-bit values). They run on WARP, so they need no graphics adapter.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class GpuPictureTests : IDisposable
{
    // Two screens of different heights, with a gap between them, as a desktop stream shows them.
    private static readonly DisplayInfo Left = new(0, @"\.\DISPLAY1", 0, 0, 300, 200, true);
    private static readonly DisplayInfo Right = new(1, @"\.\DISPLAY2", 310, 20, 220, 150, false);

    private readonly MediaClock _clock = new();
    private readonly GpuDevice _device = TestGpu.Warp();

    public void Dispose() => _device.Dispose();

    [FactNeeding(Needs.MediaFoundation)]
    public void Blank_boxes_painted_on_the_GPU_are_byte_for_byte_the_CPUs()
    {
        var privacy = new Privacy(_clock);
        using var screen = new FakeScreen(CaptureArea.ForDesktop([Left, Right]));
        using var stream = new StreamPrivacy(screen, null, privacy);
        using var painter = new GpuPrivacyPainter(_device, screen.Width, screen.Height);
        Fill(screen, seed: 1);

        privacy.Add(new DesktopRect(10, 10, 120, 60), RedactionKind.Pci);                                       // black, with its text
        privacy.Add(new DesktopRect(250, 100, 150, 90), RedactionKind.Display, RedactionLook.Parse("white"));  // over both screens
        privacy.Add(new DesktopRect(280, 130, 40, 30), RedactionKind.Display, RedactionLook.Parse("gray"));    // over the white one
        privacy.Add(new DesktopRect(500, 160, 100, 100), RedactionKind.Sensitive);                              // past the picture's corner
        privacy.Add(new DesktopRect(0, 195, 5, 5), RedactionKind.Display);                                      // too small for text
        AssertSame(stream, screen, painter, "redactions of every colour");

        // A screen paused on its own is covered by a black PAUSED box, over the redactions on it.
        privacy.PauseScreen(2, PauseReason.Pci);
        AssertSame(stream, screen, painter, "a screen paused on its own");

        privacy.SetFixed([(new DesktopRect(0, 0, 530, 12), RedactionLook.Parse("gray"))]);
        AssertSame(stream, screen, painter, "a redaction from the options");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_windows_boxes_follow_it_on_the_GPU_as_on_the_CPU()
    {
        var privacy = new Privacy(_clock);
        using var screen = new FakeScreen(CaptureArea.ForScreen(Left));
        using var stream = new StreamPrivacy(screen, null, privacy);
        using var painter = new GpuPrivacyPainter(_device, screen.Width, screen.Height);
        privacy.Add(new DesktopRect(120, 60, 80, 40), RedactionKind.Pci);
        privacy.Add(new DesktopRect(150, 90, 60, 70), RedactionKind.Display, RedactionLook.Parse("white"));

        // The window moves, and is shown at its own size or scaled down to fit the stream's fixed
        // size, picture after picture.
        DesktopRect[] windows = [new(100, 50, 300, 200), new(130, 40, 300, 200), new(60, 20, 450, 300), new(140, 70, 150, 90), new(400, 400, 100, 100)];
        int seed = 10;
        foreach (DesktopRect window in windows)
        {
            screen.View = DesktopView.FitWithin(window, screen.Width, screen.Height);
            Fill(screen, seed++);
            AssertSame(stream, screen, painter, $"the window at {window}");
        }

        screen.View = null; // no window: no boxes
        AssertSame(stream, screen, painter, "no window");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_camera_inset_painted_on_the_GPU_is_byte_for_byte_the_CPUs()
    {
        var privacy = new Privacy(_clock);
        var inset = new CameraInset(new InsetPlacement(InsetCorner.BottomRight, 30));
        using var screen = new FakeScreen(CaptureArea.ForScreen(Left));
        using var stream = new StreamPrivacy(screen, null, privacy, inset);
        using var painter = new GpuPrivacyPainter(_device, screen.Width, screen.Height);
        Fill(screen, seed: 3);
        privacy.Add(new DesktopRect(150, 100, 150, 100), RedactionKind.Pci); // under the inset

        ShowCamera(inset, 160, 90, seed: 4);
        AssertSame(stream, screen, painter, "the inset over a redaction");

        ShowCamera(inset, 160, 90, seed: 5); // a new picture from the camera, the same size
        AssertSame(stream, screen, painter, "the camera's next picture");

        ShowCamera(inset, 120, 120, seed: 6); // another shape: another place
        AssertSame(stream, screen, painter, "the camera in another shape");

        inset.Hide();
        AssertSame(stream, screen, painter, "no camera");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Pictures_with_a_blur_or_the_PAUSED_card_are_not_painted_on_the_GPU()
    {
        var pauses = new PauseTimeline(_clock);
        var privacy = new Privacy(_clock);
        using var screen = new FakeScreen(CaptureArea.ForScreen(Left));
        using var stream = new StreamPrivacy(screen, pauses, privacy);
        using var painter = new GpuPrivacyPainter(_device, screen.Width, screen.Height);
        ID3D11Texture2D* picture = TestGpu.Upload(_device, TestGpu.Noise(screen.Width, screen.Height, 7), screen.Width, screen.Height);
        try
        {
            privacy.Add(new DesktopRect(10, 10, 100, 100), RedactionKind.Pci, RedactionLook.Parse("blur"));
            stream.Decide(_clock.Now, out _);
            PrivacyPaint blurred = stream.PaintFor();
            Assert.False(GpuPathRules.TakesGpuPath(GpuPath.On, encoderTakesSurfaces: true, failed: false, pictureOnGpu: true, blurred));
            Assert.Throws<InvalidOperationException>(() => Paint(painter, picture, blurred, stream));

            pauses.Begin(PauseReason.Pci);
            stream.Decide(_clock.Now, out _);
            PrivacyPaint card = stream.PaintFor();
            Assert.False(GpuPathRules.TakesGpuPath(GpuPath.On, encoderTakesSurfaces: true, failed: false, pictureOnGpu: true, card));
            Assert.Throws<InvalidOperationException>(() => Paint(painter, picture, card, stream));
        }
        finally
        {
            Com.Release(picture);
        }
    }

    [Fact]
    public void Screens_put_together_on_the_GPU_are_byte_for_byte_as_in_memory()
    {
        // An SDR screen's image (B8G8R8A8), and an HDR screen's converted one (R8G8B8A8 holding BGRA bytes).
        const int width = 530;
        const int height = 200;
        byte[] sdr = TestGpu.Noise(300, 200, 11);
        byte[] hdr = TestGpu.Noise(220, 150, 12);
        ID3D11Texture2D* sdrImage = TestGpu.Upload(_device, sdr, 300, 200);
        ID3D11Texture2D* hdrImage = TestGpu.Upload(_device, hdr, 220, 150, DXGI_FORMAT_R8G8B8A8_UNORM);
        try
        {
            using var composer = new GpuComposer(_device, width, height);
            using (_device.Lock())
            {
                composer.Copy(new GpuImage(_device, sdrImage, bgraInRgba: false), new DesktopRect(0, 0, 300, 200), 0, 0);

                // Only part of the HDR screen, as for a region that begins inside it.
                composer.Copy(new GpuImage(_device, hdrImage, bgraInRgba: true), new DesktopRect(20, 10, 200, 140), 330, 30);
            }

            byte[] expected = new byte[width * height * 4]; // zeros where no screen is, as the bitmap in memory starts out
            Place(sdr, 300, new DesktopRect(0, 0, 300, 200), expected, width, 0, 0);
            Place(hdr, 220, new DesktopRect(20, 10, 200, 140), expected, width, 330, 30);
            byte[] actual = TestGpu.Read(_device, composer.Picture);
            Assert.True(TestGpu.FirstDifference(expected, actual, width) is null, TestGpu.FirstDifference(expected, actual, width));

            // And read back into memory as the CPU path reads it.
            byte[] read = new byte[width * height * 4];
            fixed (byte* destination = read)
            {
                using (_device.Lock())
                {
                    composer.Read(new DesktopRect(0, 0, width, height), destination, width * 4);
                }
            }

            Assert.Equal(expected, read);
        }
        finally
        {
            Com.Release(hdrImage);
            Com.Release(sdrImage);
        }
    }

    [Fact]
    public void The_pointer_drawn_on_the_GPU_is_byte_for_byte_as_drawn_in_memory()
    {
        const int width = 530;
        const int height = 200;
        DesktopRect[] screens = [new(0, 0, 300, 200), new(310, 20, 220, 150)]; // a gap between and below them
        byte[] picture = TestGpu.Noise(width, height, 13);
        char*[] shapes = [IDC.IDC_ARROW, IDC.IDC_IBEAM, IDC.IDC_HAND, IDC.IDC_WAIT, IDC.IDC_SIZEALL];
        (int X, int Y)[] places = [(100, 100), (290, 60), (-5, -7), (515, 160), (305, 180), (-40, -40)];
        using var patch = new GdiPatch();
        using var composer = new GpuComposer(_device, width, height);
        ID3D11Texture2D* image = TestGpu.Upload(_device, picture, width, height);
        try
        {
            foreach (char* shape in shapes)
            {
                var cursor = (HCURSOR)LoadCursorW(HINSTANCE.NULL, shape);
                Assert.True(ScreenCapturer.DescribeCursor(cursor, out _, out _, out int cursorWidth, out int cursorHeight));
                foreach ((int x, int y) in places)
                {
                    using (_device.Lock())
                    {
                        composer.Copy(new GpuImage(_device, image, bgraInRgba: false), new DesktopRect(0, 0, width, height), 0, 0);
                        ScreenCapturer.DrawIcon(composer, patch, cursor, new DesktopRect(x, y, cursorWidth, cursorHeight), screens);
                    }

                    byte[] expected = DrawnInMemory(picture, width, height, screens, cursor, x, y);
                    // In the gap below the screens, or off the picture, nothing shows; anywhere else it does.
                    bool hidden = (x, y) is (305, 180) or (-40, -40);
                    Assert.True(hidden == expected.AsSpan().SequenceEqual(picture), $"pointer {(nint)shape} at ({x}, {y}): drawn {!hidden}, expected otherwise");
                    byte[] actual = TestGpu.Read(_device, composer.Picture);
                    Assert.True(TestGpu.FirstDifference(expected, actual, width) is null, $"pointer {(nint)shape} at ({x}, {y}): {TestGpu.FirstDifference(expected, actual, width)}");
                }
            }
        }
        finally
        {
            Com.Release(image);
        }
    }

    /// <summary>The picture with the pointer drawn over it as <see cref="ScreenCapturer"/> draws it in memory: a DIB the picture's size, clipped to the screens.</summary>
    private static byte[] DrawnInMemory(byte[] picture, int width, int height, DesktopRect[] screens, HCURSOR cursor, int x, int y)
    {
        using var whole = new GdiPatch();
        byte* bits = whole.Prepare(width, height, screens);
        Assert.Equal(width * 4, whole.Stride);
        picture.AsSpan().CopyTo(new Span<byte>(bits, picture.Length));
        DrawIconEx(whole.Dc, x, y, (HICON)cursor, 0, 0, 0, HBRUSH.NULL, DI.DI_NORMAL);
        GdiFlush();
        return new ReadOnlySpan<byte>(bits, picture.Length).ToArray();
    }

    private static void Place(byte[] source, int sourceWidth, DesktopRect part, byte[] destination, int destinationWidth, int x, int y)
    {
        for (int row = 0; row < part.Height; row++)
        {
            source.AsSpan(((part.Top + row) * sourceWidth + part.Left) * 4, part.Width * 4).CopyTo(destination.AsSpan(((y + row) * destinationWidth + x) * 4));
        }
    }

    private static void Fill(FakeScreen screen, int seed) =>
        TestGpu.Noise(screen.Width, screen.Height, seed).CopyTo(new Span<byte>((void*)screen.Pixels, screen.SizeInBytes));

    private static void ShowCamera(CameraInset inset, int width, int height, int seed)
    {
        fixed (byte* pixels = TestGpu.Noise(width, height, seed))
        {
            inset.Show((IntPtr)pixels, width, height);
        }
    }

    private ID3D11Texture2D* Paint(GpuPrivacyPainter painter, ID3D11Texture2D* picture, PrivacyPaint paint, StreamPrivacy stream)
    {
        using (_device.Lock())
        {
            return painter.Paint(picture, paint, stream.Mask, stream.Inset);
        }
    }

    /// <summary>The stream's copy of the picture as the CPU paints it, and as the GPU paints it, are the same bytes.</summary>
    private void AssertSame(StreamPrivacy stream, FakeScreen screen, GpuPrivacyPainter painter, string what)
    {
        stream.Decide(_clock.Now, out _);
        PrivacyPaint paint = stream.PaintFor();
        Assert.True(GpuPathRules.AllPaintedOnGpu(paint), $"{what}: {paint} is not all painted on the GPU");

        IMFSample* copy = stream.Copy(_clock.Now, 1);
        byte[] cpu;
        try
        {
            cpu = TestGpu.Bytes(copy);
        }
        finally
        {
            Com.Release(copy);
        }

        byte[] source = new ReadOnlySpan<byte>((void*)screen.Pixels, screen.SizeInBytes).ToArray();
        ID3D11Texture2D* picture = TestGpu.Upload(_device, source, screen.Width, screen.Height);
        try
        {
            byte[] gpu = TestGpu.Read(_device, Paint(painter, picture, paint, stream));
            Assert.True(TestGpu.FirstDifference(cpu, gpu, screen.Width) is null, $"{what}: {TestGpu.FirstDifference(cpu, gpu, screen.Width)}");
            Assert.True(paint == PrivacyPaint.None || !cpu.AsSpan().SequenceEqual(source), $"{what}: nothing was painted");
        }
        finally
        {
            Com.Release(picture);
        }
    }
}
