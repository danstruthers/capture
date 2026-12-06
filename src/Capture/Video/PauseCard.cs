using System.Runtime.InteropServices;

namespace Capture.Video;

/// <summary>
/// The picture a stream shows while the recording is paused: the last picture taken before the
/// pause, with the redactions on it, darkened, with "PAUSED" and the reason across it; plain black
/// with the text when there was no picture yet. Never anything captured during the pause, and never
/// anything redacted.
/// <para>Threads: the pipeline's capture thread only.</para>
/// </summary>
internal sealed unsafe class PauseCard : IDisposable
{
    /// <summary>What the card says across it, above the reason; a screen paused on its own has it on its box too.</summary>
    public const string Title = "PAUSED";

    // What is left of the picture's brightness, out of 256: dark enough for white text to stand out.
    private const int Dimmed = 77;

    private readonly int _width;
    private readonly int _height;
    private readonly nuint _size;
    private byte* _background; // the darkened picture, without text
    private byte* _pixels;      // the card
    private int _maskVersion;
    private bool _warned;

    /// <param name="width">The pictures' width; they are top-down BGRX, <c>width * 4</c> bytes a row.</param>
    public PauseCard(int width, int height)
    {
        _width = width;
        _height = height;
        _size = (nuint)width * (nuint)height * 4;
        _background = (byte*)NativeMemory.Alloc(_size);
        _pixels = (byte*)NativeMemory.Alloc(_size);
    }

    /// <summary>The reason on the card shown now; null when the picture is shown, not the card.</summary>
    public PauseReason? Showing { get; private set; }

    /// <summary>The card: top-down BGRX, the size of the pictures. Valid while <see cref="Showing"/>.</summary>
    public IntPtr Pixels => (IntPtr)_pixels;

    /// <summary>
    /// Shows the card for <paramref name="reason"/>. A pause that has just begun takes the picture
    /// <paramref name="source"/> has now (the last one captured: it is not asked for a new one), with
    /// <paramref name="redactions"/> painted over it; so does a card whose redactions changed.
    /// Returns whether the card differs from what was shown before, so that it has to be sent.
    /// </summary>
    public bool Show(PauseReason reason, IFrameSource source, RedactionMask? redactions = null)
    {
        int maskVersion = redactions?.Version ?? 0;
        bool newBackground = Showing is null || maskVersion != _maskVersion;
        if (Showing == reason && !newBackground)
        {
            return false;
        }

        if (newBackground)
        {
            _maskVersion = maskVersion;
            if (source.HasPicture && (nuint)source.SizeInBytes == _size)
            {
                NativeMemory.Copy((void*)source.Pixels, _background, _size);
                redactions?.Paint(_background);
                Darken(_background, _size);
            }
            else
            {
                NativeMemory.Clear(_background, _size);
            }
        }

        NativeMemory.Copy(_background, _pixels, _size);
        if (!Write(_pixels, _width, _height, Title, reason.Label()) && !_warned)
        {
            _warned = true;
            Log.Warn($"The PAUSED card's text could not be drawn ({_width}x{_height}); paused streams show the darkened picture without it.");
        }

        Showing = reason;
        return true;
    }

    /// <summary>Goes back to the picture. Returns whether the card was showing, so that the next picture has to be sent in full.</summary>
    public bool Hide()
    {
        bool was = Showing is not null;
        Showing = null;
        return was;
    }

    public void Dispose()
    {
        NativeMemory.Free(_background);
        NativeMemory.Free(_pixels);
        _background = null;
        _pixels = null;
    }

    private static void Darken(byte* pixels, nuint size)
    {
        for (nuint i = 0; i < size; i++)
        {
            pixels[i] = (byte)(pixels[i] * Dimmed >> 8);
        }
    }

    /// <summary>
    /// Writes <paramref name="title"/> in large white letters across the middle of the picture,
    /// and <paramref name="detail"/> smaller beneath it. Returns false if GDI could not draw them.
    /// </summary>
    internal static bool Write(byte* pixels, int width, int height, string title, string detail)
    {
        // "PAUSED" is about four letter-heights wide in a bold face: sized to fit narrow pictures too.
        int titleHeight = Math.Max(8, Math.Min(height / 7, width / 5));
        int detailHeight = Math.Max(6, titleHeight / 2);
        return TextOverlay.Write(pixels, width, height, new TextLine(title, titleHeight, Bold: true), new TextLine(detail, detailHeight, Bold: false));
    }
}
