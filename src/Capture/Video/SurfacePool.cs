using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Video;

/// <summary>
/// The NV12 textures a stream hands its H.264 encoder on the GPU path, each in a sample of its own
/// (<see cref="Take"/>). The encoder keeps a sample (and with it the texture) for as long as it
/// needs: it may hold several while the next picture is converted, and a picture that repeats
/// shares the sample's texture. So a texture is used again only once nothing holds it but the pool,
/// which its reference count says: never one that a sample, or anything that took a sample's
/// buffer, still references. Up to <see cref="MaxSurfaces"/> are made, as they are needed.
/// <para>Threads: any; the capture thread and the H.264 thread both take samples.</para>
/// </summary>
internal sealed unsafe class SurfacePool : IDisposable
{
    /// <summary>The most textures a stream has: when every one is held, the picture is dropped, as for an encoder that cannot keep up.</summary>
    public const int MaxSurfaces = 10;

    private readonly object _lock = new();
    private readonly GpuDevice _device;
    private readonly int _width;
    private readonly int _height;
    private readonly List<nint> _textures = [];
    private uint _bindFlags;
    private bool _disposed;

    /// <param name="bindFlags">What the textures are bound as besides a render target (the video processor's output): what an encoder asks for (MF_SA_D3D11_BINDFLAGS).</param>
    public SurfacePool(GpuDevice device, int width, int height, uint bindFlags = 0)
    {
        _device = device;
        _width = width;
        _height = height;
        _bindFlags = bindFlags | (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET;
    }

    /// <summary>The device the textures are on.</summary>
    public GpuDevice Device => _device;

    /// <summary>How many textures it has made, and holds.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _textures.Count;
            }
        }
    }

    /// <summary>
    /// A new sample around a texture nothing else holds, with the time and duration given; its
    /// texture, for the caller to write the picture into before handing the sample on. Null when
    /// every texture is held and there are <see cref="MaxSurfaces"/>. The caller owns the sample.
    /// </summary>
    public IMFSample* Take(long time, long duration, out ID3D11Texture2D* texture)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            texture = null;
            foreach (nint candidate in _textures)
            {
                if (!IsHeld((ID3D11Texture2D*)candidate))
                {
                    texture = (ID3D11Texture2D*)candidate;
                    break;
                }
            }

            if (texture is null)
            {
                if (_textures.Count >= MaxSurfaces)
                {
                    return null;
                }

                texture = Create();
                _textures.Add((nint)texture);
            }

            // Made under the lock: from here the sample marks the texture as held.
            return Mf.CreateSurfaceSample(texture, time, duration);
        }
    }

    /// <summary>
    /// Makes sure that textures made from now on are also bound as <paramref name="bindFlags"/>
    /// (a new encoder may ask for others); those made before are let go, and freed once nothing holds them.
    /// </summary>
    public void Require(uint bindFlags)
    {
        lock (_lock)
        {
            if ((_bindFlags & bindFlags) == bindFlags)
            {
                return;
            }

            _bindFlags |= bindFlags;
            ReleaseAll();
        }
    }

    /// <summary>
    /// Whether anything but the pool holds <paramref name="texture"/>: a sample, or a buffer taken
    /// from one, each holds a reference of its own (views made on it do not count).
    /// </summary>
    internal static bool IsHeld(ID3D11Texture2D* texture)
    {
        uint references = ((IUnknown*)texture)->AddRef();
        ((IUnknown*)texture)->Release();
        return references > 2; // the pool's, and the one just taken
    }

    /// <summary>Lets go of the textures; any a sample still holds lives until that is released.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            ReleaseAll();
        }
    }

    private void ReleaseAll()
    {
        foreach (nint texture in _textures)
        {
            Com.Release((ID3D11Texture2D*)texture);
        }

        _textures.Clear();
    }

    private ID3D11Texture2D* Create()
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = _bindFlags,
        };
        ID3D11Texture2D* texture = null;
        HResults.Check(_device.Device->CreateTexture2D(&desc, null, &texture), "create an NV12 texture for the encoder");
        return texture;
    }
}
