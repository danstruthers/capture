using System.Runtime.InteropServices;
using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>
/// A screen for the GPU path's pipeline tests (<see cref="IGpuScreenSource"/>): the test frames'
/// picture (<see cref="TestFrames"/>, its block moving with each capture), in memory, and on the GPU
/// as well whenever the pipeline asks for it there, as <see cref="ScreenCapturer"/> puts it together.
/// A test can stand the picture still, and replace the device, as when the one it was on is lost.
/// </summary>
internal sealed unsafe class FakeGpuScreen : IGpuScreenSource
{
    private readonly byte* _pixels;
    private ID3D11Texture2D* _texture;
    private GpuDevice? _textureDevice;
    private int _captures;
    private int _gpuCaptures;
    private bool _onGpu;

    public FakeGpuScreen(GpuDevice device, DisplayInfo screen)
    {
        Device = device;
        Area = CaptureArea.ForScreen(screen);
        _pixels = (byte*)NativeMemory.AllocZeroed((nuint)SizeInBytes);
    }

    public CaptureArea Area { get; }

    public DesktopView? View => DesktopView.OneToOne(Area.Rect);

    public DesktopRect? Limit { get; set; }

    public string Id => Area.Id;

    public int Number => Area.Number;

    public SourceKind Kind => Area.Kind;

    public string Name => Area.Name;

    public int Width => Area.Width;

    public int Height => Area.Height;

    public IntPtr Pixels => (IntPtr)_pixels;

    public int SizeInBytes => Width * Height * 4;

    public string Method => "fake, on the GPU";

    public bool HasPicture => true;

    public string? Problem => null;

    public bool Changed { get; private set; } = true;

    /// <summary>The device it puts pictures on; a test replaces it as if the one before was lost.</summary>
    public GpuDevice? Device { get; set; }

    public bool ComposeOnGpu { get; set; }

    public GpuImage? GpuPicture => _onGpu ? new GpuImage(_textureDevice!, _texture, bgraInRgba: false) : null;

    /// <summary>When true the picture stands still: captures leave it as it is and say so.</summary>
    public bool Still { get; set; }

    /// <summary>Captures that put the picture on the GPU.</summary>
    public int GpuCaptures => Volatile.Read(ref _gpuCaptures);

    public bool Capture(out string? problem)
    {
        problem = null;
        Changed = !Still || _captures == 0;
        if (Changed)
        {
            IMFSample* frame = TestFrames.Create(Interlocked.Increment(ref _captures));
            Mf.Read(frame, (data, length) =>
            {
                Buffer.MemoryCopy(data, _pixels, SizeInBytes, length);
                return 0;
            });
            Com.Release(frame);
        }

        // On the GPU too when asked: a texture the picture's size on the device, as ScreenCapturer puts it together.
        _onGpu = false;
        if (ComposeOnGpu && Device is { } device)
        {
            if (_textureDevice != device)
            {
                Com.Release(ref _texture);
                _texture = TestGpu.Upload(device, new byte[SizeInBytes], Width, Height);
                _textureDevice = device;
            }

            using (device.Lock())
            {
                device.Context->UpdateSubresource((ID3D11Resource*)_texture, 0, null, _pixels, (uint)Width * 4, 0);
            }

            _onGpu = true;
            Interlocked.Increment(ref _gpuCaptures);
        }

        return true;
    }

    public void SetActive(bool active)
    {
    }

    public void Dispose()
    {
        Com.Release(ref _texture);
        NativeMemory.Free(_pixels);
    }
}
