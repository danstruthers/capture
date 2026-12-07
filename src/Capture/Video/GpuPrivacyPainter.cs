using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Video;

/// <summary>
/// Paints what <see cref="StreamPrivacy"/> paints over a picture, on the GPU, for the kinds of
/// paint the GPU path takes (<see cref="GpuPathRules.PaintedOnGpu"/>): the blank boxes, then the
/// camera's inset, in the order and at the places the CPU paints them. Each is a copy of pixels the
/// CPU drew once (a box's when it was made, the inset's when the camera's picture changed), uploaded
/// once and then copied over each picture, so what it paints is byte for byte what the CPU paints.
/// The picture it is given is left as it is: it paints a copy (<see cref="Paint"/>).
/// <para>Threads: the capture thread, inside the device's lock (<see cref="GpuDevice.Lock"/>).</para>
/// </summary>
internal sealed unsafe class GpuPrivacyPainter : IDisposable
{
    private readonly GpuDevice _device;
    private readonly int _width;
    private readonly int _height;
    private readonly Dictionary<byte[], nint> _boxes = new(ReferenceEqualityComparer.Instance); // by the pixels drawn for the box
    private ID3D11Texture2D* _painted;
    private ID3D11Texture2D* _inset;
    private DesktopRect _insetRect;
    private int _insetVersion;

    /// <summary>Paints over pictures <paramref name="width"/> by <paramref name="height"/> on <paramref name="device"/>.</summary>
    public GpuPrivacyPainter(GpuDevice device, int width, int height)
    {
        _device = device;
        _width = width;
        _height = height;
    }

    /// <summary>
    /// <paramref name="picture"/> with what <paramref name="paint"/> says painted over it: the
    /// picture itself when that is nothing, otherwise a copy of it with the paint. Throws for a kind
    /// of paint it does not paint: <see cref="GpuPathRules"/> sends such pictures down the CPU path.
    /// </summary>
    /// <param name="paint">What the picture needs (<see cref="StreamPrivacy.PaintFor"/>), worked out for this picture.</param>
    /// <param name="mask">The stream's boxes, placed for this picture; null for none.</param>
    /// <param name="inset">The stream's camera inset; null for none.</param>
    public ID3D11Texture2D* Paint(ID3D11Texture2D* picture, PrivacyPaint paint, RedactionMask? mask, InsetPainter? inset)
    {
        if (!GpuPathRules.AllPaintedOnGpu(paint))
        {
            throw new InvalidOperationException($"The GPU path does not paint {paint}.");
        }

        if (paint == PrivacyPaint.None)
        {
            ForgetBoxesBut([]);
            return picture;
        }

        EnsurePainted();
        ID3D11DeviceContext* context = _device.Context;
        context->CopyResource((ID3D11Resource*)_painted, (ID3D11Resource*)picture);

        var used = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        if (paint.HasFlag(PrivacyPaint.BlankBoxes) && mask is not null)
        {
            foreach ((DesktopRect rect, byte[] pixels) in mask.BlankBoxes)
            {
                used.Add(pixels);
                CopyOver(BoxTexture(rect, pixels), rect);
            }
        }

        ForgetBoxesBut(used);
        if (paint.HasFlag(PrivacyPaint.Inset) && inset is { Showing: true })
        {
            CopyOver(InsetTexture(inset), inset.Rect);
        }

        return _painted;
    }

    /// <summary>Releases the painted copy and the uploaded boxes and inset.</summary>
    public void Dispose()
    {
        ForgetBoxesBut([]);
        Com.Release(ref _inset);
        Com.Release(ref _painted);
    }

    private void CopyOver(ID3D11Texture2D* texture, DesktopRect rect)
    {
        var box = GpuComposer.Box(new DesktopRect(0, 0, rect.Width, rect.Height));
        _device.Context->CopySubresourceRegion((ID3D11Resource*)_painted, 0, (uint)rect.Left, (uint)rect.Top, 0, (ID3D11Resource*)texture, 0, &box);
    }

    /// <summary>A box's pixels on the GPU: uploaded the first time it is painted, kept while it is painted (moves included).</summary>
    private ID3D11Texture2D* BoxTexture(DesktopRect rect, byte[] pixels)
    {
        if (!_boxes.TryGetValue(pixels, out nint texture))
        {
            texture = (nint)Upload(rect.Width, rect.Height, pixels);
            _boxes[pixels] = texture;
        }

        return (ID3D11Texture2D*)texture;
    }

    /// <summary>The inset's pixels on the GPU, uploaded again whenever the camera's picture changed.</summary>
    private ID3D11Texture2D* InsetTexture(InsetPainter inset)
    {
        DesktopRect rect = inset.Rect;
        if (_inset is null || _insetRect.Width != rect.Width || _insetRect.Height != rect.Height)
        {
            Com.Release(ref _inset);
            _inset = Upload(rect.Width, rect.Height, inset.Pixels);
        }
        else if (_insetVersion != inset.Version)
        {
            fixed (byte* pixels = inset.Pixels)
            {
                _device.Context->UpdateSubresource((ID3D11Resource*)_inset, 0, null, pixels, (uint)rect.Width * 4, 0);
            }
        }

        _insetRect = rect;
        _insetVersion = inset.Version;
        return _inset;
    }

    private ID3D11Texture2D* Upload(int width, int height, byte[] pixels)
    {
        var desc = Desc(width, height, D3D11_USAGE.D3D11_USAGE_DEFAULT, 0);
        ID3D11Texture2D* texture = null;
        fixed (byte* data = pixels)
        {
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data, SysMemPitch = (uint)width * 4 };
            HResults.Check(_device.Device->CreateTexture2D(&desc, &initial, &texture), "upload a redaction to the GPU");
        }

        return texture;
    }

    private void EnsurePainted()
    {
        if (_painted is not null)
        {
            return;
        }

        // An input of the video processor, as the picture itself is.
        var desc = Desc(_width, _height, D3D11_USAGE.D3D11_USAGE_DEFAULT, (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE));
        ID3D11Texture2D* painted = null;
        HResults.Check(_device.Device->CreateTexture2D(&desc, null, &painted), "create the painted picture");
        _painted = painted;
    }

    /// <summary>Lets go of the uploaded boxes no longer painted.</summary>
    private void ForgetBoxesBut(HashSet<byte[]> used)
    {
        foreach (byte[] pixels in _boxes.Keys.Where(pixels => !used.Contains(pixels)).ToList())
        {
            Com.Release((ID3D11Texture2D*)_boxes[pixels]);
            _boxes.Remove(pixels);
        }
    }

    private static D3D11_TEXTURE2D_DESC Desc(int width, int height, D3D11_USAGE usage, uint bindFlags) => new()
    {
        Width = (uint)width,
        Height = (uint)height,
        MipLevels = 1,
        ArraySize = 1,
        Format = DXGI_FORMAT_B8G8R8A8_UNORM,
        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
        Usage = usage,
        BindFlags = bindFlags,
    };
}
