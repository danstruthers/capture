using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Tests;

/// <summary>
/// Devices and textures for the GPU path's tests: WARP, Windows' software rasterizer, where a test
/// needs no video processor (it gives the same answer on every machine), and the default graphics
/// adapter where it does (<see cref="Needs.VideoProcessor"/>).
/// </summary>
internal static unsafe class TestGpu
{
    /// <summary>A WARP device, as the HDR conversion's tests use.</summary>
    public static GpuDevice Warp() =>
        GpuDevice.TryCreateWarp(out string reason) ?? throw new InvalidOperationException($"No WARP device: {reason}.");

    /// <summary>A device on the default graphics adapter, which has a video processor where the test needs one.</summary>
    public static GpuDevice Hardware() =>
        GpuDevice.TryCreate(null, out string reason) ?? throw new InvalidOperationException($"No Direct3D device: {reason}.");

    /// <summary>A texture holding <paramref name="bytes"/> (four a pixel, rows <paramref name="width"/> pixels long), for the caller to release.</summary>
    public static ID3D11Texture2D* Upload(GpuDevice device, byte[] bytes, int width, int height, DXGI_FORMAT format = DXGI_FORMAT_B8G8R8A8_UNORM)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
        };
        ID3D11Texture2D* texture = null;
        fixed (byte* data = bytes)
        {
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data, SysMemPitch = (uint)width * 4 };
            HResults.Check(device.Device->CreateTexture2D(&desc, &initial, &texture), "create a test texture");
        }

        return texture;
    }

    /// <summary>A texture's bytes, four a pixel, rows without padding.</summary>
    public static byte[] Read(GpuDevice device, ID3D11Texture2D* texture)
    {
        D3D11_TEXTURE2D_DESC desc = default;
        texture->GetDesc(&desc);
        int rows = desc.Format == DXGI_FORMAT_NV12 ? (int)desc.Height * 3 / 2 : (int)desc.Height;
        int rowBytes = desc.Format == DXGI_FORMAT_NV12 ? (int)desc.Width : (int)desc.Width * 4;
        desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;
        ID3D11Texture2D* staging = null;
        HResults.Check(device.Device->CreateTexture2D(&desc, null, &staging), "create a test staging texture");
        try
        {
            using (device.Lock())
            {
                device.Context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)texture);
                D3D11_MAPPED_SUBRESOURCE mapped = default;
                HResults.Check(device.Context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "read a test texture");
                byte[] bytes = new byte[rows * rowBytes];
                for (int y = 0; y < rows; y++)
                {
                    new ReadOnlySpan<byte>((byte*)mapped.pData + (y * mapped.RowPitch), rowBytes).CopyTo(bytes.AsSpan(y * rowBytes));
                }

                device.Context->Unmap((ID3D11Resource*)staging, 0);
                return bytes;
            }
        }
        finally
        {
            Com.Release(staging);
        }
    }

    /// <summary>The bytes a sample holds, read back if it is a surface.</summary>
    public static byte[] Bytes(IMFSample* sample) => Mf.Read(sample, (data, length) => new ReadOnlySpan<byte>(data, length).ToArray());

    /// <summary>A picture of noise, the same for the same seed, with every fourth byte (X) <paramref name="alpha"/> as a duplicated screen has it.</summary>
    public static byte[] Noise(int width, int height, int seed, byte alpha = 0xFF)
    {
        var random = new Random(seed);
        byte[] bytes = new byte[width * height * 4];
        random.NextBytes(bytes);
        for (int i = 3; i < bytes.Length; i += 4)
        {
            bytes[i] = alpha;
        }

        return bytes;
    }

    /// <summary>The first difference between two pictures of four bytes a pixel, for an assertion's message; null when they are the same.</summary>
    public static string? FirstDifference(byte[] expected, byte[] actual, int width)
    {
        if (expected.Length != actual.Length)
        {
            return $"{actual.Length} bytes, not {expected.Length}";
        }

        int at = expected.AsSpan().CommonPrefixLength(actual);
        if (at == expected.Length)
        {
            return null;
        }

        int differing = 0;
        for (int i = at; i < expected.Length; i++)
        {
            differing += expected[i] != actual[i] ? 1 : 0;
        }

        return $"{differing} bytes differ, the first at pixel ({at / 4 % width}, {at / 4 / width}) byte {at % 4}: {actual[at]}, not {expected[at]}";
    }
}
