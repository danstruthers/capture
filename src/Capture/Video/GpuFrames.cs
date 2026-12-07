using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// One screen stream's GPU path to its H.264 encoder (--gpu-path): from the picture its source put
/// together on the GPU, the privacy painted over a copy (<see cref="GpuPrivacyPainter"/>), converted
/// to NV12 (<see cref="GpuNv12Converter"/>) into a texture of its own (<see cref="SurfacePool"/>), in
/// a sample for the encoder (<see cref="Picture"/>). For an encoder that takes surfaces only, it also
/// puts the CPU path's NV12 pictures into such textures (<see cref="Upload"/>), so that it is handed
/// surfaces from its own device, whichever path a picture took.
/// <para>
/// Every failure throws: the pipeline then sends the stream's pictures down the CPU path for good.
/// Threads: <see cref="Picture"/> from the capture thread, <see cref="Upload"/> from the H.264 thread,
/// <see cref="Require"/> from either.
/// </para>
/// </summary>
internal sealed unsafe class GpuFrames : IDisposable
{
    private readonly GpuDevice _device;
    private readonly GpuPrivacyPainter _painter;
    private readonly GpuNv12Converter _converter;
    private readonly SurfacePool _pool;

    /// <param name="sourceWidth">The width of the source's pictures.</param>
    /// <param name="videoWidth">The width of the video, which the pictures are scaled to when it differs.</param>
    /// <param name="bt709">BT.709 colours rather than BT.601, as the encoder is told.</param>
    public GpuFrames(GpuDevice device, int sourceWidth, int sourceHeight, int videoWidth, int videoHeight, bool bt709)
    {
        _device = device;
        _painter = new GpuPrivacyPainter(device, sourceWidth, sourceHeight);
        _pool = new SurfacePool(device, videoWidth, videoHeight);
        try
        {
            using (device.Lock())
            {
                _converter = new GpuNv12Converter(device, sourceWidth, sourceHeight, videoWidth, videoHeight, bt709);
            }
        }
        catch
        {
            _pool.Dispose();
            _painter.Dispose();
            throw;
        }
    }

    /// <summary>The device it works on.</summary>
    public GpuDevice Device => _device;

    /// <summary>The textures it hands the encoder, for tests.</summary>
    internal SurfacePool Pool => _pool;

    /// <summary>For tests: runs before each picture is painted and converted, to make the GPU path fail as a lost device would.</summary>
    internal Action? BeforePicture { get; set; }

    /// <summary>
    /// A sample for the encoder with <paramref name="picture"/> (B8G8R8A8, the source's size) as it
    /// is to be sent: <paramref name="paint"/> painted over it, as NV12 of the video's size. Null when
    /// every texture is still held (the encoder is behind): the picture is dropped. The caller owns
    /// the sample. Throws if the GPU fails.
    /// </summary>
    /// <param name="paint">What the picture needs painted (<see cref="StreamPrivacy.PaintFor"/>); all of it has to be painted on the GPU (<see cref="GpuPathRules.AllPaintedOnGpu"/>).</param>
    /// <param name="mask">The stream's boxes, placed for this picture.</param>
    /// <param name="inset">The stream's camera inset.</param>
    public IMFSample* Picture(ID3D11Texture2D* picture, PrivacyPaint paint, RedactionMask? mask, InsetPainter? inset, long time, long duration)
    {
        using (_device.Lock())
        {
            BeforePicture?.Invoke();
            ID3D11Texture2D* painted = _painter.Paint(picture, paint, mask, inset);
            IMFSample* sample = _pool.Take(time, duration, out ID3D11Texture2D* surface);
            if (sample is null)
            {
                return null;
            }

            try
            {
                _converter.Convert(painted, surface);
                if (_device.IsLost)
                {
                    throw new InvalidOperationException("the graphics device was lost");
                }

                return sample;
            }
            catch
            {
                Com.Release(sample);
                throw;
            }
        }
    }

    /// <summary>
    /// A sample with a copy of <paramref name="nv12"/> (NV12 in memory, the video's size; the
    /// caller keeps it) in one of the textures, with its time and duration; null when every texture
    /// is still held. The caller owns the sample. Throws if the GPU fails.
    /// </summary>
    public IMFSample* Upload(IMFSample* nv12)
    {
        long time = 0;
        long duration = 0;
        nv12->GetSampleTime(&time);
        nv12->GetSampleDuration(&duration);
        IMFSample* sample = _pool.Take(time, duration, out _);
        if (sample is null)
        {
            return null;
        }

        try
        {
            Mf.Read(nv12, (data, length) =>
            {
                Mf.CopyInto(sample, data, length);
                return 0;
            });
            return sample;
        }
        catch
        {
            Com.Release(sample);
            throw;
        }
    }

    /// <summary>Makes the textures from now on also bound as the encoder asks (<see cref="H264Encoder.SurfaceBindFlags"/>).</summary>
    public void Require(uint bindFlags)
    {
        if (bindFlags == 0)
        {
            return;
        }

        int before = _pool.Count;
        _pool.Require(bindFlags);
        if (_pool.Count != before)
        {
            using (_device.Lock())
            {
                _converter.ForgetOutputs();
            }
        }
    }

    /// <summary>Releases the textures, the video processor and the painted copy; any texture a sample still holds lives until that is released.</summary>
    public void Dispose()
    {
        _converter.Dispose();
        _pool.Dispose();
        _painter.Dispose();
    }
}
