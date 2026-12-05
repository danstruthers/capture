using System.Runtime.InteropServices;
using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// What one stream may show: its picture with the redactions over it, or the PAUSED card. It owns
/// the stream's redaction mask (a screen stream's; a camera has none) and its card, and keeps the
/// rules between them in one place:
/// <list type="bullet">
/// <item>The stream is paused when the recording is, when every screen in it is paused on its own,
/// or (the camera) when the camera is: in that order, the first reason is the one shown.</item>
/// <item>While paused, the source is not read; the card is made from the last picture read, with
/// the boxes over it, and a screen read during its own pause stays covered there too
/// (<see cref="RedactionMask"/>).</item>
/// <item>Every copy the encoders get has the boxes painted over it; a blurred box is worked out
/// once per picture, however many encoders take it.</item>
/// </list>
/// <para>Threads: the pipeline's capture thread only.</para>
/// </summary>
internal sealed unsafe class StreamPrivacy : IDisposable
{
    private readonly IFrameSource _source;
    private readonly PauseTimeline? _pauses;
    private readonly Privacy? _privacy;
    private readonly RedactionMask? _mask;
    private readonly PauseCard _card;
    private readonly Action<IntPtr>? _paint;

    // With a blurred box, the picture with the boxes over it, made once for every copy of it.
    private byte* _painted;
    private long _paintedFor = long.MinValue;

    /// <param name="source">The stream's source; it stays the pipeline's.</param>
    /// <param name="pauses">When the recording is paused.</param>
    /// <param name="privacy">The redactions and what is paused on its own; null for none of either.</param>
    public StreamPrivacy(IFrameSource source, PauseTimeline? pauses, Privacy? privacy)
    {
        _source = source;
        _pauses = pauses;
        _privacy = privacy;
        if (privacy is not null && source is IScreenSource screen)
        {
            _mask = RedactionMask.For(screen.Area, source.Width, source.Height);
            _paint = pixels => _mask.Paint((byte*)pixels);
        }

        _card = new PauseCard(source.Width, source.Height);
    }

    /// <summary>The boxes over the stream's pictures, for tests; null for a camera.</summary>
    internal RedactionMask? Mask => _mask;

    /// <summary>Whether the PAUSED card is what the stream shows now.</summary>
    public bool ShowingCard => _card.Showing is not null;

    /// <summary>
    /// Works out what the stream shows at <paramref name="now"/> (session time): the reason it is
    /// paused, or null when it shows its picture. Sets <paramref name="changed"/> when what it shows
    /// differs from before (a new card, the card gone, or other boxes over the picture), so that
    /// the next picture has to be sent in full.
    /// </summary>
    public PauseReason? Decide(long now, out bool changed)
    {
        ScreenPrivacy? screens = _mask is not null ? _privacy!.Screens : null;
        bool boxesChanged = screens is not null && _mask!.Update(screens);
        PauseReason? paused = _pauses?.At(now)
            ?? (screens is not null ? _mask!.PausedFor(screens) : null)
            ?? (_source.Kind == SourceKind.Camera ? _privacy?.Camera : null);

        // The card takes the last picture read when it is first shown, with the boxes over it.
        changed = paused is { } reason ? _card.Show(reason, _source, _mask) : _card.Hide() | boxesChanged;
        return paused;
    }

    /// <summary>
    /// A sample with a copy of what the stream shows now: the card, or the picture just read with
    /// the boxes painted over it. The caller owns it; the source reuses its buffer for the next picture.
    /// </summary>
    /// <param name="timestamp">The picture's time, which also tells one picture from the next.</param>
    public IMFSample* Copy(long timestamp, long duration)
    {
        int size = _source.SizeInBytes;
        if (_card.Showing is not null)
        {
            return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_card.Pixels, size), timestamp, duration);
        }

        if (_mask is not { IsEmpty: false } mask)
        {
            return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_source.Pixels, size), timestamp, duration);
        }

        if (!mask.HasBlur)
        {
            // Blank boxes are copied in: as quick as copying the picture, so done for each copy.
            return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_source.Pixels, size), timestamp, duration, _paint);
        }

        // A blur is worked out from the picture under it: once for this picture, then copied.
        if (_paintedFor != timestamp)
        {
            _painted = _painted is null ? (byte*)NativeMemory.Alloc((nuint)size) : _painted;
            NativeMemory.Copy((void*)_source.Pixels, _painted, (nuint)size);
            mask.Paint(_painted);
            _paintedFor = timestamp;
        }

        return Mf.CreateSample(new ReadOnlySpan<byte>(_painted, size), timestamp, duration);
    }

    public void Dispose()
    {
        _card.Dispose();
        NativeMemory.Free(_painted);
        _painted = null;
    }
}
