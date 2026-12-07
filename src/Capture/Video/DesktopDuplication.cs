using System.Collections.Concurrent;
using System.Diagnostics;
using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.DirectX.DXGI;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.DirectX.DXGI_MODE_ROTATION;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>What <see cref="IScreenDuplication.Update"/> found.</summary>
internal enum DuplicationStatus
{
    /// <summary>An image is ready to read.</summary>
    Ready,

    /// <summary>The first image has not arrived yet.</summary>
    NotReady,

    /// <summary>Duplication stopped (display mode change, secure desktop, session switch) and has to be set up again.</summary>
    Lost,
}

/// <summary>
/// Reads one monitor's desktop image with the DXGI Desktop Duplication API: the compositor hands
/// over its current frame as a GPU texture, which is copied to a staging texture and read back.
/// Far cheaper than a GDI screen grab, but not available everywhere, so creation can fail.
/// <para>
/// A screen in HDR mode is duplicated in its own 16-bit floating-point format and converted back
/// to SDR on the GPU (<see cref="HdrToSdrConverter"/>); the 8-bit image DXGI would otherwise
/// make of it looks too bright and pale.
/// </para>
/// <para>
/// With --gpu-path, a screen on the adapter of its stream's device (<see cref="GpuDeviceSlot"/>) is
/// duplicated on that device, and its image is kept in a GPU texture (<see cref="Image"/>) for the
/// stream to compose its picture from; it is copied to the CPU-readable texture only when it is
/// read (<see cref="Read"/>).
/// </para>
/// </summary>
internal sealed unsafe class DesktopDuplication : IScreenDuplication
{
    /// <summary>How often the SDR content brightness of an HDR screen is read again, so that changes to the setting take effect.</summary>
    private static readonly long WhiteLevelInterval = 2 * Stopwatch.Frequency;

    /// <summary>How long <see cref="Update"/> waits for the first image after duplication starts, in milliseconds; later ones are not waited for.</summary>
    private const uint FirstImageTimeoutMs = 250;

    /// <summary>
    /// Screens this process is duplicating. A process can duplicate a screen only once at a time:
    /// DuplicateOutput fails with E_INVALIDARG when asked again, and only after a wait of several seconds.
    /// </summary>
    private static readonly ConcurrentDictionary<string, bool> s_held = new(StringComparer.OrdinalIgnoreCase);

    private readonly DisplayInfo _display;
    private readonly HdrHighlights _highlights;
    private readonly GpuDeviceSlot? _devices;
    private readonly int _width;
    private readonly int _height;
    private string? _heldScreen;
    private GpuDevice? _gpu;          // the stream's device, when the screen is duplicated on it
    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private IDXGIOutputDuplication* _duplication;
    private ID3D11Texture2D* _staging;
    private ID3D11Texture2D* _image;  // on the stream's device, an SDR screen's image
    private bool _stagingCurrent;     // on the stream's device, whether the staging texture has the image
    private HdrToSdrConverter? _converter;
    private long _nextWhiteLevelCheck;
    private bool _hasImage;

    private DesktopDuplication(DisplayInfo display, HdrHighlights highlights, GpuDeviceSlot? devices)
    {
        _display = display;
        _highlights = highlights;
        _devices = devices;
        _width = display.Width;
        _height = display.Height;
    }

    /// <summary>
    /// The image the last <see cref="Update"/> took, on the GPU, while the screen is duplicated on its
    /// stream's device (--gpu-path); null otherwise, and before there is an image.
    /// </summary>
    public GpuImage? Image => _gpu is not null && _hasImage ? new GpuImage(_gpu, _converter is not null ? _converter.Picture : _image, _converter is not null) : null;

    /// <summary>True when the screen is in HDR mode and its picture is being converted to SDR.</summary>
    public bool ConvertsHdr => _converter is not null;

    /// <summary>For a screen in HDR mode: the brightness of SDR white in nits, which the conversion maps to full white.</summary>
    public double SdrWhiteLevel { get; private set; }

    /// <summary>Set when the screen is in HDR mode but its picture cannot be converted, saying why; it then looks too bright and pale.</summary>
    public string? HdrProblem { get; private set; }

    /// <summary>Whether this process is already duplicating <paramref name="display"/>, so that another duplication of it cannot be made until that one is disposed.</summary>
    public static bool IsHeld(DisplayInfo display) => s_held.ContainsKey(display.DeviceName);

    /// <summary>
    /// Starts duplicating <paramref name="display"/>; returns null and a reason when that is not
    /// possible. <paramref name="lasting"/> says the reason cannot pass while the screen stays as
    /// it was described (it is rotated, or has moved or changed size): trying again is pointless
    /// until the screens are looked up again. <paramref name="highlights"/> says what becomes of
    /// light brighter than SDR white while the screen is in HDR mode. With <paramref name="devices"/>
    /// (--gpu-path), a screen on that slot's adapter is duplicated on its device, and its image kept
    /// on the GPU (<see cref="Image"/>).
    /// </summary>
    public static DesktopDuplication? TryCreate(DisplayInfo display, HdrHighlights highlights, out string reason, out bool lasting, GpuDeviceSlot? devices = null)
    {
        lasting = false;

        // Claimed before trying, in one step, so that two streams can never both try the same screen.
        if (!s_held.TryAdd(display.DeviceName, true))
        {
            reason = "this program is already duplicating it";
            return null;
        }

        var duplication = new DesktopDuplication(display, highlights, devices) { _heldScreen = display.DeviceName };
        try
        {
            duplication.Initialize();
            reason = string.Empty;
            return duplication;
        }
        catch (LastingFailureException ex)
        {
            reason = ex.Message;
            lasting = true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }

        duplication.Dispose(); // gives the claim back
        return null;
    }

    /// <summary>
    /// Whether the last <see cref="Update"/> that returned Ready brought a new image: false when
    /// nothing on the screen changed, or only the mouse pointer moved (which the image leaves out).
    /// </summary>
    public bool ImageChanged { get; private set; }

    /// <summary>
    /// Picks up the screen's current image and queues its copy to the CPU-readable texture, without
    /// waiting for the copy. Calling this for every screen before <see cref="Read"/> lets the
    /// transfers of several screens overlap.
    /// </summary>
    public DuplicationStatus Update()
    {
        ImageChanged = false;
        bool whiteLevelChanged = RefreshWhiteLevel();

        // The first image can take a moment to arrive; afterwards just pick up whatever is new.
        uint timeout = _hasImage ? 0u : FirstImageTimeoutMs;
        DXGI_OUTDUPL_FRAME_INFO info = default;
        IDXGIResource* resource = null;
        HRESULT hr = _duplication->AcquireNextFrame(timeout, &info, &resource);

        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        {
            if (!_hasImage)
            {
                return DuplicationStatus.NotReady;
            }

            // Nothing on screen changed, so the staging texture still holds the current image,
            // unless an HDR screen's last image needs converting again: its white level changed, or
            // the peak its highlights are compressed for is still moving after they came or went.
            if (whiteLevelChanged || _converter is { Settling: true })
            {
                ConvertImage();
                ImageChanged = true;
            }

            return DuplicationStatus.Ready;
        }

        if (hr.FAILED)
        {
            return DuplicationStatus.Lost;
        }

        try
        {
            // LastPresentTime is zero when only the mouse pointer moved and the image is unchanged.
            if (info.LastPresentTime.QuadPart != 0 || !_hasImage || whiteLevelChanged || _converter is { Settling: true })
            {
                ID3D11Texture2D* texture = Com.QueryInterface<ID3D11Texture2D>((IUnknown*)resource);
                if (texture is null)
                {
                    return DuplicationStatus.Lost;
                }

                try
                {
                    if (_converter is null)
                    {
                        // On the stream's device the image stays on the GPU; it is copied for the CPU only when read.
                        _context->CopyResource((ID3D11Resource*)(_image is not null ? _image : _staging), (ID3D11Resource*)texture);
                        _stagingCurrent = _image is null;
                    }
                    else
                    {
                        // The format was settled when duplication started; should it ever change,
                        // start over rather than copy between textures that do not match.
                        D3D11_TEXTURE2D_DESC desc = default;
                        texture->GetDesc(&desc);
                        if (desc.Format != DXGI_FORMAT_R16G16B16A16_FLOAT)
                        {
                            return DuplicationStatus.Lost;
                        }

                        _converter.Load(texture);
                        ConvertImage();
                    }
                }
                finally
                {
                    Com.Release(texture);
                }

                _hasImage = true;
                ImageChanged = true;
            }
        }
        finally
        {
            Com.Release(resource);
            _duplication->ReleaseFrame();
        }

        return DuplicationStatus.Ready;
    }

    /// <summary>
    /// Writes <paramref name="part"/> (in the screen's own pixels) of the image picked up by the last successful <see cref="Update"/> to
    /// <paramref name="destination"/> as top-down BGRX rows. Returns false when there is no image
    /// yet (no <see cref="Update"/> has picked one up), or when duplication has been lost: the
    /// instance is then finished and a new one has to be created.
    /// </summary>
    public bool Read(IntPtr destination, int destinationStride, DesktopRect part)
    {
        if (!_hasImage)
        {
            return false;
        }

        if (!_stagingCurrent)
        {
            // On the stream's device: the image is copied for the CPU now that it is wanted there.
            _context->CopyResource((ID3D11Resource*)_staging, (ID3D11Resource*)(_converter is not null ? _converter.Picture : _image));
            _stagingCurrent = true;
        }

        return ReadStaging((byte*)destination, destinationStride, part);
    }

    /// <summary>Releases the duplication and its Direct3D objects, and with them the screen, which this process can then duplicate again.</summary>
    public void Dispose()
    {
        _converter?.Dispose();
        _converter = null;
        _gpu = null; // the stream's, not this one's
        Com.Release(ref _image);
        Com.Release(ref _staging);
        Com.Release(ref _duplication);
        Com.Release(ref _context);
        Com.Release(ref _device);

        if (_heldScreen is not null)
        {
            s_held.TryRemove(_heldScreen, out _);
            _heldScreen = null;
        }
    }

    private static string Describe(HRESULT hr) =>
        hr.Value == E.E_ACCESSDENIED ? "access denied (secure desktop or protected session)" : HResults.Describe(hr);

    /// <summary>Throws an <see cref="InvalidOperationException"/> if a Direct3D call failed, saying which (when <paramref name="what"/> is given) and why.</summary>
    private static void Check(HRESULT hr, string? what = null)
    {
        if (hr.FAILED)
        {
            throw new InvalidOperationException(what is null ? Describe(hr) : $"{what} ({Describe(hr)})");
        }
    }

    /// <summary>Sets duplication up. Throws <see cref="InvalidOperationException"/> saying why it cannot be used.</summary>
    private void Initialize()
    {
        IDXGIAdapter1* adapter = null;
        IDXGIOutput* output = null;
        try
        {
            if (!FindOutput(_display.DeviceName, out adapter, out output, out DXGI_OUTPUT_DESC outputDesc))
            {
                throw new InvalidOperationException("the monitor is not driven by a DXGI adapter");
            }

            // What the output says about itself rules these out before a device is made for it.
            CheckShape(outputDesc.Rotation, outputDesc.DesktopCoordinates);

            // The device has to live on the adapter that drives the monitor: the stream's, with
            // --gpu-path, if it is on that adapter (each user holds references of its own).
            D3D_FEATURE_LEVEL featureLevel;
            if (_devices?.For((IDXGIAdapter*)adapter) is { } shared)
            {
                _gpu = shared;
                _device = shared.Device;
                _context = shared.Context;
                ((IUnknown*)_device)->AddRef();
                ((IUnknown*)_context)->AddRef();
                featureLevel = shared.FeatureLevel;
            }
            else
            {
                Check(Direct3D.CreateDevice((IDXGIAdapter*)adapter, out _device, out _context, out featureLevel), "Direct3D 11 device creation failed");
            }

            if (IsHdr(output))
            {
                try
                {
                    StartHdrDuplication(output, featureLevel);
                }
                catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
                {
                    HdrProblem = ex.Message; // falls back to the 8-bit image, below
                }
            }

            if (_duplication is null)
            {
                IDXGIOutput1* output1 = Com.QueryInterface<IDXGIOutput1>((IUnknown*)output);
                if (output1 is null)
                {
                    throw new InvalidOperationException(Describe(DXGI_ERROR_UNSUPPORTED));
                }

                try
                {
                    IDXGIOutputDuplication* duplication = null;
                    Check(output1->DuplicateOutput((IUnknown*)_device, &duplication));
                    _duplication = duplication;
                }
                finally
                {
                    Com.Release(output1);
                }
            }

            // The mode can change between the check above and here.
            DXGI_OUTDUPL_DESC desc = default;
            _duplication->GetDesc(&desc);
            if (desc.Rotation is not (DXGI_MODE_ROTATION_IDENTITY or DXGI_MODE_ROTATION_UNSPECIFIED))
            {
                throw new LastingFailureException("the monitor is rotated");
            }

            if (desc.ModeDesc.Width != _width || desc.ModeDesc.Height != _height)
            {
                throw new LastingFailureException($"the screen is now {desc.ModeDesc.Width}x{desc.ModeDesc.Height}, not {_width}x{_height}");
            }

            // The converter writes RGBA-ordered textures holding BGRA bytes; a straight copy is BGRA.
            var staging = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = _converter is null ? DXGI_FORMAT_B8G8R8A8_UNORM : DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };

            ID3D11Texture2D* texture = null;
            Check(_device->CreateTexture2D(&staging, null, &texture), "staging texture creation failed");
            _staging = texture;

            if (_gpu is not null && _converter is null)
            {
                // The image the stream composes its picture from, on the GPU.
                D3D11_TEXTURE2D_DESC image = staging;
                image.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
                image.CPUAccessFlags = 0;
                image.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
                ID3D11Texture2D* imageTexture = null;
                Check(_device->CreateTexture2D(&image, null, &imageTexture), "image texture creation failed");
                _image = imageTexture;
            }
        }
        finally
        {
            Com.Release(output);
            Com.Release(adapter);
        }
    }

    /// <summary>Whether the output is in HDR mode: HDR10 (BT.2020 primaries, PQ curve). Asking needs Windows 10 1803 or later.</summary>
    private static bool IsHdr(IDXGIOutput* output)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            return false;
        }

        IDXGIOutput6* output6 = Com.QueryInterface<IDXGIOutput6>((IUnknown*)output);
        if (output6 is null)
        {
            return false;
        }

        try
        {
            DXGI_OUTPUT_DESC1 desc = default;
            return output6->GetDesc1(&desc).SUCCEEDED && desc.ColorSpace == DXGI_COLOR_SPACE_TYPE.DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
        }
        finally
        {
            Com.Release(output6);
        }
    }

    /// <summary>
    /// Duplicates an HDR screen in its 16-bit floating-point format and sets up the conversion to
    /// SDR. Throws saying why that is not possible, leaving nothing set up; the caller then falls
    /// back to the 8-bit image.
    /// </summary>
    private void StartHdrDuplication(IDXGIOutput* output, D3D_FEATURE_LEVEL featureLevel)
    {
        if (featureLevel < D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0)
        {
            throw new InvalidOperationException("the graphics adapter is older than Direct3D 11");
        }

        // IDXGIOutput5::DuplicateOutput1 hands over the desktop in one of the given formats instead
        // of converting it to 8-bit BGRA.
        IDXGIOutput5* output5 = OperatingSystem.IsWindowsVersionAtLeast(10) ? Com.QueryInterface<IDXGIOutput5>((IUnknown*)output) : null;
        HRESULT hr = DXGI_ERROR_UNSUPPORTED;
        if (output5 is not null && OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            try
            {
                DXGI_FORMAT format = DXGI_FORMAT_R16G16B16A16_FLOAT;
                IDXGIOutputDuplication* duplication = null;
                hr = output5->DuplicateOutput1((IUnknown*)_device, 0, 1, &format, &duplication);
                _duplication = duplication;
            }
            finally
            {
                Com.Release(output5);
            }
        }

        if (hr.SUCCEEDED)
        {
            DXGI_OUTDUPL_DESC desc = default;
            _duplication->GetDesc(&desc);
            if (desc.ModeDesc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT)
            {
                // Only now that the duplication works: the converter's shaders and textures are not cheap.
                try
                {
                    _converter = new HdrToSdrConverter(_device, _context, _width, _height, _highlights);
                }
                catch
                {
                    Com.Release(ref _duplication);
                    throw;
                }

                RefreshWhiteLevel();
                return;
            }

            Com.Release(ref _duplication);
            hr = DXGI_ERROR_UNSUPPORTED;
        }

        throw new InvalidOperationException($"16-bit duplication is not available: {Describe(hr)}");
    }

    /// <summary>Throws <see cref="LastingFailureException"/> if the output is rotated, or is no longer where and as large as the screen was described.</summary>
    private void CheckShape(DXGI_MODE_ROTATION rotation, RECT coordinates)
    {
        if (rotation is not (DXGI_MODE_ROTATION_IDENTITY or DXGI_MODE_ROTATION_UNSPECIFIED))
        {
            throw new LastingFailureException("the monitor is rotated");
        }

        if (coordinates.left != _display.Left || coordinates.top != _display.Top
            || coordinates.right - coordinates.left != _width || coordinates.bottom - coordinates.top != _height)
        {
            throw new LastingFailureException(
                $"the screen is now {coordinates.right - coordinates.left}x{coordinates.bottom - coordinates.top} at ({coordinates.left},{coordinates.top}), " +
                $"not {_width}x{_height} at ({_display.Left},{_display.Top})");
        }
    }

    /// <summary>For an HDR screen, reads the SDR content brightness every couple of seconds; true when it changed.</summary>
    private bool RefreshWhiteLevel()
    {
        long now = Stopwatch.GetTimestamp();
        if (_converter is null || now < _nextWhiteLevelCheck)
        {
            return false;
        }

        _nextWhiteLevelCheck = now + WhiteLevelInterval;

        // Without an answer, assume Windows' default: SDR white at scRGB 1.0.
        double whiteLevel = DisplayConfig.GetSdrWhiteLevel(_display.DeviceName) ?? DisplayConfig.ScRgbWhiteNits;
        if (whiteLevel == SdrWhiteLevel)
        {
            return false;
        }

        bool first = SdrWhiteLevel == 0;
        SdrWhiteLevel = whiteLevel;
        if (!first)
        {
            Log.Info($"Screen {_display.Number}: SDR content brightness is now {whiteLevel:0} nits.");
        }

        return true;
    }

    /// <summary>Converts an HDR screen's image, and queues its copy to the CPU-readable texture unless it stays on the GPU until it is read.</summary>
    private void ConvertImage()
    {
        _converter!.Convert(SdrWhiteLevel, Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()));
        _stagingCurrent = _gpu is null;
        if (_stagingCurrent)
        {
            _context->CopyResource((ID3D11Resource*)_staging, (ID3D11Resource*)_converter.Picture);
        }
    }

    /// <summary>The adapter and output that show the screen Windows calls <paramref name="deviceName"/> (\\.\DISPLAY1), for the caller to release; false when none does.</summary>
    internal static bool FindOutput(string deviceName, out IDXGIAdapter1* adapter, out IDXGIOutput* output, out DXGI_OUTPUT_DESC outputDesc)
    {
        adapter = null;
        output = null;
        outputDesc = default;

        IDXGIFactory1* factory = null;
        if (CreateDXGIFactory1(__uuidof<IDXGIFactory1>(), (void**)&factory).FAILED)
        {
            return false;
        }

        try
        {
            IDXGIAdapter1* candidateAdapter = null;
            for (uint a = 0; factory->EnumAdapters1(a, &candidateAdapter).SUCCEEDED; a++)
            {
                IDXGIOutput* candidateOutput = null;
                for (uint o = 0; candidateAdapter->EnumOutputs(o, &candidateOutput).SUCCEEDED; o++)
                {
                    DXGI_OUTPUT_DESC desc = default;
                    if (candidateOutput->GetDesc(&desc).SUCCEEDED
                        && string.Equals(Win32.Text(desc.DeviceName), deviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        adapter = candidateAdapter;
                        output = candidateOutput;
                        outputDesc = desc;
                        return true;
                    }

                    Com.Release(ref candidateOutput);
                }

                Com.Release(ref candidateAdapter);
            }

            return false;
        }
        finally
        {
            Com.Release(factory);
        }
    }

    private bool ReadStaging(byte* destination, int destinationStride, DesktopRect part)
    {
        // Map waits for the GPU to finish the copy queued above; this read-back is the bulk of the capture time.
        D3D11_MAPPED_SUBRESOURCE mapped = default;
        if (_context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped).FAILED)
        {
            return false;
        }

        try
        {
            // Only the part asked for (a region, or the screen under a window) is read back.
            part = part.Intersect(new DesktopRect(0, 0, _width, _height));
            int rowBytes = part.Width * 4;
            byte* source = (byte*)mapped.pData + (long)part.Top * mapped.RowPitch + part.Left * 4;

            // One block only when the rows fill the destination's rows exactly: a screen narrower than
            // the area it is copied into (the desktop layout) must not overwrite what lies beside it,
            // nor run past the end of the area from its last row.
            if (mapped.RowPitch == destinationStride && rowBytes == destinationStride)
            {
                long total = (long)destinationStride * part.Height;
                Buffer.MemoryCopy(source, destination, total, total);
            }
            else
            {
                for (int y = 0; y < part.Height; y++)
                {
                    Buffer.MemoryCopy(source + (long)y * mapped.RowPitch, destination + (long)y * destinationStride, rowBytes, rowBytes);
                }
            }

            return true;
        }
        finally
        {
            _context->Unmap((ID3D11Resource*)_staging, 0);
        }
    }

    /// <summary>A failure that cannot pass while the screen stays as it was described: trying again is pointless until the screens are looked up again.</summary>
    private sealed class LastingFailureException(string message) : InvalidOperationException(message);
}
