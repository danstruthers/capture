using System.Drawing;
using System.Drawing.Drawing2D;
using Capture.Appearance;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>What the capture client's windows are drawn with (<see cref="Paint"/>, <see cref="Icons"/>): the admin UI's icons, and its buttons' shapes.</summary>
public sealed unsafe class PaintTests
{
    private const int Width = 120, Height = 40;

    [Fact]
    public void Every_icon_is_drawn_within_its_grid()
    {
        foreach (Glyph icon in Enum.GetValues<Glyph>())
        {
            using GraphicsPath path = Icons.PathOf(icon);
            RectangleF bounds = path.GetBounds();
            Assert.True(bounds is { Left: >= 0, Top: >= 0, Right: <= 24, Bottom: <= 24 } && bounds.Width > 6 && bounds.Height > 6, $"{icon}: {bounds}");
        }
    }

    [Fact]
    public void An_icon_is_written_as_an_SVG_path()
    {
        using GraphicsPath corner = Icons.Parse("M3 7h12v10H3z");
        Assert.Equal(new RectangleF(3, 7, 12, 10), corner.GetBounds());

        // Half a circle of radius 5, over the top; and numbers run together, as SVG allows.
        using GraphicsPath arc = Icons.Parse("M0 5a5 5 0 0 1 10 0");
        arc.Flatten(null, 0.05f);
        RectangleF bounds = arc.GetBounds();
        Assert.Equal(0, bounds.Top, 0.1);
        Assert.Equal(10, bounds.Right, 0.1);
        Assert.Equal(5, bounds.Bottom, 0.1);
        using GraphicsPath tight = Icons.Parse("M10 10l-2.5-1.5.5.5");
        Assert.Equal(new PointF(8, 9), tight.GetLastPoint());

        Assert.Throws<FormatException>(() => Icons.Parse("M0 0q1 1 2 2"));
    }

    [Fact]
    public void The_main_button_is_the_accent_with_two_corners_cut()
    {
        Look look = Look.Light;
        uint[] pixels = Draw(look, ButtonKind.Main);
        Assert.Equal(Hex(look.Card), At(pixels, 0, 0));
        Assert.Equal(Hex(look.Card), At(pixels, Width - 1, Height - 1));
        Assert.Equal(Hex(look.Accent), At(pixels, Width - 2, 1));
        Assert.Equal(Hex(look.Accent), At(pixels, 1, Height - 2));
        Assert.True(pixels.Count(pixel => (pixel & 0xFFFFFF) == Hex(look.OnAccent)) > 20, "no words on it");
    }

    [Fact]
    public void A_cut_corner_does_not_hide_where_the_keyboard_is()
    {
        uint[] pixels = Draw(Look.Light, ButtonKind.Main, state: ODS.ODS_FOCUS);
        Assert.NotEqual(Hex(Look.Light.Card), At(pixels, 0, 0));
        Assert.NotEqual(pixels, Draw(Look.Light, ButtonKind.Main));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_button_is_an_outline_that_changes_as_it_is_pointed_at_and_fades_when_it_cannot_be_pressed(bool dark)
    {
        Look look = dark ? Look.Dark : Look.Light;
        uint[] plain = Draw(look, ButtonKind.Plain);
        Assert.Equal(Hex(look.ButtonLine), At(plain, 0, 0));
        Assert.Equal(Hex(look.Button), At(plain, 3, 3));
        Assert.Equal(Hex(look.ButtonHover), At(Draw(look, ButtonKind.Plain, hot: true), 3, 3));
        Assert.Equal(Hex(look.Faded(look.ButtonLine, look.Card)), At(Draw(look, ButtonKind.Plain, state: ODS.ODS_DISABLED), 0, 0));
    }

    [Fact]
    public void A_call_button_is_round_with_its_name_under_it()
    {
        Look look = Look.Dark;
        uint[] pixels = Draw(look, ButtonKind.RoundEnd, height: 72);
        Assert.Equal(Hex(look.Card), At(pixels, 0, 0));
        Assert.Contains(Hex(look.End), pixels.Select(pixel => pixel & 0xFFFFFF));
        Assert.True(pixels[(56 * Width)..].Any(pixel => (pixel & 0xFFFFFF) != Hex(look.Card)), "no name under it");
    }

    private static uint Hex(Color color) => (uint)color.ToArgb() & 0xFFFFFF;

    private static uint At(uint[] pixels, int x, int y) => pixels[(y * Width) + x] & 0xFFFFFF;

    /// <summary>A button as <see cref="Paint.Button"/> draws it, as 0xRRGGBB pixels, top row first.</summary>
    private static uint[] Draw(Look look, ButtonKind kind, uint state = 0, bool hot = false, int height = Height)
    {
        using var fonts = new Fonts(look, 96);
        return Picture(Width, height, dc =>
        {
            var item = new DRAWITEMSTRUCT { hDC = dc, itemState = state, rcItem = new RECT { right = Width, bottom = height } };
            Paint.Button(&item, look, fonts, kind, look.Card, "Hang up", Glyph.HangUp, hot);
        });
    }

    /// <summary>What something draws, as 0xRRGGBB pixels, top row first.</summary>
    internal static uint[] Picture(int width, int height, Action<HDC> draw)
    {
        HDC dc = CreateCompatibleDC(HDC.NULL);
        var info = new BITMAPINFO();
        info.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = width;
        info.bmiHeader.biHeight = -height;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = BI.BI_RGB;
        void* bits = null;
        HBITMAP bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &bits, HANDLE.NULL, 0);
        HGDIOBJ previous = SelectObject(dc, bitmap);
        try
        {
            draw(dc);
            GdiFlush();
            return new ReadOnlySpan<uint>(bits, width * height).ToArray();
        }
        finally
        {
            SelectObject(dc, previous);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }
}
