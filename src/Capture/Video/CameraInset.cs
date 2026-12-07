using System.Globalization;

namespace Capture.Video;

/// <summary>Which corner of a stream the camera's inset goes in.</summary>
internal enum InsetCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

/// <summary>
/// Where the camera goes in each stream of the screens (--camera-inset): a corner, and how wide it
/// is, as a share of the stream's width ("bottom-right/25").
/// </summary>
internal readonly record struct InsetPlacement(InsetCorner Corner, int Percent)
{
    public const int DefaultPercent = 25;
    public const int MinPercent = 10;
    public const int MaxPercent = 50;

    /// <summary>The corner's names, as written: "top-left" ... "bottom-right".</summary>
    public static IReadOnlyList<string> CornerNames { get; } = [.. Enum.GetValues<InsetCorner>().Select(Name)];

    /// <summary>
    /// "corner" or "corner/percent": the corner as top-left, top-right, bottom-left or
    /// bottom-right, and the inset's width as a percentage of the stream's, from
    /// <see cref="MinPercent"/> to <see cref="MaxPercent"/> (<see cref="DefaultPercent"/> when not
    /// given). Throws <see cref="FormatException"/>, saying what is wrong.
    /// </summary>
    public static InsetPlacement Parse(string text)
    {
        string[] parts = text.Split('/', 2, StringSplitOptions.TrimEntries);
        int index = CornerNames.ToList().FindIndex(name => name.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            throw new FormatException($"the corner has to be {string.Join(", ", CornerNames)}");
        }

        int percent = DefaultPercent;
        if (parts.Length == 2
            && (!int.TryParse(parts[1].TrimEnd('%'), NumberStyles.None, CultureInfo.InvariantCulture, out percent) || percent is < MinPercent or > MaxPercent))
        {
            throw new FormatException($"the width has to be {MinPercent} to {MaxPercent} (per cent of the stream's)");
        }

        return new InsetPlacement((InsetCorner)index, percent);
    }

    /// <summary>
    /// Where a camera picture <paramref name="cameraWidth"/> by <paramref name="cameraHeight"/>
    /// goes in a stream picture <paramref name="width"/> by <paramref name="height"/>: its shape
    /// kept, a small margin from the edges, and never taller than the picture allows.
    /// </summary>
    public DesktopRect Place(int width, int height, int cameraWidth, int cameraHeight)
    {
        int margin = Math.Max(4, Math.Min(width, height) / 60);
        int insetWidth = Math.Max(16, width * Percent / 100);
        int insetHeight = Math.Max(16, (int)((long)insetWidth * cameraHeight / cameraWidth));
        int tallest = Math.Max(16, height - 2 * margin);
        if (insetHeight > tallest)
        {
            insetWidth = Math.Max(16, (int)((long)tallest * cameraWidth / cameraHeight));
            insetHeight = tallest;
        }

        insetWidth = Math.Min(insetWidth, Math.Max(16, width - 2 * margin));
        int left = Corner is InsetCorner.TopLeft or InsetCorner.BottomLeft ? margin : width - margin - insetWidth;
        int top = Corner is InsetCorner.TopLeft or InsetCorner.TopRight ? margin : height - margin - insetHeight;
        return new DesktopRect(Math.Max(0, left), Math.Max(0, top), Math.Min(insetWidth, width), Math.Min(insetHeight, height));
    }

    /// <summary>"bottom-right/25".</summary>
    public override string ToString() => $"{Name(Corner)}/{Percent}";

    private static string Name(InsetCorner corner) => corner switch
    {
        InsetCorner.TopLeft => "top-left",
        InsetCorner.TopRight => "top-right",
        InsetCorner.BottomLeft => "bottom-left",
        _ => "bottom-right",
    };
}

/// <summary>
/// The camera's picture for the insets of the streams of the screens (--camera-inset): what the
/// camera's stream shows, the camera or its PAUSED card, put here by the camera's pipeline each
/// time it changes (<see cref="Show"/>), and taken out, scaled once for each stream's size, by
/// each stream that paints it (<see cref="InsetPainter"/>). Nothing while there is no camera, the
/// camera has no picture yet, or nothing captures it; then the streams show no inset.
/// <para>Threads: any; the picture is guarded by a lock.</para>
/// </summary>
internal sealed unsafe class CameraInset(InsetPlacement placement)
{
    private readonly object _lock = new();
    private byte[] _picture = [];
    private int _width;
    private int _height;
    private bool _showing;
    private int _version;

    /// <summary>Where the inset goes in each stream.</summary>
    public InsetPlacement Placement { get; } = placement;

    /// <summary>Counts up with each new picture, and when the picture goes.</summary>
    public int Version
    {
        get
        {
            lock (_lock)
            {
                return _version;
            }
        }
    }

    /// <summary>Whether there is a picture for the insets.</summary>
    public bool Showing
    {
        get
        {
            lock (_lock)
            {
                return _showing;
            }
        }
    }

    /// <summary>Makes a copy of this picture (top-down BGRX, <c>width * 4</c> bytes a row) what the insets show.</summary>
    public void Show(IntPtr pixels, int width, int height)
    {
        int size = width * height * 4;
        lock (_lock)
        {
            if (_picture.Length != size)
            {
                _picture = new byte[size];
            }

            fixed (byte* to = _picture)
            {
                Buffer.MemoryCopy((void*)pixels, to, size, size);
            }

            _width = width;
            _height = height;
            _showing = true;
            _version++;
        }
    }

    /// <summary>The insets show nothing from now on: no camera, or nothing captures it.</summary>
    public void Hide()
    {
        lock (_lock)
        {
            if (_showing)
            {
                _showing = false;
                _version++;
            }
        }
    }

    /// <summary>A painter of the inset for a stream whose pictures are <paramref name="width"/> by <paramref name="height"/>.</summary>
    public InsetPainter PainterFor(int width, int height) => new(this, width, height);

    /// <summary>
    /// Hands the picture to <paramref name="scale"/>, under the lock, if it is newer than
    /// <paramref name="version"/>: with the picture, or null when there is none. Returns the version
    /// handed over, or <paramref name="version"/> when nothing changed.
    /// </summary>
    internal int Take(int version, Action<IntPtr?, int, int> scale)
    {
        lock (_lock)
        {
            if (_version == version)
            {
                return version;
            }

            if (!_showing)
            {
                scale(null, 0, 0);
            }
            else
            {
                fixed (byte* picture = _picture)
                {
                    scale((IntPtr)picture, _width, _height);
                }
            }

            return _version;
        }
    }
}

/// <summary>
/// Paints the camera's inset over one stream's pictures: the camera's newest picture, scaled once
/// for this stream's size each time it changes (<see cref="Refresh"/>), with a thin frame around
/// it, then copied over each picture sent (<see cref="Paint"/>).
/// <para>Threads: the stream's capture thread only.</para>
/// </summary>
internal sealed unsafe class InsetPainter
{
    // The frame around the inset: a dark grey line, so that it stands apart from what is under it.
    private const byte FrameShade = 0x30;

    private readonly CameraInset _inset;
    private readonly int _width;
    private readonly int _height;
    private byte[] _scaled = [];
    private DesktopRect _rect;
    private int _version = -1;

    /// <param name="width">The stream's pictures' width.</param>
    /// <param name="height">Their height.</param>
    public InsetPainter(CameraInset inset, int width, int height)
    {
        _inset = inset;
        _width = width;
        _height = height;
    }

    /// <summary>Whether the inset is painted: there is a camera picture for it.</summary>
    public bool Showing { get; private set; }

    /// <summary>Where the inset goes on the stream's pictures, while <see cref="Showing"/>.</summary>
    public DesktopRect Rect => _rect;

    /// <summary>
    /// The inset as it is painted, while <see cref="Showing"/>: top-down BGRX, <see cref="Rect"/>'s
    /// size, with its frame. For painting it somewhere else (on the GPU); its contents change
    /// whenever <see cref="Version"/> does.
    /// </summary>
    public byte[] Pixels => _scaled;

    /// <summary>Changes whenever the inset's picture does (<see cref="Refresh"/>).</summary>
    public int Version => _version;

    /// <summary>Takes the camera's newest picture, scaling it for this stream; returns whether what is painted changed, so that the picture has to be sent again.</summary>
    public bool Refresh()
    {
        bool before = Showing;
        int version = _inset.Take(_version, Scale);
        bool changed = version != _version && (Showing || before);
        _version = version;
        return changed;
    }

    /// <summary>Paints the inset over a picture of the stream (top-down BGRX, the stream's size), if it is showing.</summary>
    public void Paint(byte* pixels)
    {
        if (!Showing)
        {
            return;
        }

        int stride = _width * 4;
        int rowBytes = _rect.Width * 4;
        fixed (byte* scaled = _scaled)
        {
            for (int y = 0; y < _rect.Height; y++)
            {
                Buffer.MemoryCopy(scaled + (long)y * rowBytes, pixels + (long)(_rect.Top + y) * stride + _rect.Left * 4, rowBytes, rowBytes);
            }
        }
    }

    /// <summary>Scales the camera's picture to this stream's inset; null for none.</summary>
    private void Scale(IntPtr? picture, int cameraWidth, int cameraHeight)
    {
        if (picture is not { } pixels)
        {
            Showing = false;
            return;
        }

        _rect = _inset.Placement.Place(_width, _height, cameraWidth, cameraHeight);
        int size = _rect.Width * _rect.Height * 4;
        if (_scaled.Length != size)
        {
            _scaled = new byte[size];
        }

        var whole = new DesktopRect(0, 0, _rect.Width, _rect.Height);
        fixed (byte* scaled = _scaled)
        {
            PictureScaler.Scale((byte*)pixels, cameraWidth * 4, cameraWidth, cameraHeight, new DesktopRect(0, 0, cameraWidth, cameraHeight), scaled, _rect.Width * 4, whole);
            DrawFrame(scaled, _rect.Width, _rect.Height);
        }

        Showing = true;
    }

    private static void DrawFrame(byte* pixels, int width, int height)
    {
        int line = Math.Clamp(Math.Min(width, height) / 100, 1, 3);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (x < line || y < line || x >= width - line || y >= height - line)
                {
                    new Span<byte>(pixels + ((long)y * width + x) * 4, 3).Fill(FrameShade);
                }
            }
        }
    }
}
