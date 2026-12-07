using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>
/// A Direct3D 11 device that several parts of a screen stream share, so that its pictures can stay
/// on the GPU (--gpu-path): the desktop duplications of the stream's screens on one graphics
/// adapter, the GPU path that composes, paints and converts their pictures, and an H.264 encoder
/// that takes them as surfaces (through <see cref="Manager"/>). Media Foundation uses it from threads
/// of its own, so it is made thread-safe (multithread protected), and a sequence of calls that must
/// not be interleaved with anyone else's (one that binds shaders, say) runs inside <see cref="Lock"/>.
/// <para>Threads: any. It is disposed by its owner once nothing uses it any more.</para>
/// </summary>
internal sealed unsafe class GpuDevice : IDisposable
{
    private readonly object _managerLock = new();
    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private ID3D11Multithread* _multithread;
    private IMFDXGIDeviceManager* _manager;

    private GpuDevice(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Multithread* multithread, D3D_FEATURE_LEVEL featureLevel)
    {
        _device = device;
        _context = context;
        _multithread = multithread;
        FeatureLevel = featureLevel;
        AdapterId = AdapterOf(device);
        ID3D11VideoDevice* video = Com.QueryInterface<ID3D11VideoDevice>((IUnknown*)device);
        HasVideo = video is not null;
        Com.Release(video);
    }

    /// <summary>The device.</summary>
    public ID3D11Device* Device => _device;

    /// <summary>Its immediate context.</summary>
    public ID3D11DeviceContext* Context => _context;

    /// <summary>Its feature level.</summary>
    public D3D_FEATURE_LEVEL FeatureLevel { get; }

    /// <summary>The graphics adapter it is on, by its locally unique id.</summary>
    public long AdapterId { get; }

    /// <summary>Whether it has a Direct3D 11 video processor (a GPU's; WARP has none), which converting pictures to NV12 needs.</summary>
    public bool HasVideo { get; }

    /// <summary>Whether it was lost: removed, or reset with the driver. Nothing made on it works any more.</summary>
    public bool IsLost => _device is null || _device->GetDeviceRemovedReason().FAILED;

    /// <summary>
    /// Media Foundation's handle on the device, made the first time it is asked for, which an H.264
    /// encoder that takes Direct3D 11 surfaces is given (MFT_MESSAGE_SET_D3D_MANAGER). It stays this device's.
    /// </summary>
    public IMFDXGIDeviceManager* Manager
    {
        get
        {
            lock (_managerLock)
            {
                if (_manager is null)
                {
                    uint token = 0;
                    IMFDXGIDeviceManager* manager = null;
                    Mf.Check(MFCreateDXGIDeviceManager(&token, &manager), "MFCreateDXGIDeviceManager");
                    HRESULT hr = manager->ResetDevice((IUnknown*)_device, token);
                    if (hr.FAILED)
                    {
                        Com.Release(manager);
                        Mf.Check(hr, "IMFDXGIDeviceManager.ResetDevice");
                    }

                    _manager = manager;
                }

                return _manager;
            }
        }
    }

    /// <summary>
    /// A device on <paramref name="adapter"/> (the default graphics adapter when null), made to serve
    /// Media Foundation too; null, saying why, when there can be none (feature level below 10, no
    /// multithread protection).
    /// </summary>
    public static GpuDevice? TryCreate(IDXGIAdapter* adapter, out string reason)
    {
        // A device for video where the driver can give one; a device without works for all but a hardware encoder.
        HRESULT hr = Direct3D.CreateDevice(adapter, out ID3D11Device* device, out ID3D11DeviceContext* context, out D3D_FEATURE_LEVEL level, video: true);
        if (hr.FAILED)
        {
            hr = Direct3D.CreateDevice(adapter, out device, out context, out level);
        }

        return hr.FAILED ? Fail(null, null, out reason, $"Direct3D 11 device creation failed ({HResults.Describe(hr)})") : Wrap(device, context, level, out reason);
    }

    /// <summary>A device on WARP, Windows' software rasterizer, for tests: it has no video processor.</summary>
    public static GpuDevice? TryCreateWarp(out string reason)
    {
        HRESULT hr = Direct3D.CreateWarpDevice(out ID3D11Device* device, out ID3D11DeviceContext* context, out D3D_FEATURE_LEVEL level);
        return hr.FAILED ? Fail(null, null, out reason, $"WARP device creation failed ({HResults.Describe(hr)})") : Wrap(device, context, level, out reason);
    }

    /// <summary>The locally unique id of <paramref name="adapter"/>, as <see cref="AdapterId"/> gives it; 0 if it cannot be read.</summary>
    public static long IdOf(IDXGIAdapter* adapter)
    {
        DXGI_ADAPTER_DESC desc = default;
        return adapter is not null && adapter->GetDesc(&desc).SUCCEEDED ? ((long)desc.AdapterLuid.HighPart << 32) | desc.AdapterLuid.LowPart : 0;
    }

    /// <summary>
    /// Keeps every other thread's calls on the device out until the returned scope is disposed.
    /// The same thread may enter again.
    /// </summary>
    public Held Lock()
    {
        _multithread->Enter();
        return new Held(_multithread);
    }

    /// <summary>Lets go of the device; what was made on it, and whoever else holds it, keep it alive as long as they need it.</summary>
    public void Dispose()
    {
        lock (_managerLock)
        {
            Com.Release(ref _manager);
        }

        Com.Release(ref _multithread);
        Com.Release(ref _context);
        Com.Release(ref _device);
    }

    private static GpuDevice? Wrap(ID3D11Device* device, ID3D11DeviceContext* context, D3D_FEATURE_LEVEL level, out string reason)
    {
        if (level < D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_0)
        {
            return Fail(device, context, out reason, "the graphics adapter is older than Direct3D 10");
        }

        // Media Foundation calls the device from its own threads, which it may only do on a device that is protected.
        ID3D11Multithread* multithread = Com.QueryInterface<ID3D11Multithread>((IUnknown*)context);
        if (multithread is null)
        {
            return Fail(device, context, out reason, "the device cannot be shared between threads (no ID3D11Multithread)");
        }

        multithread->SetMultithreadProtected(true);
        reason = string.Empty;
        return new GpuDevice(device, context, multithread, level);
    }

    private static GpuDevice? Fail(ID3D11Device* device, ID3D11DeviceContext* context, out string reason, string why)
    {
        Com.Release(context);
        Com.Release(device);
        reason = why;
        return null;
    }

    private static long AdapterOf(ID3D11Device* device)
    {
        IDXGIDevice* dxgi = Com.QueryInterface<IDXGIDevice>((IUnknown*)device);
        IDXGIAdapter* adapter = null;
        try
        {
            return dxgi is not null && dxgi->GetAdapter(&adapter).SUCCEEDED ? IdOf(adapter) : 0;
        }
        finally
        {
            Com.Release(adapter);
            Com.Release(dxgi);
        }
    }

    /// <summary>The device's calls kept to one thread, until this is disposed (<see cref="Lock"/>).</summary>
    public readonly struct Held(ID3D11Multithread* multithread) : IDisposable
    {
        /// <summary>Lets other threads call the device again.</summary>
        public void Dispose() => multithread->Leave();
    }
}

/// <summary>
/// The device a screen stream composes its pictures on, with --gpu-path: one <see cref="GpuDevice"/>
/// on the graphics adapter of the stream's first screen, lent to the duplication of each of its
/// screens that adapter drives (<see cref="For"/>), so that their pictures are on one device. A
/// device that was lost (the driver was reset or updated) is replaced the next time a duplication
/// asks for it; the lost one is kept until this is disposed, as the stream's GPU path may still hold it.
/// <para>Threads: the capture thread, but for <see cref="Current"/>, which any thread may read.</para>
/// </summary>
internal sealed unsafe class GpuDeviceSlot : IDisposable
{
    private readonly long _adapter;
    private readonly List<GpuDevice> _lost = [];
    private volatile GpuDevice? _current;

    /// <summary>A slot holding <paramref name="device"/>, for the adapter it is on.</summary>
    public GpuDeviceSlot(GpuDevice device)
    {
        _adapter = device.AdapterId;
        _current = device;
    }

    /// <summary>The device in use now; null after one was lost and before its replacement was made.</summary>
    public GpuDevice? Current => _current;

    /// <summary>
    /// A slot with a device on the adapter that drives <paramref name="display"/>; null, saying why
    /// in the log, when there can be none (the stream's pictures then go the CPU path).
    /// </summary>
    public static GpuDeviceSlot? ForDisplay(DisplayInfo display)
    {
        if (!DesktopDuplication.FindOutput(display.DeviceName, out IDXGIAdapter1* adapter, out IDXGIOutput* output, out _))
        {
            Log.Debug($"Screen {display.Number}: no graphics adapter drives it, so its stream has no GPU path.");
            return null;
        }

        try
        {
            GpuDevice? device = GpuDevice.TryCreate((IDXGIAdapter*)adapter, out string reason);
            if (device is null)
            {
                Log.Info($"Screen {display.Number}: no Direct3D device for the GPU path ({reason}); its stream's pictures go the CPU path.");
                return null;
            }

            return new GpuDeviceSlot(device);
        }
        finally
        {
            Com.Release(output);
            Com.Release(adapter);
        }
    }

    /// <summary>
    /// The device for a screen driven by <paramref name="adapter"/>: this slot's, made again if it
    /// was lost; null for a screen on another adapter, which then has a device of its own.
    /// </summary>
    public GpuDevice? For(IDXGIAdapter* adapter)
    {
        if (GpuDevice.IdOf(adapter) != _adapter)
        {
            return null;
        }

        if (_current is { IsLost: true } lost)
        {
            _lost.Add(lost);
            _current = null;
        }

        if (_current is null)
        {
            _current = GpuDevice.TryCreate(adapter, out string reason);
            if (_current is null)
            {
                Log.Debug($"The GPU path's device could not be made again: {reason}.");
            }
        }

        return _current;
    }

    /// <summary>Lets go of the device, and of any that were lost.</summary>
    public void Dispose()
    {
        _current?.Dispose();
        _current = null;
        foreach (GpuDevice lost in _lost)
        {
            lost.Dispose();
        }

        _lost.Clear();
    }
}
