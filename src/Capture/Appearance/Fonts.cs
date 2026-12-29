using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Appearance;

/// <summary>The fonts of a look (<see cref="Look"/>) at a screen's DPI, for GDI. Belongs to the thread of the window that uses it.</summary>
internal sealed unsafe class Fonts : IDisposable
{
    private readonly List<HFONT> _made = [];

    public Fonts(Look look, uint dpi)
    {
        Dpi = dpi;
        Body = Make(look.BodyFont, look.BaseText, FW.FW_NORMAL);
        Bold = Make(look.BodyFont, look.BaseText, FW.FW_BOLD);
        Caller = Make(look.BodyFont, look.CallerText, FW.FW_BOLD);
        Face = Make(look.BodyFont, look.FaceText, FW.FW_BOLD);
        Time = Make(look.MonoFont, look.SmallText, FW.FW_NORMAL);
        Button = Make(look.MonoFont, look.SmallText, FW.FW_BOLD);
        Key = Make(look.MonoFont, look.BaseText, FW.FW_BOLD);
        Label = Make(look.MonoFont, look.LabelText, FW.FW_BOLD);
    }

    public uint Dpi { get; }

    /// <summary>Ordinary words.</summary>
    public HFONT Body { get; }

    /// <summary>A name among them.</summary>
    public HFONT Bold { get; }

    /// <summary>Who calls, large.</summary>
    public HFONT Caller { get; }

    /// <summary>The letters that stand for someone, where their picture would be.</summary>
    public HFONT Face { get; }

    /// <summary>A number, or how long a call has lasted.</summary>
    public HFONT Time { get; }

    /// <summary>A button's words.</summary>
    public HFONT Button { get; }

    /// <summary>A key of the dial pad.</summary>
    public HFONT Key { get; }

    /// <summary>A field's name, and a round button's.</summary>
    public HFONT Label { get; }

    /// <summary>A length at 96 DPI, on this screen.</summary>
    public int Scale(float logical) => (int)MathF.Round(logical * Dpi / 96f, MidpointRounding.AwayFromZero);

    public void Dispose()
    {
        foreach (HFONT font in _made)
        {
            DeleteObject(font);
        }

        _made.Clear();
    }

    private HFONT Make(string name, float pixels, int weight)
    {
        fixed (char* face = name)
        {
            HFONT font = CreateFontW(-Scale(pixels), 0, 0, 0, weight, 0, 0, 0, DEFAULT.DEFAULT_CHARSET, OUT.OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT.DEFAULT_PITCH | FF_DONTCARE, face);
            _made.Add(font);
            return font;
        }
    }
}
