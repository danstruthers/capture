using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;
using TerraFX.Interop.WinRT;
using static TerraFX.Interop.WinRT.WinRT;

namespace Capture.Interop;

/// <summary>
/// The few Windows Runtime interfaces of Windows.Graphics.Capture that capturing one window's own
/// picture needs, declared by hand at the ABI level, as the Windows SDK's headers have them
/// (windows.graphics.capture.h, asyncinfo.h and the two interop headers): TerraFX.Interop.Windows
/// does not have the runtime classes, and the Windows SDK's own projection would add some 25 MB of
/// DLLs to the program. Each struct is an interface pointer's target, like TerraFX's: its vtable
/// holds IUnknown's three methods, then (for a runtime interface) IInspectable's three, then the
/// interface's own, in the order the header declares them. Only the methods used are given; the
/// slots before them are counted. The names are the SDK's, so a file that also uses
/// TerraFX.Interop.WinRT, which has some of them, says which it means.
/// </summary>
internal static unsafe class GraphicsCapture
{
    /// <summary>Windows.Graphics.Capture.GraphicsCaptureItem: a window (or a monitor) that can be captured.</summary>
    public const string ItemClass = "Windows.Graphics.Capture.GraphicsCaptureItem";

    /// <summary>Windows.Graphics.Capture.Direct3D11CaptureFramePool: the textures a capture's pictures arrive in.</summary>
    public const string FramePoolClass = "Windows.Graphics.Capture.Direct3D11CaptureFramePool";

    /// <summary>Windows.Graphics.Capture.GraphicsCaptureSession: a capture of one item into one frame pool.</summary>
    public const string SessionClass = "Windows.Graphics.Capture.GraphicsCaptureSession";

    /// <summary>Windows.Graphics.Capture.GraphicsCaptureAccess: asks for what a capture may do (Windows 11 and Windows Server 2022 on).</summary>
    public const string AccessClass = "Windows.Graphics.Capture.GraphicsCaptureAccess";

    /// <summary>DirectXPixelFormat.B8G8R8A8UIntNormalized: 8-bit BGRA, as the rest of the program has its pictures.</summary>
    public const DirectXPixelFormat Bgra8 = DirectXPixelFormat.DirectXPixelFormat_B8G8R8A8UIntNormalized;

    /// <summary>GraphicsCaptureAccessKind.Borderless: capturing without the border Windows draws around what is captured.</summary>
    public const int BorderlessAccess = 0;

    /// <summary>AsyncStatus.Started: an asynchronous operation that has not finished yet.</summary>
    public const int AsyncStarted = 0;

    /// <summary>
    /// The activation factory (the statics) of a runtime class, as <paramref name="iid"/>; throws
    /// <see cref="InvalidOperationException"/>, saying why, when Windows has no such class or interface
    /// (an older version of Windows).
    /// </summary>
    public static void* Factory(string className, in Guid iid)
    {
        HSTRING name;
        HSTRING_HEADER header;
        void* factory = null;
        fixed (char* text = className)
        fixed (Guid* id = &iid)
        {
            HResults.Check(WindowsCreateStringReference(text, (uint)className.Length, &header, &name), $"name {className}");
            HResults.Check(RoGetActivationFactory(name, id, &factory), $"get {className} from Windows");
        }

        return factory;
    }

    // Query and Release are Com's QueryInterface and Release again, for the interfaces declared in
    // this file: they are not TerraFX's, so they meet neither IUnknown.Interface nor INativeGuid,
    // which Com's take.

    /// <summary>The object's interface <paramref name="iid"/>, as a new reference; null when it has none.</summary>
    public static void* Query(void* com, in Guid iid)
    {
        void* result = null;
        fixed (Guid* id = &iid)
        {
            return com is not null && ((IUnknown*)com)->QueryInterface(id, &result).SUCCEEDED ? result : null;
        }
    }

    /// <summary>Releases a reference, and clears the pointer; null is allowed.</summary>
    public static void Release<T>(ref T* com)
        where T : unmanaged
    {
        T* pointer = com;
        com = null;
        if (pointer is not null)
        {
            ((IUnknown*)pointer)->Release();
        }
    }

    /// <summary>Calls Windows.Foundation.IClosable.Close on an object that has it (a frame, a frame pool, a session), so that it lets go of what it holds now rather than when the last reference goes.</summary>
    public static void Close(void* com)
    {
        var closable = (IClosable*)Query(com, *(Guid*)TerraFX.Interop.Windows.Windows.__uuidof<IClosable>());
        if (closable is not null)
        {
            closable->Close();
            closable->Release();
        }
    }

    /// <summary>The slot <paramref name="index"/> of a vtable, as a function pointer to cast.</summary>
    internal static void* Slot(void* com, int index) => (*(void***)com)[index];
}

/// <summary>
/// IGraphicsCaptureItemInterop (windows.graphics.capture.interop.h), GraphicsCaptureItem's factory
/// for desktop programs: an item for a window, by its handle. TerraFX has it, but marks it as
/// needing Windows 10 21H1, where Windows 10 1903 has it.
/// </summary>
internal unsafe struct IGraphicsCaptureItemInterop
{
    public static readonly Guid Iid = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");

    public void** lpVtbl;

    /// <summary>A capture item for <paramref name="window"/>, as the interface <paramref name="iid"/>.</summary>
    public HRESULT CreateForWindow(HWND window, Guid* iid, void** result) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureItemInterop*, HWND, Guid*, void**, int>)lpVtbl[3])(Self, window, iid, result);

    private IGraphicsCaptureItemInterop* Self => (IGraphicsCaptureItemInterop*)Unsafe.AsPointer(ref this);
}

/// <summary>
/// IDirect3DDxgiInterfaceAccess (windows.graphics.directx.direct3d11.interop.h): the Direct3D 11
/// texture behind a frame's IDirect3DSurface. Declared here for the same reason as
/// <see cref="IGraphicsCaptureItemInterop"/>.
/// </summary>
internal unsafe struct IDirect3DDxgiInterfaceAccess
{
    public static readonly Guid Iid = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");

    public void** lpVtbl;

    /// <summary>The object behind the surface, as the interface <paramref name="iid"/> (ID3D11Texture2D).</summary>
    public HRESULT GetInterface(Guid* iid, void** result) =>
        ((delegate* unmanaged[MemberFunction]<IDirect3DDxgiInterfaceAccess*, Guid*, void**, int>)lpVtbl[3])(Self, iid, result);

    private IDirect3DDxgiInterfaceAccess* Self => (IDirect3DDxgiInterfaceAccess*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IGraphicsCaptureItem: what is captured, here a window.</summary>
internal unsafe struct IGraphicsCaptureItem
{
    public static readonly Guid Iid = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");

    public void** lpVtbl;

    /// <summary>The size of what is captured, in pixels, as it is now.</summary>
    public HRESULT get_Size(SizeInt32* value) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureItem*, SizeInt32*, int>)lpVtbl[7])(Self, value);

    /// <summary>Calls <paramref name="handler"/> when what is captured is gone (the window has closed), from a thread of Windows'.</summary>
    public HRESULT add_Closed(void* handler, EventRegistrationToken* token) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureItem*, void*, EventRegistrationToken*, int>)lpVtbl[8])(Self, handler, token);

    /// <summary>Stops calling a handler <see cref="add_Closed"/> gave.</summary>
    public HRESULT remove_Closed(EventRegistrationToken token) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureItem*, EventRegistrationToken, int>)lpVtbl[9])(Self, token);

    private IGraphicsCaptureItem* Self => (IGraphicsCaptureItem*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IDirect3D11CaptureFramePoolStatics2: makes a frame pool whose frames can be taken from any thread.</summary>
internal unsafe struct IDirect3D11CaptureFramePoolStatics2
{
    public static readonly Guid Iid = new("589b103f-6bbc-5df5-a991-02e28b3b66d5");

    public void** lpVtbl;

    /// <summary>A pool of <paramref name="buffers"/> textures of <paramref name="size"/> on <paramref name="device"/> (an IDirect3DDevice), that raises no events on any thread of its own.</summary>
    public HRESULT CreateFreeThreaded(IInspectable* device, DirectXPixelFormat format, int buffers, SizeInt32 size, IDirect3D11CaptureFramePool** result) =>
        ((delegate* unmanaged[MemberFunction]<IDirect3D11CaptureFramePoolStatics2*, IInspectable*, DirectXPixelFormat, int, SizeInt32, IDirect3D11CaptureFramePool**, int>)lpVtbl[6])(Self, device, format, buffers, size, result);

    private IDirect3D11CaptureFramePoolStatics2* Self => (IDirect3D11CaptureFramePoolStatics2*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IDirect3D11CaptureFramePool: where a capture's pictures arrive.</summary>
internal unsafe struct IDirect3D11CaptureFramePool
{
    public static readonly Guid Iid = new("24eb6d22-1975-422e-82e7-780dbd8ddf24");

    public void** lpVtbl;

    /// <summary>Makes the pool's textures again, of another size; frames already taken stay as they are.</summary>
    public HRESULT Recreate(IInspectable* device, DirectXPixelFormat format, int buffers, SizeInt32 size) =>
        ((delegate* unmanaged[MemberFunction]<IDirect3D11CaptureFramePool*, IInspectable*, DirectXPixelFormat, int, SizeInt32, int>)lpVtbl[6])(Self, device, format, buffers, size);

    /// <summary>The oldest frame not yet taken, or null (with success) when there is none.</summary>
    public HRESULT TryGetNextFrame(IDirect3D11CaptureFrame** result) =>
        ((delegate* unmanaged[MemberFunction]<IDirect3D11CaptureFramePool*, IDirect3D11CaptureFrame**, int>)lpVtbl[7])(Self, result);

    /// <summary>A session that captures <paramref name="item"/> into this pool, once it is started.</summary>
    public HRESULT CreateCaptureSession(IGraphicsCaptureItem* item, IGraphicsCaptureSession** result) =>
        ((delegate* unmanaged[MemberFunction]<IDirect3D11CaptureFramePool*, IGraphicsCaptureItem*, IGraphicsCaptureSession**, int>)lpVtbl[10])(Self, item, result);

    private IDirect3D11CaptureFramePool* Self => (IDirect3D11CaptureFramePool*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IDirect3D11CaptureFrame: one picture, in a texture of the pool, until it is closed.</summary>
internal unsafe struct IDirect3D11CaptureFrame
{
    public static readonly Guid Iid = new("fa50c623-38da-4b32-acf3-fa9734ad800e");

    public void** lpVtbl;

    /// <summary>The texture, as an IDirect3DSurface (which has <see cref="IDirect3DDxgiInterfaceAccess"/>).</summary>
    public HRESULT get_Surface(IInspectable** value) =>
        ((delegate* unmanaged[MemberFunction]<IDirect3D11CaptureFrame*, IInspectable**, int>)lpVtbl[6])(Self, value);

    /// <summary>
    /// The size of the picture: that of what was captured when it was taken, which may be smaller
    /// than the texture (then it is in its top-left corner) or larger (then it is cut to the texture).
    /// </summary>
    public HRESULT get_ContentSize(SizeInt32* value) =>
        ((delegate* unmanaged[MemberFunction]<IDirect3D11CaptureFrame*, SizeInt32*, int>)lpVtbl[8])(Self, value);

    private IDirect3D11CaptureFrame* Self => (IDirect3D11CaptureFrame*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IGraphicsCaptureSession: a capture, started once.</summary>
internal unsafe struct IGraphicsCaptureSession
{
    public static readonly Guid Iid = new("814e42a9-f70f-4ad7-939b-fddcc6eb880d");

    public void** lpVtbl;

    /// <summary>Starts capturing; the frames arrive in the pool from then on, until the session is closed.</summary>
    public HRESULT StartCapture() =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureSession*, int>)lpVtbl[6])(Self);

    private IGraphicsCaptureSession* Self => (IGraphicsCaptureSession*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IGraphicsCaptureSession2 (Windows 10 2004 on): whether the mouse pointer is in the pictures.</summary>
internal unsafe struct IGraphicsCaptureSession2
{
    public static readonly Guid Iid = new("2c39ae40-7d2e-5044-804e-8b6799d4cf9e");

    public void** lpVtbl;

    /// <summary>Puts the mouse pointer in the pictures (while it is over what is captured), or leaves it out.</summary>
    public HRESULT put_IsCursorCaptureEnabled(byte value) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureSession2*, byte, int>)lpVtbl[7])(Self, value);

    private IGraphicsCaptureSession2* Self => (IGraphicsCaptureSession2*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IGraphicsCaptureSession3 (Windows 11 and Windows Server 2022 on): whether Windows draws its border around what is captured.</summary>
internal unsafe struct IGraphicsCaptureSession3
{
    public static readonly Guid Iid = new("f2cdd966-22ae-5ea1-9596-3a289344c3be");

    public void** lpVtbl;

    /// <summary>Asks for the border (1) or none (0); none fails unless <see cref="IGraphicsCaptureAccessStatics"/> allowed it.</summary>
    public HRESULT put_IsBorderRequired(byte value) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureSession3*, byte, int>)lpVtbl[7])(Self, value);

    private IGraphicsCaptureSession3* Self => (IGraphicsCaptureSession3*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IGraphicsCaptureSessionStatics: whether Windows.Graphics.Capture works here at all.</summary>
internal unsafe struct IGraphicsCaptureSessionStatics
{
    public static readonly Guid Iid = new("2224a540-5974-49aa-b232-0882536f4cb5");

    public void** lpVtbl;

    /// <summary>Whether this PC and session can capture (not in some remote and virtual sessions).</summary>
    public HRESULT IsSupported(byte* result) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureSessionStatics*, byte*, int>)lpVtbl[6])(Self, result);

    private IGraphicsCaptureSessionStatics* Self => (IGraphicsCaptureSessionStatics*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Graphics.Capture.IGraphicsCaptureAccessStatics (Windows 11 and Windows Server 2022 on): asks for what a capture may do.</summary>
internal unsafe struct IGraphicsCaptureAccessStatics
{
    public static readonly Guid Iid = new("743ed370-06ec-5040-a58a-901f0f757095");

    public void** lpVtbl;

    /// <summary>Asks for <paramref name="kind"/> (<see cref="GraphicsCapture.BorderlessAccess"/>); the answer comes as an asynchronous operation, which has <see cref="IAsyncInfo"/>.</summary>
    public HRESULT RequestAccessAsync(int kind, IInspectable** operation) =>
        ((delegate* unmanaged[MemberFunction]<IGraphicsCaptureAccessStatics*, int, IInspectable**, int>)lpVtbl[6])(Self, kind, operation);

    private IGraphicsCaptureAccessStatics* Self => (IGraphicsCaptureAccessStatics*)Unsafe.AsPointer(ref this);
}

/// <summary>Windows.Foundation.IAsyncInfo: how far an asynchronous operation has got.</summary>
internal unsafe struct IAsyncInfo
{
    public static readonly Guid Iid = new("00000036-0000-0000-c000-000000000046");

    public void** lpVtbl;

    /// <summary>AsyncStatus: started (0), completed, canceled or failed.</summary>
    public HRESULT get_Status(int* status) =>
        ((delegate* unmanaged[MemberFunction]<IAsyncInfo*, int*, int>)lpVtbl[7])(Self, status);

    private IAsyncInfo* Self => (IAsyncInfo*)Unsafe.AsPointer(ref this);
}

/// <summary>
/// A handler for GraphicsCaptureItem.Closed (a TypedEventHandler&lt;GraphicsCaptureItem, Object&gt;),
/// made by hand as a COM object in native memory: when Windows calls it, it sets
/// <see cref="HasClosed"/>, which the capture reads when it next looks. It can be called from any
/// thread (it says it is agile), and lives until both the capture and Windows have let it go.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ItemClosedHandler
{
    /// <summary>The interface id of TypedEventHandler&lt;GraphicsCaptureItem, Object&gt;, as the header gives it.</summary>
    public static readonly Guid Iid = new("e9c610c0-a68c-5bd9-8021-8589346eeee2");

    private static readonly Guid IUnknownIid = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IAgileObjectIid = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
    private static readonly void** s_vtable = MakeVtable();

    private void** _vtable;
    private int _references;
    private int _closed;

    /// <summary>Whether Windows has said the item closed.</summary>
    public readonly bool HasClosed => Volatile.Read(ref Unsafe.AsRef(in _closed)) != 0;

    /// <summary>A new handler, with one reference, the caller's.</summary>
    public static ItemClosedHandler* Create()
    {
        var handler = (ItemClosedHandler*)NativeMemory.AllocZeroed((nuint)sizeof(ItemClosedHandler));
        handler->_vtable = s_vtable;
        handler->_references = 1;
        return handler;
    }

    private static void** MakeVtable()
    {
        var vtable = (void**)NativeMemory.Alloc((nuint)(4 * sizeof(void*)));
        vtable[0] = (delegate* unmanaged[MemberFunction]<ItemClosedHandler*, Guid*, void**, int>)&QueryInterface;
        vtable[1] = (delegate* unmanaged[MemberFunction]<ItemClosedHandler*, uint>)&AddRef;
        vtable[2] = (delegate* unmanaged[MemberFunction]<ItemClosedHandler*, uint>)&Release;
        vtable[3] = (delegate* unmanaged[MemberFunction]<ItemClosedHandler*, void*, void*, int>)&Invoke;
        return vtable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int QueryInterface(ItemClosedHandler* self, Guid* iid, void** result)
    {
        if (*iid == Iid || *iid == IUnknownIid || *iid == IAgileObjectIid)
        {
            Interlocked.Increment(ref self->_references);
            *result = self;
            return S.S_OK;
        }

        *result = null;
        return E.E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static uint AddRef(ItemClosedHandler* self) => (uint)Interlocked.Increment(ref self->_references);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static uint Release(ItemClosedHandler* self)
    {
        int left = Interlocked.Decrement(ref self->_references);
        if (left == 0)
        {
            NativeMemory.Free(self);
        }

        return (uint)left;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int Invoke(ItemClosedHandler* self, void* sender, void* args)
    {
        Volatile.Write(ref self->_closed, 1);
        return S.S_OK;
    }
}
