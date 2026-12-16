namespace Capture.Video;

/// <summary>One box a stream paints: where on its picture, what it says, and how it hides what is under it.</summary>
/// <param name="Rect">Where the box goes, in the picture's pixels.</param>
/// <param name="Title">The large text across it: <see cref="RedactionMask.Title"/> or <see cref="PauseCard.Title"/>.</param>
/// <param name="Detail">The smaller text under the title (the kind of redaction, or the pause's reason); null for none.</param>
/// <param name="Look">Whether it is blank or blurred, and its colour.</param>
internal readonly record struct MaskBox(DesktopRect Rect, string Title, string? Detail, RedactionLook Look);

/// <summary>
/// What one screen stream paints over its pictures to keep things out of them: for each redaction
/// over the part of the desktop it shows, a box with "REDACTED" across it (and what kind, under
/// it), blank in its colour or the picture blurred beyond reading (<see cref="RedactionBlur"/>);
/// for each screen in it paused on its own, a black box with "PAUSED" and the reason. A redaction
/// over two screens is a box on each of them. A blank box is drawn once and copied over every
/// picture (and moved, not drawn again, when only its place changes); a blurred one is made from
/// each picture, with its text drawn once.
/// <para>
/// Boxes go where the picture shows their part of the desktop (<see cref="DesktopView"/>): one to
/// one for a screen, the desktop or a region; for a window, wherever the window is now and scaled
/// as it is, so the stream says where each picture shows (<see cref="Update(ScreenPrivacy, DesktopView?)"/>).
/// A picture that shows none of the desktop gets no boxes. A window's own picture
/// (--window-source window) is placed where the window is, so a redaction of the desktop, a
/// privacy rule's box over another window and a paused screen cover the part of the window that
/// lies under them, as they would in the screen's capture; a privacy rule's box over that window
/// itself covers all of its picture.
/// </para>
/// <para>
/// A stream all of whose screens are paused shows the PAUSED card instead, and does not read the
/// screens at all (<see cref="PausedFor"/>). The card is made from the last picture read, so a
/// screen that was already paused on its own when it was read (its PAUSED box hid it in every
/// copy, but the picture under the box was read during the pause) stays covered on the card too.
/// </para>
/// <para>Threads: the pipeline's capture thread only.</para>
/// </summary>
internal sealed unsafe class RedactionMask
{
    /// <summary>What a redaction's box says across it, above the kind of redaction.</summary>
    public const string Title = "REDACTED";

    private readonly int _width;
    private readonly IReadOnlyList<(int Number, DesktopRect Rect)> _screens;
    private readonly int _block;
    private DesktopView? _view;
    private ScreenPrivacy? _privacy; // the last followed
    private Box[] _boxes = [];

    // The screens paused on their own while the stream was still being read: what the last picture
    // holds of them was read during their pause, so they stay covered when the whole stream pauses.
    private HashSet<int> _readWhilePaused = [];

    /// <param name="area">The part of the desktop the stream shows, one to one; its pictures are this size.</param>
    /// <param name="screens">The screens in it, by number.</param>
    public RedactionMask(DesktopRect area, IReadOnlyList<(int Number, DesktopRect Rect)> screens)
        : this(area.Width, area.Height, DesktopView.OneToOne(area), screens)
    {
    }

    /// <param name="width">The width of the stream's pictures.</param>
    /// <param name="height">Their height.</param>
    /// <param name="view">What part of the desktop they show, and where; null for none (yet).</param>
    /// <param name="screens">The screens the stream is cut from, by number.</param>
    public RedactionMask(int width, int height, DesktopView? view, IReadOnlyList<(int Number, DesktopRect Rect)> screens)
    {
        _width = width;
        _view = view;
        _screens = screens;
        _block = RedactionBlur.BlockFor(screens.Count > 0 ? screens.Min(screen => screen.Rect.Height) : height);
    }

    /// <summary>The mask of a stream showing <paramref name="area"/>, whose pictures are <paramref name="width"/> by <paramref name="height"/>.</summary>
    public static RedactionMask For(CaptureArea area, int width, int height) =>
        new(width, height, DesktopView.OneToOne(new DesktopRect(area.Left, area.Top, width, height)), [.. area.Displays.Select(display => (display.Number, display.Rect))]);

    /// <summary>Whether there is nothing to paint.</summary>
    public bool IsEmpty => _boxes.Length == 0;

    /// <summary>Whether a box is blurred: worked out from each picture, which costs far more than a blank one.</summary>
    public bool HasBlur => _boxes.Any(box => box.Spec.Look.Video == RedactionVideo.Blur);

    /// <summary>What painting the boxes does to a picture, by the kinds of box there are (<see cref="PaintOf"/>).</summary>
    public PrivacyPaint Paints => _boxes.Aggregate(PrivacyPaint.None, (paints, box) => paints | PaintOf(box.Spec.Look.Video));

    /// <summary>
    /// The blank boxes, in the order they are painted, each with its pixels (top-down BGRX, the
    /// box's size, drawn once): for painting them over a picture somewhere else, such as on the GPU.
    /// The same box keeps the same pixel array for as long as it is not drawn again, moves included.
    /// </summary>
    public IEnumerable<(DesktopRect Rect, byte[] Pixels)> BlankBoxes =>
        _boxes.Where(box => PaintOf(box.Spec.Look.Video) == PrivacyPaint.BlankBoxes).Select(box => (box.Spec.Rect, box.Pixels));

    /// <summary>Counts up whenever the boxes change.</summary>
    public int Version { get; private set; }

    /// <summary>The boxes, in the picture's pixels, with what each says and how it looks.</summary>
    public IEnumerable<MaskBox> Boxes => _boxes.Select(box => box.Spec);

    /// <summary>Why every screen of this stream is paused (the first one's reason); null unless they all are.</summary>
    public PauseReason? PausedFor(ScreenPrivacy privacy)
    {
        PauseReason? first = null;
        foreach ((int number, _) in _screens)
        {
            if (privacy.PausedFor(number) is not { } reason)
            {
                return null;
            }

            first ??= reason;
        }

        return first;
    }

    /// <summary>Follows <paramref name="privacy"/>; returns whether the boxes on this picture changed, so that it has to be sent again.</summary>
    public bool Update(ScreenPrivacy privacy) => Update(privacy, _view);

    /// <summary>
    /// Follows <paramref name="privacy"/>, on pictures that show <paramref name="view"/> (the
    /// stream's source says, for each picture: <see cref="IScreenSource.View"/>); returns whether
    /// the boxes changed, so that the picture has to be sent again.
    /// </summary>
    public bool Update(ScreenPrivacy privacy, DesktopView? view)
    {
        if (ReferenceEquals(privacy, _privacy) || (_privacy is not null && privacy.Version == _privacy.Version))
        {
            if (view == _view)
            {
                return false;
            }
        }

        _privacy = privacy;
        _view = view;
        var wanted = new List<MaskBox>();
        foreach (Redaction redaction in privacy.Redactions)
        {
            if (Placed(redaction) is { } rect)
            {
                wanted.Add(new MaskBox(rect, Title, redaction.Kind.Label(), redaction.Look));
            }
        }

        // A paused screen is covered last: over any redaction on it. When they all are, the stream
        // shows the PAUSED card, made from the last picture with these boxes on it: there only the
        // screens read during their pause are covered (_readWhilePaused); the others show their
        // last picture from before it.
        bool allPaused = PausedFor(privacy) is not null;
        if (!allPaused)
        {
            _readWhilePaused = [.. _screens.Select(screen => screen.Number).Where(number => privacy.PausedFor(number) is not null)];
        }

        foreach ((int number, DesktopRect screen) in _screens)
        {
            if (privacy.PausedFor(number) is { } reason && (!allPaused || _readWhilePaused.Contains(number)) && OnPicture(screen) is { } rect)
            {
                wanted.Add(new MaskBox(rect, PauseCard.Title, reason.Label(), default));
            }
        }

        if (wanted.SequenceEqual(Boxes))
        {
            return false; // none of the changes is over this stream
        }

        _boxes = [.. wanted.Select(spec => _boxes.FirstOrDefault(box => box.Spec == spec) ?? _boxes.FirstOrDefault(box => box.CanMoveTo(spec))?.MovedTo(spec) ?? new Box(spec))];
        Version++;
        return true;
    }

    /// <summary>
    /// Follows the part of the desktop the pictures show from now on, with the privacy last
    /// followed; returns whether the boxes moved. A window's stream calls it for each picture.
    /// </summary>
    public bool Place(DesktopView? view) => _privacy is not null ? Update(_privacy, view) : SetView(view);

    /// <summary>Paints the boxes over a picture of the stream: top-down BGRX, the stream's size.</summary>
    public void Paint(byte* pixels)
    {
        int stride = _width * 4;
        foreach (Box box in _boxes)
        {
            DesktopRect rect = box.Spec.Rect;
            int rowBytes = rect.Width * 4;
            if (box.Spec.Look.Video == RedactionVideo.Blur)
            {
                RedactionBlur.Apply(pixels, stride, rect, _block);
                box.WriteOverBlur(pixels, stride);
                continue;
            }

            fixed (byte* from = box.Pixels)
            {
                for (int y = 0; y < rect.Height; y++)
                {
                    Buffer.MemoryCopy(from + y * rowBytes, pixels + (rect.Top + y) * stride + rect.Left * 4, rowBytes, rowBytes);
                }
            }
        }
    }

    /// <summary>
    /// What a box of this look paints: every look is one kind of <see cref="PrivacyPaint"/>, so that
    /// a new look cannot be painted without saying which (a look not named here throws).
    /// </summary>
    internal static PrivacyPaint PaintOf(RedactionVideo video) => video switch
    {
        RedactionVideo.Blank => PrivacyPaint.BlankBoxes,
        RedactionVideo.Blur => PrivacyPaint.BlurredBoxes,
        _ => throw new ArgumentOutOfRangeException(nameof(video), video, "A redaction look that is not a kind of PrivacyPaint."),
    };

    /// <summary>The part of a desktop rectangle on this stream's pictures, in their pixels; null if none.</summary>
    private DesktopRect? OnPicture(DesktopRect desktop) => _view?.ToPicture(desktop);

    /// <summary>
    /// Where a redaction's box goes on this picture; null for none. It covers its part of the
    /// desktop wherever the picture shows that, but for a privacy rule's over the very window whose
    /// own picture this is (<see cref="Redaction.Window"/>, <see cref="DesktopView.Window"/>,
    /// --window-source window), which covers all of that picture wherever the window is, off the
    /// screens too (<see cref="PrivacyControl.Placed"/> keeps it there). A rule's box over another window stays at that window's
    /// place, as on the screens: Windows 10 puts a window's dialogs (the ordinary windows it owns)
    /// in its own picture while they lie within it, so another window can be in it after all.
    /// </summary>
    private DesktopRect? Placed(Redaction redaction) =>
        _view is { Window: not 0 } own && redaction.Window == own.Window ? own.Picture : OnPicture(redaction.Area);

    /// <summary>Takes the view before there is any privacy to follow: there are no boxes to move yet.</summary>
    private bool SetView(DesktopView? view)
    {
        _view = view;
        return false;
    }

    /// <summary>The grey levels of a blank box: inside, its edge, and its text, which stands out against the inside.</summary>
    private static (byte Fill, byte Edge, byte Text) Shades(RedactionColor color) => color switch
    {
        RedactionColor.White => (0xFF, 0xC0, 0x00),
        RedactionColor.Gray => (0x80, 0x60, 0x00), // black text reads better on 50% grey than white does
        _ => (0x00, 0x40, 0xFF),
    };

    /// <summary>One box: what it is, and what is drawn once for it.</summary>
    private sealed class Box
    {
        // Behind the text over a blur: what is left of the blur's brightness, out of 256.
        private const int TextBand = 90;

        private readonly byte[]? _coverage; // over a blur: how much the text covers each pixel of the band
        private readonly int _bandTop;      // over a blur: the rows the text takes
        private readonly int _bandHeight;

        /// <summary>Draws the box for <paramref name="spec"/>: a blank one in full, a blurred one's text only.</summary>
        public Box(MaskBox spec)
        {
            Spec = spec;
            DesktopRect rect = spec.Rect;
            if (spec.Look.Video == RedactionVideo.Blank)
            {
                Pixels = DrawBlank(rect.Width, rect.Height, spec);
                return;
            }

            // Over a blur, the text is drawn each time, over a darker band; its letters are worked out once.
            Pixels = [];
            if (Lines(rect.Width, rect.Height, spec) is { Length: > 0 } lines && TextOverlay.Coverage(rect.Width, rect.Height, lines) is { } coverage)
            {
                // The rows the letters cover; none at all when the text could not be drawn.
                int firstCovered = Array.FindIndex(coverage, c => c != 0);
                if (firstCovered >= 0)
                {
                    int first = firstCovered / rect.Width;
                    int last = Array.FindLastIndex(coverage, c => c != 0) / rect.Width;
                    int margin = Math.Max(2, lines[0].Height / 3);
                    _bandTop = Math.Max(0, first - margin);
                    _bandHeight = Math.Min(rect.Height, last + margin + 1) - _bandTop;
                    _coverage = coverage[(_bandTop * rect.Width)..((_bandTop + _bandHeight) * rect.Width)];
                }
            }
        }

        /// <summary>The same box somewhere else: what was drawn for it is kept.</summary>
        private Box(Box drawn, MaskBox spec)
        {
            Spec = spec;
            Pixels = drawn.Pixels;
            _coverage = drawn._coverage;
            _bandTop = drawn._bandTop;
            _bandHeight = drawn._bandHeight;
        }

        /// <summary>Where the box is and what it shows.</summary>
        public MaskBox Spec { get; }

        /// <summary>Whether <paramref name="spec"/> is this box somewhere else: the same size, text and look, so that nothing has to be drawn again.</summary>
        public bool CanMoveTo(MaskBox spec) =>
            spec.Rect.Width == Spec.Rect.Width && spec.Rect.Height == Spec.Rect.Height && spec.Title == Spec.Title && spec.Detail == Spec.Detail && spec.Look == Spec.Look;

        /// <summary>This box at <paramref name="spec"/>'s place (<see cref="CanMoveTo"/>).</summary>
        public Box MovedTo(MaskBox spec) => new(this, spec);

        /// <summary>A blank box's pixels; empty for a blurred one.</summary>
        public byte[] Pixels { get; }

        /// <summary>Writes the text over the blurred box in <paramref name="pixels"/>: white, over a darker band.</summary>
        public void WriteOverBlur(byte* pixels, int stride)
        {
            if (_coverage is null)
            {
                return;
            }

            DesktopRect rect = Spec.Rect;
            fixed (byte* coverage = _coverage)
            {
                for (int y = 0; y < _bandHeight; y++)
                {
                    byte* row = pixels + (rect.Top + _bandTop + y) * stride + rect.Left * 4;
                    for (int x = 0; x < rect.Width * 4; x++)
                    {
                        row[x] = (byte)(row[x] * TextBand >> 8);
                    }

                    TextOverlay.Blend(coverage + y * rect.Width, row, (nuint)rect.Width, 0xFF);
                }
            }
        }

        /// <summary>
        /// The text for a box this size: the title is about six letter-heights wide in a bold face.
        /// A box too small to read it in has no text; one too small for the detail as well has only the title.
        /// </summary>
        private static TextLine[] Lines(int width, int height, MaskBox spec)
        {
            int letters = Math.Min(Math.Min(height * 2 / (spec.Detail is null ? 5 : 7), width / 6), 96);
            if (letters < 8)
            {
                return [];
            }

            var title = new TextLine(spec.Title, letters, Bold: true);
            return spec.Detail is not null && letters / 2 >= 8 ? [title, new TextLine(spec.Detail, letters / 2, Bold: false)] : [title];
        }

        private static byte[] DrawBlank(int width, int height, MaskBox spec)
        {
            (byte fill, byte edgeShade, byte text) = Shades(spec.Look.Color);
            byte[] pixels = new byte[width * height * 4];
            int edge = Math.Clamp(Math.Min(width, height) / 40, 1, 3);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool onEdge = x < edge || y < edge || x >= width - edge || y >= height - edge;
                    pixels.AsSpan((y * width + x) * 4, 3).Fill(onEdge ? edgeShade : fill);
                }
            }

            if (Lines(width, height, spec) is { Length: > 0 } lines)
            {
                fixed (byte* p = pixels)
                {
                    TextOverlay.Write(p, width, height, text, lines);
                }
            }

            return pixels;
        }
    }
}
