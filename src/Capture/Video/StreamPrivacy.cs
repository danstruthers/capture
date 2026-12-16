using System.Runtime.InteropServices;
using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// Everything <see cref="StreamPrivacy"/> does to a picture, each kind on its own: what a picture
/// needs painted (<see cref="StreamPrivacy.PaintFor"/>). Where it can be painted is decided from
/// this, for each kind (<see cref="GpuPathRules"/>), so every way StreamPrivacy changes a picture
/// has to be a value here; a picture that needs none of them is sent as it was read.
/// </summary>
[Flags]
internal enum PrivacyPaint
{
    /// <summary>Nothing: the picture as it was read.</summary>
    None = 0,

    /// <summary>The PAUSED card, in place of the picture.</summary>
    Card = 1,

    /// <summary>Boxes of one colour over it: blank redactions, and the PAUSED box over a screen paused on its own.</summary>
    BlankBoxes = 2,

    /// <summary>Redactions that blur what is under them.</summary>
    BlurredBoxes = 4,

    /// <summary>The first camera's inset, over the boxes (--camera-inset).</summary>
    Inset = 8,
}

/// <summary>
/// What one stream may show: its picture with the redactions over it, or the PAUSED card. It owns
/// the stream's redaction mask (a screen stream's; a camera has none) and its card, and keeps the
/// rules between them in one place:
/// <list type="bullet">
/// <item>The stream is paused when the recording is, when every screen in it is paused on its own,
/// or (a camera) when the cameras are: in that order, the first reason is the one shown.</item>
/// <item>While paused, the source is not read; the card is made from the last picture read, with
/// the boxes over it, and a screen read during its own pause stays covered there too
/// (<see cref="RedactionMask"/>).</item>
/// <item>Every copy the encoders get has the boxes painted over it, placed where that picture shows
/// their part of the desktop (a window's stream moves them with the window); a blurred box is
/// worked out once per picture, however many encoders take it.</item>
/// <item>With --camera-inset, a stream of the screens paints the first camera's inset over the boxes
/// (<see cref="InsetPainter"/>), but not over its card; that camera's stream puts what it shows,
/// its picture or its own card, in the inset for them (<see cref="ShowInInset"/>).</item>
/// </list>
/// <para>Threads: the pipeline's capture thread only.</para>
/// </summary>
internal sealed unsafe class StreamPrivacy : IDisposable
{
    private readonly IFrameSource _source;
    private readonly IScreenSource? _screen;
    private readonly PauseTimeline? _pauses;
    private readonly Privacy? _privacy;
    private readonly RedactionMask? _mask;
    private readonly PauseCard _card;
    private readonly InsetPainter? _insetPainter; // a stream of the screens': the camera's inset over it
    private readonly CameraInset? _insetShown;    // the camera's: where what it shows goes for the insets
    private readonly Action<IntPtr> _paint;

    // With a blurred box, the picture with the boxes over it, made once for every copy of it.
    private byte* _painted;
    private long _paintedFor = long.MinValue;

    /// <param name="source">The stream's source; it stays the pipeline's.</param>
    /// <param name="pauses">When the recording is paused.</param>
    /// <param name="privacy">The redactions and what is paused on its own; null for none of either.</param>
    /// <param name="inset">
    /// With --camera-inset: for a stream of the screens, the camera picture it paints in its
    /// corner; for the first camera's stream, where it puts what it shows for them. Null for no inset (and for the other cameras).
    /// </param>
    public StreamPrivacy(IFrameSource source, PauseTimeline? pauses, Privacy? privacy, CameraInset? inset = null)
    {
        _source = source;
        _pauses = pauses;
        _privacy = privacy;
        _screen = source as IScreenSource;
        if (privacy is not null && _screen is not null)
        {
            _mask = RedactionMask.For(_screen.Area, source.Width, source.Height);
        }

        if (_screen is not null)
        {
            _insetPainter = inset?.PainterFor(source.Width, source.Height);
        }
        else if (source.Kind == SourceKind.Camera)
        {
            _insetShown = inset;
        }

        _paint = pixels => PaintOver((byte*)pixels);
        _card = new PauseCard(source.Width, source.Height);
    }

    /// <summary>The boxes over the stream's pictures, for tests; null for a camera.</summary>
    internal RedactionMask? Mask => _mask;

    /// <summary>The camera's inset over the stream's pictures, for tests; null for none.</summary>
    internal InsetPainter? Inset => _insetPainter;

    /// <summary>Whether the PAUSED card is what the stream shows now.</summary>
    public bool ShowingCard => _card.Showing is not null;

    /// <summary>
    /// Works out what the stream shows at <paramref name="now"/> (session time): the reason it is
    /// paused, or null when it shows its picture. Sets <paramref name="changed"/> when what it shows
    /// differs from before (a new card, the card gone, other boxes over the picture, or another
    /// camera picture in its inset), so that the next picture has to be sent in full.
    /// </summary>
    public PauseReason? Decide(long now, out bool changed)
    {
        ScreenPrivacy? screens = _mask is not null ? _privacy!.Screens : null;
        bool boxesChanged = screens is not null && _mask!.Update(screens, _screen!.View);
        PauseReason? paused = PausedAt(now, screens);

        // The card takes the last picture read when it is first shown, with the boxes over it.
        changed = paused is { } reason
            ? _card.Show(reason, _source, _mask)
            : _card.Hide() | boxesChanged | (_insetPainter?.Refresh() ?? false);
        return paused;
    }

    /// <summary>
    /// Whether the stream is paused at <paramref name="now"/> (session time), as <see cref="Decide"/>
    /// would say, without changing what it shows: for a stream nobody watches, whose camera is
    /// closed at once when it is paused. A screen's boxes are taken as they were last worked out.
    /// </summary>
    public bool PausedNow(long now) => PausedAt(now, _mask is not null ? _privacy!.Screens : null) is not null;

    private PauseReason? PausedAt(long now, ScreenPrivacy? screens) =>
        _pauses?.At(now)
        ?? (screens is not null ? _mask!.PausedFor(screens) : null)
        ?? (_source.Kind == SourceKind.Camera ? _privacy?.Camera : null);

    /// <summary>
    /// What the stream paints over the picture just read (or shows in its place): the card, or the
    /// boxes, placed where this picture shows their part of the desktop, and the inset. Every copy
    /// of the picture (<see cref="Copy"/>), and the GPU path's (<see cref="GpuPrivacyPainter"/>),
    /// paints what this says, and only that.
    /// </summary>
    public PrivacyPaint PaintFor()
    {
        if (_card.Showing is not null)
        {
            return PrivacyPaint.Card;
        }

        // A window's picture shows another part of the desktop each time it moves: the boxes follow it.
        _mask?.Place(_screen!.View);
        PrivacyPaint paints = _mask?.Paints ?? PrivacyPaint.None;
        return _insetPainter is { Showing: true } ? paints | PrivacyPaint.Inset : paints;
    }

    /// <summary>
    /// A sample with a copy of what the stream shows now: the card, or the picture just read with
    /// the boxes (and the camera's inset) painted over it. The caller owns it; the source reuses its
    /// buffer for the next picture.
    /// </summary>
    /// <param name="timestamp">The picture's time, which also tells one picture from the next.</param>
    public IMFSample* Copy(long timestamp, long duration)
    {
        int size = _source.SizeInBytes;
        PrivacyPaint paint = PaintFor();
        if (paint.HasFlag(PrivacyPaint.Card))
        {
            return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_card.Pixels, size), timestamp, duration);
        }

        if (paint == PrivacyPaint.None)
        {
            return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_source.Pixels, size), timestamp, duration);
        }

        if (!paint.HasFlag(PrivacyPaint.BlurredBoxes))
        {
            // Blank boxes and the inset are copied in: as quick as copying the picture, so done for each copy.
            return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_source.Pixels, size), timestamp, duration, _paint);
        }

        // A blur is worked out from the picture under it: once for this picture, then copied.
        if (_paintedFor != timestamp)
        {
            _painted = _painted is null ? (byte*)NativeMemory.Alloc((nuint)size) : _painted;
            NativeMemory.Copy((void*)_source.Pixels, _painted, (nuint)size);
            PaintOver(_painted);
            _paintedFor = timestamp;
        }

        return Mf.CreateSample(new ReadOnlySpan<byte>(_painted, size), timestamp, duration);
    }

    /// <summary>
    /// The camera's stream: puts what it shows now, its picture or its PAUSED card, in the screens'
    /// insets. Called when that changes, and only while something captures the screens.
    /// </summary>
    public void ShowInInset() =>
        _insetShown?.Show(_card.Showing is not null ? _card.Pixels : _source.Pixels, _source.Width, _source.Height);

    /// <summary>The camera's stream: the screens' insets show nothing from now on (it has no picture, or nothing captures it).</summary>
    public void HideInset() => _insetShown?.Hide();

    /// <summary>Frees the card and the painted copy; the camera's stream also takes its picture out of the screens' insets.</summary>
    public void Dispose()
    {
        HideInset();
        _card.Dispose();
        NativeMemory.Free(_painted);
        _painted = null;
    }

    /// <summary>Paints the boxes, then the camera's inset, over a copy of the picture.</summary>
    private void PaintOver(byte* pixels)
    {
        _mask?.Paint(pixels);
        _insetPainter?.Paint(pixels);
    }
}
