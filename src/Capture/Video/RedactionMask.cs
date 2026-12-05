namespace Capture.Video;

/// <summary>
/// What one screen stream paints over its pictures to keep things out of them: for each redaction
/// over the part of the desktop it shows, a black box with "REDACTED" across it (and what kind,
/// under it); for each screen in it paused on its own, a black box with "PAUSED" and the reason. A
/// redaction over two screens is a box on each of them. Each box is drawn once, and copied over
/// every picture.
/// <para>
/// A stream all of whose screens are paused shows the PAUSED card instead, and does not read the
/// screen at all (<see cref="PausedFor"/>).
/// </para>
/// <para>Threads: the pipeline's capture thread only.</para>
/// </summary>
internal sealed unsafe class RedactionMask
{
    public const string Title = "REDACTED";

    // The box's edge, a little lighter than the black inside, so that it reads as a box even over a black picture.
    private const byte Edge = 0x40;

    private readonly DesktopRect _area;
    private readonly IReadOnlyList<(int Number, DesktopRect Rect)> _screens;
    private int _version = -1;
    private Box[] _boxes = [];

    /// <param name="area">The part of the desktop the stream shows; its pictures are this size.</param>
    /// <param name="screens">The screens in it, by number.</param>
    public RedactionMask(DesktopRect area, IReadOnlyList<(int Number, DesktopRect Rect)> screens)
    {
        _area = area;
        _screens = screens;
    }

    /// <summary>Whether there is nothing to paint.</summary>
    public bool IsEmpty => _boxes.Length == 0;

    /// <summary>Counts up whenever the boxes change.</summary>
    public int Version { get; private set; }

    /// <summary>The boxes, in the picture's pixels, with what each says.</summary>
    public IEnumerable<(DesktopRect Rect, string Title, string? Detail)> Boxes => _boxes.Select(box => (box.Rect, box.Title, box.Detail));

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
    public bool Update(ScreenPrivacy privacy)
    {
        if (privacy.Version == _version)
        {
            return false;
        }

        _version = privacy.Version;
        var wanted = new List<(DesktopRect Rect, string Title, string? Detail)>();
        foreach (Redaction redaction in privacy.Redactions)
        {
            if (OnPicture(redaction.Area) is { } rect)
            {
                wanted.Add((rect, Title, redaction.Kind.Label()));
            }
        }

        // A paused screen is covered last: over any redaction on it. (When they all are, the stream
        // shows the PAUSED card, made from the last picture with the redactions on it.)
        bool allPaused = PausedFor(privacy) is not null;
        foreach ((int number, DesktopRect screen) in _screens)
        {
            if (!allPaused && privacy.PausedFor(number) is { } reason && OnPicture(screen) is { } rect)
            {
                wanted.Add((rect, PauseCard.Title, reason.Label()));
            }
        }

        if (wanted.SequenceEqual(Boxes))
        {
            return false; // none of the changes is over this stream
        }

        _boxes = [.. wanted.Select(want => _boxes.FirstOrDefault(box => (box.Rect, box.Title, box.Detail) == want) ?? new Box(want.Rect, want.Title, want.Detail))];
        Version++;
        return true;
    }

    /// <summary>Paints the boxes over a picture of the stream: top-down BGRX, the size of the area.</summary>
    public void Paint(byte* pixels)
    {
        int stride = _area.Width * 4;
        foreach (Box box in _boxes)
        {
            DesktopRect rect = box.Rect;
            int rowBytes = rect.Width * 4;
            fixed (byte* from = box.Pixels)
            {
                for (int y = 0; y < rect.Height; y++)
                {
                    Buffer.MemoryCopy(from + y * rowBytes, pixels + (rect.Top + y) * stride + rect.Left * 4, rowBytes, rowBytes);
                }
            }
        }
    }

    /// <summary>The part of a desktop rectangle on this stream's pictures, in their pixels; null if none.</summary>
    private DesktopRect? OnPicture(DesktopRect desktop)
    {
        DesktopRect rect = desktop.Intersect(_area);
        return rect.IsEmpty ? null : rect.Offset(-_area.Left, -_area.Top);
    }

    /// <summary>One box: its place on the picture, what it says, and its pixels.</summary>
    private sealed class Box
    {
        public Box(DesktopRect rect, string title, string? detail)
        {
            Rect = rect;
            Title = title;
            Detail = detail;
            Pixels = Draw(rect.Width, rect.Height, title, detail);
        }

        public DesktopRect Rect { get; }

        public string Title { get; }

        public string? Detail { get; }

        public byte[] Pixels { get; }

        private static byte[] Draw(int width, int height, string title, string? detail)
        {
            byte[] pixels = new byte[width * height * 4];
            int edge = Math.Clamp(Math.Min(width, height) / 40, 1, 3);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (x < edge || y < edge || x >= width - edge || y >= height - edge)
                    {
                        pixels.AsSpan((y * width + x) * 4, 3).Fill(Edge);
                    }
                }
            }

            // The title is about six letter-heights wide in a bold face. A box too small to read it
            // in has no text; one too small for the detail as well has only the title.
            int letters = Math.Min(Math.Min(height * 2 / (detail is null ? 5 : 7), width / 6), 96);
            if (letters >= 8)
            {
                fixed (byte* p = pixels)
                {
                    var titleLine = new TextLine(title, letters, Bold: true);
                    if (detail is not null && letters / 2 >= 8)
                    {
                        TextOverlay.Write(p, width, height, titleLine, new TextLine(detail, letters / 2, Bold: false));
                    }
                    else
                    {
                        TextOverlay.Write(p, width, height, titleLine);
                    }
                }
            }

            return pixels;
        }
    }
}
