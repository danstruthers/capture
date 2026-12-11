using System.Diagnostics;
using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using TerraFX.Interop.WinRT;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;
using static TerraFX.Interop.WinRT.WinRT;
using IAsyncInfo = Capture.Interop.IAsyncInfo;
using IDirect3DDxgiInterfaceAccess = Capture.Interop.IDirect3DDxgiInterfaceAccess;
using IGraphicsCaptureItemInterop = Capture.Interop.IGraphicsCaptureItemInterop;

namespace Capture.Video;

/// <summary>What a window's stream shows of it (--window-source).</summary>
internal enum WindowSource
{
    /// <summary>The desktop where the window is: whatever is in front of it shows too, its menus and tooltips included.</summary>
    Screen,

    /// <summary>The window's own picture (Windows.Graphics.Capture), even where other windows cover it; not its menus and tooltips, which are windows of their own.</summary>
    Window,
}

/// <summary>
/// A window's own picture, apart from whatever covers it: what a window's stream shows with
/// --window-source window (<see cref="WindowCapturer"/>). <see cref="GraphicsCaptureWindow"/>, or a
/// stand-in in tests.
/// <para>Threads: the window stream's capture thread only.</para>
/// </summary>
internal unsafe interface IWindowContent : IDisposable
{
    /// <summary>How the pictures are read, for people.</summary>
    string Method { get; }

    /// <summary>
    /// The size of the picture last taken (<see cref="Update"/>), which is the window's own size
    /// then; null until the first picture of the window followed has come.
    /// </summary>
    (int Width, int Height)? Size { get; }

    /// <summary>
    /// Captures <paramref name="window"/> from now on, unless it is the one captured already, and
    /// stops capturing any other. Returns null when it is captured, or why it cannot be; then
    /// nothing is captured, and it is tried again only now and then. Called for every picture.
    /// </summary>
    string? Follow(nint window);

    /// <summary>Takes the newest picture of the window followed, if one has come since the last call, dropping any older ones; returns whether one had.</summary>
    bool Update();

    /// <summary>
    /// Draws the picture last taken into <paramref name="to"/> of the picture at
    /// <paramref name="destination"/> (top-down BGRX, rows <paramref name="destinationStride"/> bytes
    /// apart), scaled to fit it as <see cref="PictureScaler"/> does. Returns false when it cannot be
    /// read (the graphics card was reset); then nothing is drawn.
    /// </summary>
    bool Draw(byte* destination, int destinationStride, DesktopRect to);

    /// <summary>Stops capturing (and Windows stops drawing its border around the window); the next <see cref="Follow"/> starts again.</summary>
    void Stop();
}

/// <summary>
/// A window's own picture through Windows.Graphics.Capture (Windows 10 1903 on): Windows hands
/// over what it composes for the window, wherever it is and whatever covers it, as a Direct3D 11
/// texture; the newest is copied to a CPU-readable texture, and read from there only when it is
/// drawn. Menus and tooltips are windows of their own, so they are not in it; but Windows 10 does
/// draw in a dialog the window owns (an ordinary window, not a tool window) while all of it lies
/// within the window, as the development PC showed.
/// <para>
/// The capture: an item for the window (IGraphicsCaptureItemInterop.CreateForWindow); a
/// free-threaded frame pool of two textures on a device of its own, from which the capture thread
/// takes the newest frame when it wants one, so no thread of Windows' calls in for each frame;
/// a session that captures the item into the pool. The pool is made again at the window's new size
/// when it changes size. When Windows says the item has closed, it is captured anew if the window is
/// still followed.
/// </para>
/// <para>
/// The pictures are 8-bit BGRA. On a screen in HDR mode Windows converts the window's picture to
/// SDR itself, with SDR white at full white, so they need no conversion here.
/// </para>
/// <para>
/// Windows 10 draws a yellow border around a window while it is captured, which cannot be turned
/// off; Windows 11 (and Windows Server 2022) let a program ask for none, which this does.
/// </para>
/// <para>Threads: the window stream's capture thread only.</para>
/// </summary>
internal sealed unsafe class GraphicsCaptureWindow : IWindowContent
{
    /// <summary>What <see cref="Method"/> says.</summary>
    public const string MethodName = "Windows.Graphics.Capture (the window's own picture)";

    /// <summary>The textures in the frame pool: one being written while the newest is read.</summary>
    private const int Buffers = 2;

    /// <summary>How long a window that could not be captured is left before it is tried again.</summary>
    private static readonly long RetryTicks = 5 * Stopwatch.Frequency;

    /// <summary>Whether Windows was asked, once for the process, to let captures go without the border; null until it has been.</summary>
    private static bool? s_borderless;

    private readonly bool _cursor;
    private GpuDevice? _gpu;
    private IInspectable* _direct3D; // _gpu's device, as Windows.Graphics.Capture takes it (an IDirect3DDevice)
    private IGraphicsCaptureItemInterop* _items;
    private IDirect3D11CaptureFramePoolStatics2* _pools;
    private string? _unsupported; // why Windows.Graphics.Capture cannot be used here at all

    // The window captured now: 0 for none.
    private nint _window;
    private IGraphicsCaptureItem* _item;
    private ItemClosedHandler* _closed;
    private EventRegistrationToken _closedToken;
    private IDirect3D11CaptureFramePool* _pool;
    private IGraphicsCaptureSession* _session;
    private SizeInt32 _poolSize;

    // The picture last taken, of the window _pictureOf, in the staging texture.
    private ID3D11Texture2D* _staging;
    private int _width;
    private int _height;
    private nint _pictureOf;

    // A window that could not be captured, why, and when it is tried again.
    private nint _refused;
    private string? _refusal;
    private long _retryAt;

    /// <param name="cursor">Whether the mouse pointer is in the pictures while it is over the window (where Windows can be told: Windows 10 2004 on).</param>
    public GraphicsCaptureWindow(bool cursor) => _cursor = cursor;

    /// <inheritdoc/>
    public string Method => MethodName;

    /// <inheritdoc/>
    public (int Width, int Height)? Size => _pictureOf != 0 && _pictureOf == _window ? (_width, _height) : null;

    /// <inheritdoc/>
    public string? Follow(nint window)
    {
        // A device lost to a graphics card reset is noticed here, not only in Draw: after one, the
        // pool may give no more frames, and Draw is never called. Started again on a new device.
        if (window == _window && _session is not null && !_closed->HasClosed && _gpu is { IsLost: false })
        {
            return null;
        }

        if (window == _refused && Stopwatch.GetTimestamp() < _retryAt)
        {
            return _refusal;
        }

        Stop();
        try
        {
            Start(window);
            _refused = 0;
            _refusal = null;
            return null;
        }
        catch (InvalidOperationException ex)
        {
            Stop();
            _refused = window;
            _refusal = ex.Message;
            _retryAt = Stopwatch.GetTimestamp() + RetryTicks;
            return _refusal;
        }
    }

    /// <inheritdoc/>
    public bool Update()
    {
        if (_pool is null)
        {
            return false;
        }

        // The pool keeps the frames in order: the last one taken is the newest.
        IDirect3D11CaptureFrame* newest = null;
        while (true)
        {
            IDirect3D11CaptureFrame* frame = null;
            if (_pool->TryGetNextFrame(&frame).FAILED)
            {
                // The capture broke (the graphics card was reset, say): it is started again with the next Follow.
                Finish(ref newest);
                Stop();
                return false;
            }

            if (frame is null)
            {
                break;
            }

            Finish(ref newest);
            newest = frame;
        }

        if (newest is null)
        {
            return false;
        }

        SizeInt32 content = default;
        bool taken;
        try
        {
            taken = newest->get_ContentSize(&content).SUCCEEDED && CopyToStaging(newest, content);
        }
        finally
        {
            Finish(ref newest);
        }

        // The pool's textures have the window's size when the capture began: after the window has
        // changed size, the pictures are cut to them, or fill only part of them, until it is made again.
        if (content.Width > 0 && content.Height > 0 && (content.Width != _poolSize.Width || content.Height != _poolSize.Height)
            && _pool->Recreate(_direct3D, GraphicsCapture.Bgra8, Buffers, content).SUCCEEDED)
        {
            _poolSize = content;
        }

        return taken;
    }

    /// <inheritdoc/>
    public bool Draw(byte* destination, int destinationStride, DesktopRect to)
    {
        if (_staging is null || _gpu is null)
        {
            return false;
        }

        // Map waits for the copy queued when the picture was taken.
        D3D11_MAPPED_SUBRESOURCE mapped = default;
        if (_gpu.Context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped).FAILED)
        {
            if (_gpu.IsLost)
            {
                Stop(); // started again, on a new device, with the next Follow
            }

            return false;
        }

        try
        {
            PictureScaler.Scale((byte*)mapped.pData, (int)mapped.RowPitch, _width, _height, new DesktopRect(0, 0, _width, _height), destination, destinationStride, to);
            return true;
        }
        finally
        {
            _gpu.Context->Unmap((ID3D11Resource*)_staging, 0);
        }
    }

    /// <inheritdoc/>
    public void Stop()
    {
        if (_session is not null)
        {
            GraphicsCapture.Close(_session);
            GraphicsCapture.Release(ref _session);
        }

        if (_pool is not null)
        {
            GraphicsCapture.Close(_pool);
            GraphicsCapture.Release(ref _pool);
        }

        if (_item is not null && _closed is not null)
        {
            _item->remove_Closed(_closedToken);
        }

        GraphicsCapture.Release(ref _item);
        GraphicsCapture.Release(ref _closed);
        _window = 0;
    }

    /// <summary>Stops capturing, and lets go of the device and of what Windows gave.</summary>
    public void Dispose()
    {
        Stop();
        ReleaseDevice();
    }

    /// <summary>Starts capturing <paramref name="window"/>; throws <see cref="InvalidOperationException"/>, saying why in a few words, when it cannot be.</summary>
    private void Start(nint window)
    {
        Prepare();
        if (_pictureOf != window)
        {
            _pictureOf = 0; // another window's picture is never shown for this one
        }

        Guid itemIid = IGraphicsCaptureItem.Iid;
        IGraphicsCaptureItem* item = null;
        HRESULT hr = _items->CreateForWindow((HWND)window, &itemIid, (void**)&item);
        if (hr.FAILED && !IsWindow((HWND)window))
        {
            throw new InvalidOperationException("it has closed");
        }

        if (hr == E.E_INVALIDARG)
        {
            // What Windows says for a window it does not offer for capture (as it does not show it in the taskbar or Alt+Tab).
            throw new InvalidOperationException("Windows does not capture this kind of window (a tool window, one that is never activated, or one owned by another window, such as a dialog)");
        }

        if (hr == E.E_ACCESSDENIED)
        {
            // What Windows says for a window of a program at a higher integrity level, as one run as administrator is to one that is not.
            throw new InvalidOperationException($"a program with higher rights owns it (run as administrator, perhaps): only a capture.exe with those rights may capture it ({HResults.Describe(hr)})");
        }

        if (hr.FAILED)
        {
            throw new InvalidOperationException($"Windows will not capture it ({HResults.Describe(hr)})");
        }

        _item = item;
        _window = window;
        SizeInt32 size = default;
        Check(_item->get_Size(&size), "its size cannot be read");
        if (size.Width <= 0 || size.Height <= 0)
        {
            throw new InvalidOperationException("it has no size to capture");
        }

        // Windows calls in when the window is gone; the capture thread only looks at the flag.
        ItemClosedHandler* closed = ItemClosedHandler.Create();
        EventRegistrationToken token = default;
        if (_item->add_Closed(closed, &token).SUCCEEDED)
        {
            _closed = closed;
            _closedToken = token;
        }
        else
        {
            GraphicsCapture.Release(ref closed);
            _closed = ItemClosedHandler.Create(); // never told, so never closed: the follower sees the window go
        }

        IDirect3D11CaptureFramePool* pool = null;
        Check(_pools->CreateFreeThreaded(_direct3D, GraphicsCapture.Bgra8, Buffers, size, &pool), "no frame pool can be made for it");
        _pool = pool;
        _poolSize = size;

        IGraphicsCaptureSession* session = null;
        Check(_pool->CreateCaptureSession(_item, &session), "no capture session can be made for it");
        _session = session;

        // Where Windows can be told (Windows 10 2004 on), the pointer shows as in the screen's capture; before that, as Windows has it.
        var withCursor = (IGraphicsCaptureSession2*)GraphicsCapture.Query(_session, IGraphicsCaptureSession2.Iid);
        if (withCursor is not null)
        {
            withCursor->put_IsCursorCaptureEnabled(_cursor ? (byte)1 : (byte)0);
            GraphicsCapture.Release(ref withCursor);
        }

        AskForNoBorder();
        Check(_session->StartCapture(), "Windows will not start capturing it");
    }

    /// <summary>
    /// The device and Windows.Graphics.Capture's factories, made with the first capture (and again
    /// after the graphics card was reset). Throws <see cref="InvalidOperationException"/> when
    /// Windows.Graphics.Capture cannot be used here at all, which is then said for every window.
    /// </summary>
    private void Prepare()
    {
        if (_unsupported is not null)
        {
            throw new InvalidOperationException(_unsupported);
        }

        if (_gpu is { IsLost: false })
        {
            return;
        }

        ReleaseDevice();
        try
        {
            var sessions = (IGraphicsCaptureSessionStatics*)Factory(GraphicsCapture.SessionClass, IGraphicsCaptureSessionStatics.Iid);
            byte supported = 0;
            HRESULT hr = sessions->IsSupported(&supported);
            GraphicsCapture.Release(ref sessions);
            if (hr.FAILED || supported == 0)
            {
                throw new InvalidOperationException("Windows.Graphics.Capture does not work in this session");
            }

            _items = (IGraphicsCaptureItemInterop*)Factory(GraphicsCapture.ItemClass, IGraphicsCaptureItemInterop.Iid);
            _pools = (IDirect3D11CaptureFramePoolStatics2*)Factory(GraphicsCapture.FramePoolClass, IDirect3D11CaptureFramePoolStatics2.Iid);
        }
        catch (InvalidOperationException ex)
        {
            _unsupported = ex.Message;
            ReleaseDevice();
            throw;
        }

        _gpu = GpuDevice.TryCreate(null, out string reason) ?? GpuDevice.TryCreateWarp(out reason)
            ?? throw new InvalidOperationException($"no Direct3D 11 device can be made ({reason})");
        IDXGIDevice* dxgi = Com.QueryInterface<IDXGIDevice>((IUnknown*)_gpu.Device);
        IInspectable* direct3D = null;
        HRESULT made = dxgi is null ? E.E_NOINTERFACE : CreateDirect3D11DeviceFromDXGIDevice(dxgi, &direct3D);
        Com.Release(dxgi);
        if (made.FAILED)
        {
            ReleaseDevice();
            throw new InvalidOperationException($"the Direct3D 11 device cannot be given to Windows.Graphics.Capture ({HResults.Describe(made)})");
        }

        _direct3D = direct3D;
    }

    /// <summary>
    /// A runtime class's factory; when Windows has none, Windows.Graphics.Capture is too old or
    /// missing here (it needs Windows 10 1903 or later for a window, from any thread).
    /// </summary>
    private static void* Factory(string className, in Guid iid)
    {
        try
        {
            return GraphicsCapture.Factory(className, iid);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"this version of Windows cannot capture a window on its own (Windows.Graphics.Capture needs Windows 10 1903 or later: {ex.Message})", ex);
        }
    }

    /// <summary>
    /// Where Windows lets the border around a captured window be left off (Windows 11 and Windows
    /// Server 2022 on), asks for none: once for the process, Windows is asked whether captures may
    /// go without it (which it answers without asking anyone), then each session. On Windows 10
    /// there is no such setting, and the border stays.
    /// </summary>
    private void AskForNoBorder()
    {
        var border = (IGraphicsCaptureSession3*)GraphicsCapture.Query(_session, IGraphicsCaptureSession3.Iid);
        if (border is null)
        {
            return;
        }

        try
        {
            s_borderless ??= RequestBorderless();
            if (s_borderless == true && border->put_IsBorderRequired(0).FAILED)
            {
                Log.Debug("Windows would not capture the window without its border.");
            }
        }
        finally
        {
            GraphicsCapture.Release(ref border);
        }
    }

    /// <summary>GraphicsCaptureAccess.RequestAccessAsync(Borderless), waited for up to a second; whether it finished.</summary>
    private static bool RequestBorderless()
    {
        IGraphicsCaptureAccessStatics* access = null;
        IInspectable* operation = null;
        IAsyncInfo* info = null;
        try
        {
            access = (IGraphicsCaptureAccessStatics*)GraphicsCapture.Factory(GraphicsCapture.AccessClass, IGraphicsCaptureAccessStatics.Iid);
            if (access->RequestAccessAsync(GraphicsCapture.BorderlessAccess, &operation).FAILED
                || (info = (IAsyncInfo*)GraphicsCapture.Query(operation, IAsyncInfo.Iid)) is null)
            {
                return false;
            }

            int status = GraphicsCapture.AsyncStarted;
            long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            while (info->get_Status(&status).SUCCEEDED && status == GraphicsCapture.AsyncStarted && Stopwatch.GetTimestamp() < until)
            {
                Thread.Sleep(10);
            }

            return status != GraphicsCapture.AsyncStarted;
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug($"Windows could not be asked to capture windows without their border: {ex.Message}");
            return false;
        }
        finally
        {
            GraphicsCapture.Release(ref info);
            GraphicsCapture.Release(ref operation);
            GraphicsCapture.Release(ref access);
        }
    }

    /// <summary>Copies the frame's picture (its content, cut to its texture) to the staging texture; returns whether it did.</summary>
    private bool CopyToStaging(IDirect3D11CaptureFrame* frame, SizeInt32 content)
    {
        IInspectable* surface = null;
        if (frame->get_Surface(&surface).FAILED || surface is null)
        {
            return false;
        }

        var access = (IDirect3DDxgiInterfaceAccess*)GraphicsCapture.Query(surface, IDirect3DDxgiInterfaceAccess.Iid);
        GraphicsCapture.Release(ref surface);
        if (access is null)
        {
            return false;
        }

        ID3D11Texture2D* texture = null;
        HRESULT hr = access->GetInterface(__uuidof<ID3D11Texture2D>(), (void**)&texture);
        GraphicsCapture.Release(ref access);
        if (hr.FAILED)
        {
            return false;
        }

        try
        {
            D3D11_TEXTURE2D_DESC desc = default;
            texture->GetDesc(&desc);
            int width = Math.Min(content.Width, (int)desc.Width);
            int height = Math.Min(content.Height, (int)desc.Height);
            if (width <= 0 || height <= 0 || !EnsureStaging(width, height))
            {
                return false;
            }

            var box = new D3D11_BOX { left = 0, top = 0, front = 0, right = (uint)width, bottom = (uint)height, back = 1 };
            _gpu!.Context->CopySubresourceRegion((ID3D11Resource*)_staging, 0, 0, 0, 0, (ID3D11Resource*)texture, 0, &box);
            _width = width;
            _height = height;
            _pictureOf = _window;
            return true;
        }
        finally
        {
            Com.Release(texture);
        }
    }

    /// <summary>A CPU-readable texture of this size, made again when the size changes; false if it cannot be made.</summary>
    private bool EnsureStaging(int width, int height)
    {
        if (_staging is not null)
        {
            D3D11_TEXTURE2D_DESC current = default;
            _staging->GetDesc(&current);
            if (current.Width == (uint)width && current.Height == (uint)height)
            {
                return true;
            }

            Com.Release(ref _staging);
        }

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        ID3D11Texture2D* staging = null;
        if (_gpu!.Device->CreateTexture2D(&desc, null, &staging).FAILED)
        {
            return false;
        }

        _staging = staging;
        return true;
    }

    private void ReleaseDevice()
    {
        Com.Release(ref _staging);
        _pictureOf = 0;
        GraphicsCapture.Release(ref _pools);
        GraphicsCapture.Release(ref _items);
        GraphicsCapture.Release(ref _direct3D);
        _gpu?.Dispose();
        _gpu = null;
    }

    /// <summary>Closes a frame, so that its texture goes back to the pool, and lets go of it.</summary>
    private static void Finish(ref IDirect3D11CaptureFrame* frame)
    {
        if (frame is not null)
        {
            GraphicsCapture.Close(frame);
            GraphicsCapture.Release(ref frame);
        }
    }

    private static void Check(HRESULT hr, string why)
    {
        if (hr.FAILED)
        {
            throw new InvalidOperationException($"{why} ({HResults.Describe(hr)})");
        }
    }
}
