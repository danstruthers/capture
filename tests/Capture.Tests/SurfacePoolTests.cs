using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>
/// The NV12 textures the GPU path hands its encoder (<see cref="SurfacePool"/>): a texture that a
/// sample, or anything that took a sample's buffer, still holds is never written into again.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class SurfacePoolTests : IDisposable
{
    private readonly GpuDevice _device = TestGpu.Hardware();

    public void Dispose() => _device.Dispose();

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void A_texture_a_sample_holds_is_not_taken_again_until_the_sample_is_released()
    {
        using var pool = new SurfacePool(_device, 64, 64);
        IMFSample* first = pool.Take(0, 1, out ID3D11Texture2D* firstTexture);
        IMFSample* second = pool.Take(1, 1, out ID3D11Texture2D* secondTexture);
        Assert.True(firstTexture != secondTexture, "a texture a sample holds was taken again");
        Assert.True(Mf.IsSurface(first));
        Assert.Equal(2, pool.Count);

        Com.Release(first);
        IMFSample* third = pool.Take(2, 1, out ID3D11Texture2D* thirdTexture);
        Assert.True(thirdTexture == firstTexture, "a texture nothing holds was not used again");
        Assert.Equal(2, pool.Count);

        Com.Release(second);
        Com.Release(third);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void A_buffer_taken_from_a_sample_holds_its_texture_too()
    {
        using var pool = new SurfacePool(_device, 64, 64);
        IMFSample* sample = pool.Take(0, 1, out ID3D11Texture2D* texture);

        // As a repeated picture, or the live encoder's copy, shares the sample's buffer.
        IMFSample* repeat = Mf.ShareBuffer(sample, 1, 1);
        Com.Release(sample);
        IMFSample* other = pool.Take(2, 1, out ID3D11Texture2D* otherTexture);
        Assert.True(otherTexture != texture, "a texture a shared buffer holds was taken again");

        Com.Release(repeat);
        IMFSample* again = pool.Take(3, 1, out ID3D11Texture2D* againTexture);
        Assert.True(againTexture == texture);
        Com.Release(other);
        Com.Release(again);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void When_every_texture_is_held_there_is_none_to_take()
    {
        using var pool = new SurfacePool(_device, 64, 64);
        var held = new List<nint>();
        for (int i = 0; i < SurfacePool.MaxSurfaces; i++)
        {
            IMFSample* sample = pool.Take(i, 1, out _);
            Assert.True(sample is not null);
            held.Add((nint)sample);
        }

        Assert.True(pool.Take(99, 1, out ID3D11Texture2D* none) is null && none is null, "a texture was taken beyond the most there may be");

        Com.Release((IMFSample*)held[3]);
        IMFSample* freed = pool.Take(100, 1, out _);
        Assert.True(freed is not null);
        Com.Release(freed);
        foreach (nint sample in held.Where((_, i) => i != 3))
        {
            Com.Release((IMFSample*)sample);
        }
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void The_encoder_lets_go_of_each_texture_once_it_has_encoded_it()
    {
        using var pool = new SurfacePool(_device, TestFrames.Width, TestFrames.Height);
        using var converter = TestFrames.Nv12Converter();
        int encoded = 0;
        using (H264Encoder encoder = H264Encoders.CreateSoftware(TestFrames.Config))
        {
            encoder.FrameEncoded += _ => encoded++;
            for (int i = 0; i < 30; i++)
            {
                IMFSample* bgrx = TestFrames.Create(i);
                IMFSample* nv12 = converter.Convert(bgrx, TestFrames.TimeOf(i), TestFrames.Config.FrameDuration);
                IMFSample* surface = pool.Take(TestFrames.TimeOf(i), TestFrames.Config.FrameDuration, out _);
                Mf.Read(nv12, (data, length) =>
                {
                    Mf.CopyInto(surface, data, length);
                    return 0;
                });
                Com.Release(nv12);
                Com.Release(bgrx);
                encoder.Encode(surface); // takes it, and reads it back
            }
        }

        // A texture or two was all it ever needed: each was free again once the encoder had encoded it.
        Assert.True(encoded > 20, $"only {encoded} frames came out");
        Assert.InRange(pool.Count, 1, 3);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void Textures_are_bound_as_an_encoder_asks_from_then_on()
    {
        using var pool = new SurfacePool(_device, 64, 64);
        IMFSample* before = pool.Take(0, 1, out ID3D11Texture2D* plain);
        Assert.Equal((uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET, BindFlags(plain));

        pool.Require((uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        IMFSample* after = pool.Take(1, 1, out ID3D11Texture2D* bound);
        Assert.True(bound != plain);
        Assert.Equal((uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE), BindFlags(bound));
        Assert.Equal(1, pool.Count); // the one made before was let go; the sample still holds it

        Com.Release(before);
        Com.Release(after);
    }

    private static uint BindFlags(ID3D11Texture2D* texture)
    {
        D3D11_TEXTURE2D_DESC desc = default;
        texture->GetDesc(&desc);
        return desc.BindFlags;
    }
}
