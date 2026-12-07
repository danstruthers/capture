using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Video;

/// <summary>
/// Converts a stream's B8G8R8A8 picture to NV12 for its H.264 encoder on the GPU, with the
/// Direct3D 11 video processor: the GPU path's counterpart of <see cref="VideoConverter.ToNv12"/>,
/// set up the same way: full-range RGB in, limited-range (16-235) BT.709 or BT.601 out, scaled to
/// the video's size when it differs, progressive, one picture out for each in, and nothing the
/// driver would add of its own (auto processing off). The two do their arithmetic differently, so
/// their NV12 can differ by a level here and there (docs/architecture.md says by how much).
/// <para>Threads: the capture thread, inside the device's lock (<see cref="GpuDevice.Lock"/>).</para>
/// </summary>
internal sealed unsafe class GpuNv12Converter : IDisposable
{
    private readonly GpuDevice _device;
    private readonly Dictionary<nint, nint> _inputViews = [];  // by texture
    private readonly Dictionary<nint, nint> _outputViews = []; // by texture
    private ID3D11VideoDevice* _video;
    private ID3D11VideoContext* _videoContext;
    private ID3D11VideoProcessorEnumerator* _enumerator;
    private ID3D11VideoProcessor* _processor;

    /// <param name="bt709">BT.709 colours rather than BT.601; it has to match what the encoder is told (<see cref="H264EncoderConfig.Bt709"/>).</param>
    public GpuNv12Converter(GpuDevice device, int inputWidth, int inputHeight, int outputWidth, int outputHeight, bool bt709)
    {
        _device = device;
        try
        {
            _video = Com.QueryInterface<ID3D11VideoDevice>((IUnknown*)device.Device);
            _videoContext = Com.QueryInterface<ID3D11VideoContext>((IUnknown*)device.Context);
            if (_video is null || _videoContext is null)
            {
                throw new InvalidOperationException("the graphics device has no video processor");
            }

            var content = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
            {
                InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
                InputWidth = (uint)inputWidth,
                InputHeight = (uint)inputHeight,
                OutputWidth = (uint)outputWidth,
                OutputHeight = (uint)outputHeight,
                Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_OPTIMAL_QUALITY,
            };
            ID3D11VideoProcessorEnumerator* enumerator = null;
            HResults.Check(_video->CreateVideoProcessorEnumerator(&content, &enumerator), "set up the video processor");
            _enumerator = enumerator;

            uint input = 0;
            uint output = 0;
            if (_enumerator->CheckVideoProcessorFormat(DXGI_FORMAT_B8G8R8A8_UNORM, &input).FAILED
                || (input & (uint)D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT.D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT) == 0
                || _enumerator->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &output).FAILED
                || (output & (uint)D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT.D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT) == 0)
            {
                throw new InvalidOperationException("the video processor cannot convert BGRA to NV12");
            }

            ID3D11VideoProcessor* processor = null;
            HResults.Check(_video->CreateVideoProcessor(_enumerator, 0, &processor), "create the video processor");
            _processor = processor;

            // As VideoConverter's media types say: RGB 0-255 in; YCbCr 16-235 in the matrix the encoder is told, out.
            var inputSpace = new D3D11_VIDEO_PROCESSOR_COLOR_SPACE
            {
                Usage = 0,
                RGB_Range = 0,
                Nominal_Range = (uint)D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE.D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255,
            };
            var outputSpace = new D3D11_VIDEO_PROCESSOR_COLOR_SPACE
            {
                Usage = 0,
                RGB_Range = 0,
                YCbCr_Matrix = bt709 ? 1u : 0u,
                Nominal_Range = (uint)D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE.D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235,
            };
            _videoContext->VideoProcessorSetStreamColorSpace(_processor, 0, &inputSpace);
            _videoContext->VideoProcessorSetOutputColorSpace(_processor, &outputSpace);
            _videoContext->VideoProcessorSetStreamFrameFormat(_processor, 0, D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
            _videoContext->VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);

            // The whole picture into the whole video.
            var source = new RECT(0, 0, inputWidth, inputHeight);
            var destination = new RECT(0, 0, outputWidth, outputHeight);
            _videoContext->VideoProcessorSetStreamSourceRect(_processor, 0, true, &source);
            _videoContext->VideoProcessorSetStreamDestRect(_processor, 0, true, &destination);
            _videoContext->VideoProcessorSetOutputTargetRect(_processor, true, &destination);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Converts <paramref name="input"/> (B8G8R8A8, the input size) into <paramref name="output"/> (NV12, the output size).</summary>
    public void Convert(ID3D11Texture2D* input, ID3D11Texture2D* output)
    {
        var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = true, pInputSurface = InputView(input) };
        HResults.Check(_videoContext->VideoProcessorBlt(_processor, OutputView(output), 0, 1, &stream), "convert the picture to NV12 on the GPU");
    }

    /// <summary>Releases the video processor and the views.</summary>
    public void Dispose()
    {
        foreach (nint view in _inputViews.Values)
        {
            Com.Release((ID3D11VideoProcessorInputView*)view);
        }

        foreach (nint view in _outputViews.Values)
        {
            Com.Release((ID3D11VideoProcessorOutputView*)view);
        }

        _inputViews.Clear();
        _outputViews.Clear();
        Com.Release(ref _processor);
        Com.Release(ref _enumerator);
        Com.Release(ref _videoContext);
        Com.Release(ref _video);
    }

    /// <summary>
    /// Lets go of the views of the textures converted into, which are made again as they are
    /// needed: textures the pool let go (<see cref="SurfacePool.Require"/>) would otherwise live on through them.
    /// </summary>
    public void ForgetOutputs()
    {
        foreach (nint view in _outputViews.Values)
        {
            Com.Release((ID3D11VideoProcessorOutputView*)view);
        }

        _outputViews.Clear();
    }

    private ID3D11VideoProcessorInputView* InputView(ID3D11Texture2D* texture)
    {
        if (_inputViews.TryGetValue((nint)texture, out nint existing))
        {
            return (ID3D11VideoProcessorInputView*)existing;
        }

        var desc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D };
        ID3D11VideoProcessorInputView* view = null;
        HResults.Check(_video->CreateVideoProcessorInputView((ID3D11Resource*)texture, _enumerator, &desc, &view), "create the video processor's input view");
        _inputViews[(nint)texture] = (nint)view;
        return view;
    }

    private ID3D11VideoProcessorOutputView* OutputView(ID3D11Texture2D* texture)
    {
        if (_outputViews.TryGetValue((nint)texture, out nint existing))
        {
            return (ID3D11VideoProcessorOutputView*)existing;
        }

        var desc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D };
        ID3D11VideoProcessorOutputView* view = null;
        HResults.Check(_video->CreateVideoProcessorOutputView((ID3D11Resource*)texture, _enumerator, &desc, &view), "create the video processor's output view");
        _outputViews[(nint)texture] = (nint)view;
        return view;
    }
}
