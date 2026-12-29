using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Appearance;

/// <summary>The kinds of button the windows have, as the admin UI has them.</summary>
internal enum ButtonKind
{
    /// <summary>The main one: the accent, with two corners cut.</summary>
    Main,

    /// <summary>Any other: an outline.</summary>
    Plain,

    /// <summary>A key of the dial pad: an outline, with a larger character.</summary>
    Key,

    /// <summary>Answers a call.</summary>
    Answer,

    /// <summary>Turns one away.</summary>
    End,

    /// <summary>Of a call: a disc with an icon, and its name under it. By the picture, in its colours.</summary>
    Round,

    /// <summary>The same, lit: it has something off, held or sent in place of the camera.</summary>
    RoundLit,

    /// <summary>Hangs up.</summary>
    RoundEnd,
}

/// <summary>Draws the parts the capture client's windows are made of, in a look (<see cref="Look"/>), with GDI, and GDI+ where edges are not straight.</summary>
internal static unsafe class Paint
{
    // As the admin UI's buttons and names of fields: letters a little apart.
    private const float LetterSpacing = 0.7f;

    /// <summary>A colour as GDI has it.</summary>
    public static COLORREF Rgb(Color color) => RGB(color.R, color.G, color.B);

    public static void Fill(HDC dc, RECT place, Color color)
    {
        HBRUSH brush = CreateSolidBrush(Rgb(color));
        FillRect(dc, &place, brush);
        DeleteObject(brush);
    }

    /// <summary>A rectangle with an edge of <paramref name="width"/> pixels.</summary>
    public static void Box(HDC dc, RECT place, Color fill, Color edge, int width)
    {
        Fill(dc, place, edge);
        InflateRect(&place, -width, -width);
        Fill(dc, place, fill);
    }

    /// <summary>One line of words, cut short with "…" where they do not fit.</summary>
    public static void Words(HDC dc, string text, RECT place, HFONT font, Color color, uint format = 0, int spacing = 0)
    {
        HGDIOBJ previous = SelectObject(dc, font);
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, Rgb(color));
        SetTextCharacterExtra(dc, spacing);
        fixed (char* value = text)
        {
            DrawTextW(dc, value, text.Length, &place, format | DT.DT_SINGLELINE | DT.DT_NOPREFIX | DT.DT_END_ELLIPSIS | DT.DT_VCENTER);
        }

        SetTextCharacterExtra(dc, 0);
        SelectObject(dc, previous);
    }

    /// <summary>Words on as many lines as they need, cut short where the place ends.</summary>
    public static void Paragraph(HDC dc, string text, RECT place, HFONT font, Color color)
    {
        HGDIOBJ previous = SelectObject(dc, font);
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, Rgb(color));
        fixed (char* value = text)
        {
            DrawTextW(dc, value, text.Length, &place, DT.DT_WORDBREAK | DT.DT_NOPREFIX | DT.DT_END_ELLIPSIS | DT.DT_EDITCONTROL);
        }

        SelectObject(dc, previous);
    }

    /// <summary>A field's name, or a part's: small, in capitals.</summary>
    public static void Label(HDC dc, string text, RECT place, Fonts fonts, Color color, uint format = 0) =>
        Words(dc, Capitals(text), place, fonts.Label, color, format, fonts.Scale(LetterSpacing));

    /// <summary>How wide one line of words is.</summary>
    public static int WidthOf(HDC dc, string text, HFONT font, int spacing = 0)
    {
        HGDIOBJ previous = SelectObject(dc, font);
        SIZE size = default;
        fixed (char* value = text)
        {
            GetTextExtentPoint32W(dc, value, text.Length, &size);
        }

        SelectObject(dc, previous);
        return size.cx + (spacing * text.Length);
    }

    /// <summary>The page behind everything: its colour, with a grid of faint lines.</summary>
    public static void Page(HDC dc, RECT client, Look look, Fonts fonts)
    {
        Fill(dc, client, look.Page);
        int step = Math.Max(4, fonts.Scale(look.GridSize));
        for (int x = 0; x < client.right; x += step)
        {
            Fill(dc, client with { left = x, right = x + 1 }, look.Grid);
        }

        for (int y = 0; y < client.bottom; y += step)
        {
            Fill(dc, client with { top = y, bottom = y + 1 }, look.Grid);
        }
    }

    /// <summary>A panel on the page: an edge, and the accent's marks on two of its corners.</summary>
    public static void Card(HDC dc, RECT place, Look look, Fonts fonts)
    {
        int size = fonts.Scale(look.BracketSize), width = fonts.Scale(look.BracketWidth);
        Fill(dc, new RECT { left = place.left - width, top = place.top - width, right = place.left - width + size, bottom = place.top - width + size }, look.Accent);
        Fill(dc, new RECT { left = place.right + width - size, top = place.bottom + width - size, right = place.right + width, bottom = place.bottom + width }, look.Accent);

        // What the marks' squares cover of the page beyond their two strokes is under the panel, as it is over them.
        Box(dc, place, look.Card, look.CardLine, fonts.Scale(1));
    }

    /// <summary>The disc with the letters that stand for someone, or a handset for a number (<paramref name="letters"/> empty).</summary>
    public static void Face(HDC dc, RECT place, string letters, Look look, HFONT font, int edge = 0)
    {
        using (Graphics graphics = Smooth(dc))
        {
            RectangleF disc = Shape(place);
            using var fill = new SolidBrush(look.Face);
            graphics.FillEllipse(fill, disc);
            if (edge > 0)
            {
                disc.Inflate(-edge / 2f, -edge / 2f);
                using var pen = new Pen(look.OnFace, edge);
                graphics.DrawEllipse(pen, disc);
            }

            if (letters.Length == 0)
            {
                float side = disc.Width * 0.5f;
                Strokes(graphics, Glyph.Handset, new RectangleF(disc.X + ((disc.Width - side) / 2), disc.Y + ((disc.Height - side) / 2), side, side), look.OnFace);
            }
        }

        if (letters.Length > 0)
        {
            Words(dc, letters, place, font, look.OnFace, DT.DT_CENTER);
        }
    }

    /// <summary>Fills a place over a picture with a colour that lets it through.</summary>
    public static void Veil(HDC dc, RECT place, Color color)
    {
        using Graphics graphics = Graphics.FromHdc((nint)dc);
        using var brush = new SolidBrush(color);
        graphics.FillRectangle(brush, place.left, place.top, place.right - place.left, place.bottom - place.top);
    }

    /// <summary>The mark the admin UI has at the top of its menu, a square of stripes, as a window's icon. The caller destroys it.</summary>
    public static HICON Mark(Look look, int size)
    {
        using var bitmap = new Bitmap(size, size);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(look.MarkB);
            float stripe = size / 5f;
            using var pen = new Pen(look.MarkA, stripe);
            for (float at = -size; at < 2 * size; at += 2 * stripe * MathF.Sqrt(2))
            {
                graphics.DrawLine(pen, at - size, size * 2, at + (2 * size), -size);
            }

            using var edge = new Pen(look.MarkA, Math.Max(1, size / 16f));
            graphics.DrawRectangle(edge, edge.Width / 2, edge.Width / 2, size - edge.Width, size - edge.Width);
        }

        return (HICON)bitmap.GetHicon();
    }

    /// <summary>Makes a window's frame dark with a dark look, and gives it the mark; a Windows that cannot (before 10 2004) keeps its light frame.</summary>
    public static void Frame(HWND window, Look look, ref HICON mark)
    {
        const uint UseDarkFrame = 20;              // DWMWA_USE_IMMERSIVE_DARK_MODE
        const uint SmallIcon = 0, LargeIcon = 1;   // ICON_SMALL, ICON_BIG
        BOOL dark = look.IsDark;
        _ = DwmSetWindowAttribute(window, UseDarkFrame, &dark, (uint)sizeof(BOOL));
        HICON old = mark;
        mark = Mark(look, 32);
        SendMessageW(window, WM.WM_SETICON, LargeIcon, (LPARAM)(nint)mark);
        SendMessageW(window, WM.WM_SETICON, SmallIcon, (LPARAM)(nint)mark);
        if (old != HICON.NULL)
        {
            DestroyIcon(old);
        }
    }

    /// <summary>
    /// Draws a button that owns its look (BS_OWNERDRAW), into a bitmap first so that it does not flicker.
    /// </summary>
    /// <param name="item">What Windows asks to have drawn (WM_DRAWITEM): where, and whether it is pressed, disabled or has the keyboard.</param>
    /// <param name="behind">The colour around it, for its cut or round corners, and that it fades to when it cannot be pressed.</param>
    /// <param name="hot">Whether it is pointed at.</param>
    public static void Button(DRAWITEMSTRUCT* item, Look look, Fonts fonts, ButtonKind kind, Color behind, string label, Glyph? icon, bool hot)
    {
        int width = item->rcItem.right - item->rcItem.left, height = item->rcItem.bottom - item->rcItem.top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        bool disabled = (item->itemState & ODS.ODS_DISABLED) != 0;
        bool focused = (item->itemState & ODS.ODS_FOCUS) != 0 && (item->itemState & ODS.ODS_NOFOCUSRECT) == 0;
        HDC dc = CreateCompatibleDC(item->hDC);
        HBITMAP bitmap = CreateCompatibleBitmap(item->hDC, width, height);
        HGDIOBJ previous = SelectObject(dc, bitmap);
        var place = new RECT { right = width, bottom = height };
        Fill(dc, place, behind);
        Colors colors = ColorsOf(look, kind, hot && !disabled, pressed: (item->itemState & ODS.ODS_SELECTED) != 0);
        if (disabled)
        {
            colors = new Colors(look.Faded(colors.Fill, behind), look.Faded(colors.Edge, behind), look.Faded(colors.Words, behind), look.Faded(colors.Name, behind));
        }

        if (kind is ButtonKind.Round or ButtonKind.RoundLit or ButtonKind.RoundEnd)
        {
            Round(dc, place, look, fonts, colors, label, icon, focused);
        }
        else
        {
            Square(dc, place, look, fonts, kind, colors, label, icon, focused);
        }

        BitBlt(item->hDC, item->rcItem.left, item->rcItem.top, width, height, dc, 0, 0, SRCCOPY);
        SelectObject(dc, previous);
        DeleteObject(bitmap);
        DeleteDC(dc);
    }

    /// <param name="Name">A round button's words, which are under it and so on another colour than its icon.</param>
    private readonly record struct Colors(Color Fill, Color Edge, Color Words, Color Name);

    private static Colors ColorsOf(Look look, ButtonKind kind, bool hot, bool pressed)
    {
        Color Pressed(Color color) => pressed ? Look.Over(Color.FromArgb(50, Color.Black), color) : hot ? Look.Over(Color.FromArgb(28, Color.White), color) : color;
        return kind switch
        {
            ButtonKind.Main => (pressed ? Pressed(look.Accent) : hot ? look.AccentHover : look.Accent) is var fill ? new Colors(fill, fill, look.OnAccent, look.OnAccent) : default,
            ButtonKind.Answer => new Colors(Pressed(look.Answer), Pressed(look.Answer), look.OnAnswer, look.OnAnswer),
            ButtonKind.End => new Colors(Pressed(look.End), Pressed(look.End), look.OnEnd, look.OnEnd),
            ButtonKind.Round => new Colors(hot || pressed ? Look.Over(Color.FromArgb(pressed ? 80 : 45, look.OnVideo), look.Video) : look.Video, look.OnVideo, look.OnVideo, look.OnVideo),
            ButtonKind.RoundLit => new Colors(look.OnVideo, look.OnVideo, look.Video, look.OnVideo),
            ButtonKind.RoundEnd => new Colors(Pressed(look.End), Pressed(look.End), look.OnEnd, look.OnVideo),
            _ => new Colors(pressed ? Look.Over(Color.FromArgb(40, look.Text), look.Button) : hot ? look.ButtonHover : look.Button, hot ? look.Text : look.ButtonLine, look.Text, look.Text),
        };
    }

    private static void Square(HDC dc, RECT place, Look look, Fonts fonts, ButtonKind kind, Colors colors, string label, Glyph? icon, bool focused)
    {
        if (kind == ButtonKind.Main && !focused)
        {
            // A cut corner would hide the outline that shows where the keyboard is.
            float cut = fonts.Scale(look.Cut);
            using Graphics graphics = Smooth(dc);
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var fill = new SolidBrush(colors.Fill);
            graphics.FillPolygon(fill, [new PointF(cut, 0), new(place.right, 0), new(place.right, place.bottom - cut), new(place.right - cut, place.bottom), new(0, place.bottom), new(0, cut)]);
        }
        else
        {
            Box(dc, place, colors.Fill, colors.Edge, fonts.Scale(1));
        }

        if (focused)
        {
            // Inside it, as it is drawn within its own place: in its words' colour where the outline's would not show.
            Color line = kind is ButtonKind.Plain or ButtonKind.Key ? look.Focus : colors.Words;
            RECT ring = place;
            InflateRect(&ring, -fonts.Scale(2), -fonts.Scale(2));
            Box(dc, ring, colors.Fill, line, fonts.Scale(2));
        }

        HFONT font = kind == ButtonKind.Key ? fonts.Key : fonts.Button;
        string words = Capitals(label);
        int spacing = fonts.Scale(LetterSpacing);
        int side = icon is null ? 0 : fonts.Scale(16), gap = icon is null || words.Length == 0 ? 0 : fonts.Scale(6);
        int room = place.right - fonts.Scale(8);
        int length = words.Length == 0 ? 0 : Math.Min(WidthOf(dc, words, font, spacing), room - side - gap);
        int left = (place.right - side - gap - length) / 2;
        if (icon is { } drawn)
        {
            using Graphics graphics = Smooth(dc);
            Strokes(graphics, drawn, new RectangleF(left, (place.bottom - side) / 2f, side, side), colors.Words);
        }

        Words(dc, words, new RECT { left = left + side + gap, top = 0, right = left + side + gap + length + 1, bottom = place.bottom }, font, colors.Words, spacing: spacing);
    }

    private static void Round(HDC dc, RECT place, Look look, Fonts fonts, Colors colors, string label, Glyph? icon, bool focused)
    {
        int side = Math.Min(fonts.Scale(look.RoundButton), place.right), around = fonts.Scale(3);
        var disc = new RectangleF((place.right - side) / 2f, around, side, side);
        using (Graphics graphics = Smooth(dc))
        {
            using var fill = new SolidBrush(colors.Fill);
            using var edge = new Pen(colors.Edge, fonts.Scale(1));
            graphics.FillEllipse(fill, disc);
            graphics.DrawEllipse(edge, RectangleF.Inflate(disc, -edge.Width / 2, -edge.Width / 2));
            if (focused)
            {
                using var ring = new Pen(look.Focus.GetBrightness() < 0.3f ? look.OnVideo : look.Focus, fonts.Scale(2));
                graphics.DrawEllipse(ring, RectangleF.Inflate(disc, around - ring.Width / 2, around - ring.Width / 2));
            }

            if (icon is { } drawn)
            {
                float size = fonts.Scale(22);
                Strokes(graphics, drawn, new RectangleF(disc.X + ((side - size) / 2), disc.Y + ((side - size) / 2), size, size), colors.Words);
            }
        }

        Label(dc, label, new RECT { left = 0, top = side + (2 * around), right = place.right, bottom = place.bottom }, fonts, colors.Name, DT.DT_CENTER);
    }

    /// <summary>An icon's strokes (<see cref="Icons"/>), as large as its place.</summary>
    private static void Strokes(Graphics graphics, Glyph icon, RectangleF place, Color color)
    {
        using GraphicsPath path = Icons.PathOf(icon);
        float scale = place.Width / Icons.Grid;
        using var matrix = new Matrix(scale, 0, 0, scale, place.X, place.Y);
        path.Transform(matrix);
        using var pen = new Pen(color, Icons.Stroke * scale) { StartCap = LineCap.Square, EndCap = LineCap.Square, LineJoin = LineJoin.Miter };
        graphics.DrawPath(pen, path);
    }

    private static Graphics Smooth(HDC dc)
    {
        Graphics graphics = Graphics.FromHdc((nint)dc);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        return graphics;
    }

    private static RectangleF Shape(RECT place) => new(place.left, place.top, place.right - place.left - 1, place.bottom - place.top - 1);

    private static string Capitals(string text) => text.ToUpper(CultureInfo.CurrentCulture);
}
