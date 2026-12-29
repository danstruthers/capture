using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Capture.Appearance;

internal enum Glyph
{
    Handset,
    Camera,
    CameraOff,
    Mic,
    MicOff,
    HangUp,
    Screen,
    Pause,
    Play,
}

/// <summary>
/// The admin UI's icons, in plain strokes on a grid of 24 by 24, as SVG paths (its icons.tsx), so that
/// one is copied from there as it is; and three of the same kind that it has no use for: Screen, Pause
/// and Play.
/// </summary>
internal static partial class Icons
{
    /// <summary>The grid's side, and how wide a stroke is on it.</summary>
    public const float Grid = 24, Stroke = 1.8f;

    private static readonly ConcurrentDictionary<Glyph, GraphicsPath> Paths = new();

    /// <summary>An icon's strokes, on the grid: the caller's own copy.</summary>
    public static GraphicsPath PathOf(Glyph icon)
    {
        GraphicsPath path = Paths.GetOrAdd(icon, static wanted => Parse(Text(wanted)));
        lock (path)
        {
            return (GraphicsPath)path.Clone();
        }
    }

    /// <summary>
    /// The strokes of an SVG path, of the commands the icons use: M, L, H, V, C, S, A (circles) and Z,
    /// in capitals (places) and not (steps). Any other is a <see cref="FormatException"/>.
    /// </summary>
    internal static GraphicsPath Parse(string text)
    {
        var path = new GraphicsPath();
        PointF at = default, start = default, control = default;
        char command = '\0';
        MatchCollection tokens = Token().Matches(text);
        int next = 0;
        float Number() => next < tokens.Count && float.TryParse(tokens[next++].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out float number)
            ? number
            : throw new FormatException($"A number is missing in the path {text}");

        while (next < tokens.Count)
        {
            string token = tokens[next].Value;
            if (char.IsLetter(token[0]))
            {
                command = token[0];
                next++;
            }

            bool step = char.IsLower(command);
            PointF Place()
            {
                float x = Number(), y = Number();
                return step ? new PointF(at.X + x, at.Y + y) : new PointF(x, y);
            }

            char kind = char.ToUpperInvariant(command);
            switch (kind)
            {
                case 'M':
                    path.StartFigure();
                    start = at = Place();
                    command = step ? 'l' : 'L'; // more places after it are lines
                    break;

                case 'L':
                    Line(Place());
                    break;

                case 'H':
                    float x = Number();
                    Line(at with { X = step ? at.X + x : x });
                    break;

                case 'V':
                    float y = Number();
                    Line(at with { Y = step ? at.Y + y : y });
                    break;

                case 'C' or 'S':
                    // S goes on from the curve before it: its first control point mirrors that one's last.
                    PointF first = kind == 'C' ? Place() : new PointF((2 * at.X) - control.X, (2 * at.Y) - control.Y);
                    PointF second = Place(), end = Place();
                    path.AddBezier(at, first, second, end);
                    at = end;
                    control = second;
                    continue;

                case 'A':
                    float radius = Number(), other = Number(), turned = Number();
                    bool large = Number() != 0, clockwise = Number() != 0;
                    if (radius != other || turned != 0)
                    {
                        throw new FormatException($"An arc that is not a circle's in the path {text}");
                    }

                    PointF to = Place();
                    Arc(path, at, to, radius, large, clockwise);
                    at = to;
                    break;

                case 'Z':
                    path.CloseFigure();
                    at = start;
                    command = '\0'; // nothing goes on from it but another command
                    break;

                default:
                    throw new FormatException($"The path {text} has a command the icons do not: {command}");
            }

            control = at;
        }

        return path;

        void Line(PointF to)
        {
            path.AddLine(at, to);
            at = to;
        }
    }

    /// <summary>A circle's arc from one point to another: its centre, and the angles GDI+ wants, worked out from the points (SVG 1.1, F.6.5).</summary>
    private static void Arc(GraphicsPath path, PointF from, PointF to, float radius, bool large, bool clockwise)
    {
        double halfX = (from.X - to.X) / 2.0, halfY = (from.Y - to.Y) / 2.0;
        double half = Math.Sqrt((halfX * halfX) + (halfY * halfY));
        if (half == 0)
        {
            return;
        }

        double r = Math.Max(radius, half); // one too small to reach is made to
        double away = Math.Sqrt(Math.Max(0, (r * r) - (half * half))) / half * (large == clockwise ? -1 : 1);
        double centerX = ((from.X + to.X) / 2.0) + (away * halfY), centerY = ((from.Y + to.Y) / 2.0) - (away * halfX);
        double begin = Math.Atan2(from.Y - centerY, from.X - centerX) * 180 / Math.PI;
        double sweep = (Math.Atan2(to.Y - centerY, to.X - centerX) * 180 / Math.PI) - begin;
        if (clockwise && sweep < 0)
        {
            sweep += 360;
        }
        else if (!clockwise && sweep > 0)
        {
            sweep -= 360;
        }

        path.AddArc((float)(centerX - r), (float)(centerY - r), (float)(2 * r), (float)(2 * r), (float)begin, (float)sweep);
    }

    private static string Text(Glyph icon) => icon switch
    {
        Glyph.Handset => "M5 4h4l2 5-2.5 1.5a11 11 0 0 0 5 5L15 13l5 2v4a2 2 0 0 1-2 2A16 16 0 0 1 3 6a2 2 0 0 1 2-2",
        Glyph.Camera => "M3 7h12v10H3zM15 10l6-3v10l-6-3",
        Glyph.CameraOff => "M3 7h12v10H3zM15 10l6-3v10l-6-3M3 3l18 18",
        Glyph.Mic => "M9 4h6v9H9zM5 11v1a7 7 0 0 0 14 0v-1M12 19v3",
        Glyph.MicOff => "M9 4h6v9H9zM5 11v1a7 7 0 0 0 14 0v-1M12 19v3M3 3l18 18",
        Glyph.HangUp => "M3 14.5c0-3 4-5.5 9-5.5s9 2.5 9 5.5V17l-5-1.5v-2.7c-2.6-.8-5.4-.8-8 0v2.7L3 17z",
        Glyph.Screen => "M3 5h18v11H3zM12 16v4M8 20h8",
        Glyph.Pause => "M8 5v14M16 5v14",
        Glyph.Play => "M8 5l11 7-11 7z",
        _ => throw new ArgumentOutOfRangeException(nameof(icon)),
    };

    [GeneratedRegex(@"[A-Za-z]|[-+]?(?:\d+\.?\d*|\.\d+)")]
    private static partial Regex Token();
}
