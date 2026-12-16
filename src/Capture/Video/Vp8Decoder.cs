using System.Runtime.InteropServices;
using Capture.Interop;

namespace Capture.Video;

/// <summary>
/// Decodes VP8 frames (as a browser sends its camera) with the libvpx the capture client encodes
/// VP8 with (<see cref="Vpx"/>), into BGRA pictures (<see cref="YuvToBgra"/>). A frame libvpx
/// cannot decode, such as one that follows on from a frame that never came, throws
/// <see cref="InvalidDataException"/>; frames after it decode again from the next key frame. Not
/// thread-safe: one caller's frames come one at a time.
/// </summary>
internal sealed unsafe class Vp8Decoder : IDisposable
{
    private Vpx.CodecContext* _context;

    /// <summary>Starts libvpx's VP8 decoder. Throws <see cref="InvalidOperationException"/> if it cannot (no vpx.dll beside the program, say).</summary>
    public Vp8Decoder()
    {
        _context = (Vpx.CodecContext*)NativeMemory.AllocZeroed((nuint)sizeof(Vpx.CodecContext));
        var config = new Vpx.DecoderConfig { threads = 1 };
        int error = Vpx.vpx_codec_dec_init_ver(_context, Vpx.vpx_codec_vp8_dx(), &config, 0, Vpx.DecoderAbiVersion);
        if (error != Vpx.Ok)
        {
            NativeMemory.Free(_context);
            _context = null;
            Vpx.Check(error, "Starting the VP8 decoder");
        }
    }

    /// <summary>The frame's picture; null if it has none to show (libvpx gives none for a frame that only updates its references).</summary>
    public DecodedPicture? Decode(ReadOnlySpan<byte> frame)
    {
        ObjectDisposedException.ThrowIf(_context is null, this);
        if (frame.IsEmpty)
        {
            throw new InvalidDataException("An empty VP8 frame.");
        }

        fixed (byte* data = frame)
        {
            int error = Vpx.vpx_codec_decode(_context, data, (uint)frame.Length, 0, 0);
            if (error != Vpx.Ok)
            {
                throw new InvalidDataException($"The VP8 frame could not be decoded: {Vpx.Describe(error, _context)}.");
            }
        }

        DecodedPicture? picture = null;
        nint iterator = 0;
        for (Vpx.Image* image; (image = Vpx.vpx_codec_get_frame(_context, &iterator)) is not null;)
        {
            if (image->fmt != Vpx.ImageFormatI420)
            {
                throw new InvalidDataException($"The VP8 decoder gave a picture in format 0x{image->fmt:x}, not I420.");
            }

            int width = (int)image->d_w;
            int height = (int)image->d_h;
            byte[] bgra = new byte[width * height * 4];
            YuvToBgra.FromI420(image->planeY, image->strideY, image->planeU, image->strideU, image->planeV, image->strideV, width, height, bgra);
            picture = new DecodedPicture(width, height, bgra);
        }

        return picture;
    }

    public void Dispose()
    {
        if (_context is not null)
        {
            Vpx.vpx_codec_destroy(_context);
            NativeMemory.Free(_context);
            _context = null;
        }
    }
}
