using System.Text.Json.Serialization;

namespace Capture;

/// <summary>A rectangle on the desktop, in desktop pixels (the primary screen's top-left corner is 0, 0).</summary>
internal readonly record struct DesktopRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;

    public int Bottom => Top + Height;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>The part of this rectangle inside <paramref name="other"/>; empty if none.</summary>
    public DesktopRect Intersect(DesktopRect other)
    {
        int left = Math.Max(Left, other.Left);
        int top = Math.Max(Top, other.Top);
        int right = Math.Min(Right, other.Right);
        int bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? new DesktopRect(left, top, right - left, bottom - top) : default;
    }

    /// <summary>The same rectangle moved by <paramref name="x"/>, <paramref name="y"/>.</summary>
    public DesktopRect Offset(int x, int y) => this with { Left = Left + x, Top = Top + y };

    public override string ToString() => $"{Width}x{Height} at {Left},{Top}";
}

/// <summary>What a redaction hides, which decides whether it does anything to the sound.</summary>
internal enum RedactionKind
{
    /// <summary>Payment card details being collected or shown (PCI DSS): the sound is muted or garbled too.</summary>
    Pci,

    /// <summary>Other sensitive data being collected or shown: the sound is muted or garbled too.</summary>
    Sensitive,

    /// <summary>Only what is on the screen: the sound is left alone. Every redaction set in the options is one.</summary>
    Display,
}

/// <summary>How a redaction hides its area.</summary>
internal enum RedactionVideo
{
    /// <summary>A box of one colour (<see cref="RedactionColor"/>) with "REDACTED" across it.</summary>
    Blank,

    /// <summary>
    /// The picture blurred beyond reading: averaged over blocks the size of a word, which is all
    /// that is kept of it, then smoothed between them. "REDACTED" is written across it.
    /// </summary>
    Blur,
}

/// <summary>The colour of a blank redaction; its text is in the colour that stands out against it.</summary>
internal enum RedactionColor
{
    Black,
    White,

    /// <summary>50% grey.</summary>
    Gray,
}

/// <summary>What a redaction does to the sound while it is there.</summary>
internal enum RedactionAudio
{
    /// <summary>Nothing: the only choice for <see cref="RedactionKind.Display"/>.</summary>
    None,

    /// <summary>Silence.</summary>
    Mute,

    /// <summary>
    /// Speech turned into a muted horn's "wah-wah" that follows its loudness and pitch: it still
    /// sounds like talking, but none of the speech's own sound is kept, so it cannot be understood.
    /// </summary>
    Garble,
}

internal static class RedactionKinds
{
    /// <summary>Whether a redaction of this kind mutes or garbles the sound: only for data being collected, which may be said aloud.</summary>
    public static bool AffectsAudio(this RedactionKind kind) => kind is RedactionKind.Pci or RedactionKind.Sensitive;

    /// <summary>What the box says under "REDACTED"; null for nothing.</summary>
    public static string? Label(this RedactionKind kind) => kind switch
    {
        RedactionKind.Pci => "PCI",
        RedactionKind.Sensitive => "Sensitive",
        _ => null,
    };

    /// <summary>
    /// What a redaction of this kind does to the sound, given what was asked for (null: the
    /// default, <see cref="RedactionAudio.Mute"/> for the kinds that affect it). Throws
    /// <see cref="ArgumentException"/> for what the kind does not allow.
    /// </summary>
    public static RedactionAudio AudioFor(this RedactionKind kind, RedactionAudio? asked) => (kind.AffectsAudio(), asked) switch
    {
        (true, null) => RedactionAudio.Mute,
        (true, RedactionAudio.None) => throw new ArgumentException($"A {kind.ToString().ToLowerInvariant()} redaction mutes or garbles the sound."),
        (true, { } audio) => audio,
        (false, null or RedactionAudio.None) => RedactionAudio.None,
        (false, _) => throw new ArgumentException("A display redaction leaves the sound alone: only pci and sensitive ones mute or garble it."),
    };
}

/// <summary>How a redaction looks: blank in a colour, or blurred.</summary>
internal readonly record struct RedactionLook(RedactionVideo Video = RedactionVideo.Blank, RedactionColor Color = RedactionColor.Black)
{
    /// <summary>"black", "white", "gray" (or "grey") or "blur"; throws <see cref="FormatException"/> for anything else.</summary>
    public static RedactionLook Parse(string text) => text.Trim().ToLowerInvariant() switch
    {
        "black" => new(RedactionVideo.Blank, RedactionColor.Black),
        "white" => new(RedactionVideo.Blank, RedactionColor.White),
        "gray" or "grey" => new(RedactionVideo.Blank, RedactionColor.Gray),
        "blur" => new(RedactionVideo.Blur),
        _ => throw new FormatException($"'{text}' is not black, white, gray or blur"),
    };

    public override string ToString() => Video == RedactionVideo.Blur ? "blur" : Color.ToString().ToLowerInvariant();
}

/// <summary>An area of the screens hidden, blank or blurred with "REDACTED" across it, in everything captured while it is there.</summary>
/// <param name="Id">Names it in later requests: counts up from 1, and is never used again while the capture client runs.</param>
/// <param name="Fixed">Set in the options (--redact): there all the time, and nobody can move or remove it.</param>
/// <param name="Color">For a blank one, its colour (a blurred one keeps it, unused, for when it is made blank).</param>
internal sealed record Redaction(
    int Id,
    RedactionKind Kind,
    int Left,
    int Top,
    int Width,
    int Height,
    bool Fixed = false,
    RedactionVideo Video = RedactionVideo.Blank,
    RedactionColor Color = RedactionColor.Black,
    RedactionAudio Audio = RedactionAudio.None)
{
    [JsonIgnore]
    public DesktopRect Area => new(Left, Top, Width, Height);

    [JsonIgnore]
    public RedactionLook Look => new(Video, Color);
}

/// <summary>A screen whose capture is paused on its own, and why.</summary>
internal sealed record PausedScreen(int Screen, PauseReason Reason);

/// <summary>What the screens show at one moment; <see cref="Version"/> changes whenever it does.</summary>
/// <param name="Redactions">Those set in the options (--redact) first, then the others oldest first: the order they are painted in.</param>
/// <param name="PausedScreens">By screen number.</param>
internal sealed record ScreenPrivacy(int Version, IReadOnlyList<Redaction> Redactions, IReadOnlyList<PausedScreen> PausedScreens)
{
    public static ScreenPrivacy None { get; } = new(0, [], []);

    /// <summary>Why this screen is paused; null if it is not.</summary>
    public PauseReason? PausedFor(int screen) => PausedScreens.FirstOrDefault(paused => paused.Screen == screen)?.Reason;
}

/// <summary>
/// What is kept out of the capture apart from pausing the recording: areas of the screens hidden
/// (redactions), whole screens and the camera paused on their own, and the microphones and the
/// speakers paused on their own. Everything captured while one of these is on is affected,
/// recordings and viewers alike: each screen's stream paints the redactions, and shows PAUSED (the
/// card, or a box over it in the whole-desktop stream) in place of a paused screen; the audio mixer
/// mutes or garbles what it may not keep.
/// <para>
/// As with <see cref="PauseTimeline"/>, the mixer asks about the time its audio was captured, which
/// is a little in the past; the times the sound was muted or garbled are kept for the last minute.
/// </para>
/// <para>Threads: any. The video pipelines read <see cref="Screens"/> and <see cref="Camera"/> without a lock.</para>
/// </summary>
internal sealed class Privacy
{
    /// <summary>The smallest width and height of a redaction, in pixels.</summary>
    public const int MinSize = 4;

    private readonly object _lock = new();
    private readonly PauseTimeline _muted;    // while a redaction mutes the sound
    private readonly PauseTimeline _garbled;  // while a redaction garbles it (and none mutes it)
    private volatile ScreenPrivacy _screens = ScreenPrivacy.None;
    private volatile Box<PauseReason>? _camera;
    private int _nextId = 1;

    public Privacy(MediaClock clock)
    {
        _muted = new PauseTimeline(clock);
        _garbled = new PauseTimeline(clock);
        Microphone = new PauseTimeline(clock);
        Speakers = new PauseTimeline(clock);
    }

    /// <summary>The redactions and the paused screens, now.</summary>
    public ScreenPrivacy Screens => _screens;

    /// <summary>Why the camera is paused on its own; null if it is not.</summary>
    public PauseReason? Camera => _camera?.Value;

    /// <summary>When the recording devices (microphones) were paused.</summary>
    public PauseTimeline Microphone { get; }

    /// <summary>When the playback devices (speakers, recorded as what they play) were paused.</summary>
    public PauseTimeline Speakers { get; }

    /// <summary>What the redactions do to the sound now: muting wins over garbling.</summary>
    public RedactionAudio Audio => AudioOf(_screens.Redactions);

    /// <summary>Whether a redaction muted the sound for any part of the time from <paramref name="start"/> up to <paramref name="end"/> (session time).</summary>
    public bool MutedDuring(long start, long end) => _muted.Overlaps(start, end);

    /// <summary>Whether a redaction garbled the sound for any part of that time.</summary>
    public bool GarbledDuring(long start, long end) => _garbled.Overlaps(start, end);

    /// <summary>
    /// Redacts <paramref name="area"/> from now on, as <paramref name="look"/> says; what it does to
    /// the sound follows from the kind (<see cref="RedactionKinds.AudioFor"/>, which throws
    /// <see cref="ArgumentException"/> for what the kind does not allow). There can be any number.
    /// </summary>
    public Redaction Add(DesktopRect area, RedactionKind kind, RedactionLook look = default, RedactionAudio? audio = null)
    {
        CheckSize(area);
        RedactionAudio sound = kind.AudioFor(audio);
        lock (_lock)
        {
            var redaction = new Redaction(_nextId++, kind, area.Left, area.Top, area.Width, area.Height, Video: look.Video, Color: look.Color, Audio: sound);
            Publish([.. _screens.Redactions, redaction], _screens.PausedScreens);
            return redaction;
        }
    }

    /// <summary>
    /// Moves or resizes a redaction, or changes its kind, look or sound; what is null stays as it
    /// is (a new kind that does not allow the sound it had gets its default). The change is made at
    /// once, so the area is never left uncovered in between. Null if there is no redaction with
    /// this id; throws <see cref="InvalidOperationException"/> for one set in the options, and
    /// <see cref="ArgumentException"/> for a sound the kind does not allow.
    /// </summary>
    public Redaction? Update(int id, DesktopRect? area, RedactionKind? kind = null, RedactionVideo? video = null, RedactionColor? color = null, RedactionAudio? audio = null)
    {
        if (area is { } given)
        {
            CheckSize(given);
        }

        lock (_lock)
        {
            int index = IndexOf(id);
            if (index < 0)
            {
                return null;
            }

            Redaction old = _screens.Redactions[index];
            RefuseIfFixed(old);
            DesktopRect rect = area ?? old.Area;
            RedactionKind newKind = kind ?? old.Kind;
            RedactionAudio sound = audio is not null ? newKind.AudioFor(audio)
                : newKind.AffectsAudio() == old.Kind.AffectsAudio() ? old.Audio
                : newKind.AudioFor(null);
            Redaction updated = old with
            {
                Kind = newKind,
                Left = rect.Left,
                Top = rect.Top,
                Width = rect.Width,
                Height = rect.Height,
                Video = video ?? old.Video,
                Color = color ?? old.Color,
                Audio = sound,
            };
            Redaction[] items = [.. _screens.Redactions];
            items[index] = updated;
            Publish(items, _screens.PausedScreens);
            return updated;
        }
    }

    /// <summary>Stops redacting one area; false if there is no redaction with this id. Throws <see cref="InvalidOperationException"/> for one set in the options.</summary>
    public bool Remove(int id)
    {
        lock (_lock)
        {
            int index = IndexOf(id);
            if (index < 0)
            {
                return false;
            }

            RefuseIfFixed(_screens.Redactions[index]);
            Publish([.. _screens.Redactions.Where((_, i) => i != index)], _screens.PausedScreens);
            return true;
        }
    }

    /// <summary>Stops every redaction but those set in the options; returns how many it stopped.</summary>
    public int Clear()
    {
        lock (_lock)
        {
            Redaction[] kept = [.. _screens.Redactions.Where(redaction => redaction.Fixed)];
            int cleared = _screens.Redactions.Count - kept.Length;
            if (cleared > 0)
            {
                Publish(kept, _screens.PausedScreens);
            }

            return cleared;
        }
    }

    /// <summary>
    /// Makes these the redactions set in the options, in place of the ones there were: when the
    /// screens change, the areas given relative to a screen move with them. They keep their ids, in
    /// order. They never do anything to the sound.
    /// </summary>
    public void SetFixed(IReadOnlyList<(DesktopRect Area, RedactionLook Look)> areas)
    {
        lock (_lock)
        {
            Redaction[] old = [.. _screens.Redactions.Where(redaction => redaction.Fixed)];
            if (old.Select(redaction => (redaction.Area, redaction.Look)).SequenceEqual(areas))
            {
                return;
            }

            Redaction[] fixedOnes = [.. areas.Select((wanted, i) =>
            {
                (DesktopRect area, RedactionLook look) = wanted;
                return i < old.Length
                    ? old[i] with { Left = area.Left, Top = area.Top, Width = area.Width, Height = area.Height, Video = look.Video, Color = look.Color }
                    : new Redaction(_nextId++, RedactionKind.Display, area.Left, area.Top, area.Width, area.Height, Fixed: true, Video: look.Video, Color: look.Color);
            })];
            Publish([.. fixedOnes, .. _screens.Redactions.Where(redaction => !redaction.Fixed)], _screens.PausedScreens);
        }
    }

    /// <summary>Pauses the capture of one screen, for a reason (another reason for a paused screen replaces the first), or (null) resumes it.</summary>
    public void PauseScreen(int screen, PauseReason? reason)
    {
        lock (_lock)
        {
            if (_screens.PausedFor(screen) == reason)
            {
                return;
            }

            IEnumerable<PausedScreen> others = _screens.PausedScreens.Where(paused => paused.Screen != screen);
            PausedScreen[] paused = reason is { } r ? [.. others, new PausedScreen(screen, r)] : [.. others];
            Publish(_screens.Redactions, [.. paused.OrderBy(p => p.Screen)]);
        }
    }

    /// <summary>Pauses the camera, for a reason, or (null) resumes it.</summary>
    public void PauseCamera(PauseReason? reason) => _camera = reason is { } r ? new Box<PauseReason>(r) : null;

    /// <summary>What these redactions do to the sound together: muting wins over garbling.</summary>
    public static RedactionAudio AudioOf(IReadOnlyList<Redaction> redactions) =>
        redactions.Any(redaction => redaction.Audio == RedactionAudio.Mute) ? RedactionAudio.Mute
        : redactions.Any(redaction => redaction.Audio == RedactionAudio.Garble) ? RedactionAudio.Garble
        : RedactionAudio.None;

    private static void CheckSize(DesktopRect area)
    {
        if (area.Width < MinSize || area.Height < MinSize)
        {
            throw new ArgumentOutOfRangeException(nameof(area), $"A redaction has to be at least {MinSize}x{MinSize} pixels.");
        }
    }

    private static void RefuseIfFixed(Redaction redaction)
    {
        if (redaction.Fixed)
        {
            throw new InvalidOperationException($"Redaction {redaction.Id} is set in the capture client's options (--redact); it cannot be changed from here.");
        }
    }

    private int IndexOf(int id)
    {
        IReadOnlyList<Redaction> items = _screens.Redactions;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Makes these what the screens show, and notes when the sound starts or stops being muted or garbled. Under the lock.</summary>
    private void Publish(IReadOnlyList<Redaction> redactions, IReadOnlyList<PausedScreen> pausedScreens)
    {
        RedactionAudio audio = AudioOf(redactions);
        Follow(_muted, audio == RedactionAudio.Mute);
        Follow(_garbled, audio == RedactionAudio.Garble);
        _screens = new ScreenPrivacy(_screens.Version + 1, redactions, pausedScreens);
    }

    private static void Follow(PauseTimeline timeline, bool on)
    {
        if (on && timeline.Current is null)
        {
            timeline.Begin(PauseReason.Privacy);
        }
        else if (!on)
        {
            timeline.End();
        }
    }

    /// <summary>A value that can be swapped in and out as a whole, without a lock.</summary>
    private sealed record Box<T>(T Value);
}

/// <summary>
/// Where a redaction goes, as given: an area in desktop pixels, an area on a screen (relative to its
/// top-left corner), a whole screen, or every screen captured (<see cref="AllScreens"/>).
/// <see cref="Privacy"/> keeps redactions in desktop pixels; the capture session works those out
/// from this, again whenever the screens change.
/// </summary>
internal readonly record struct RedactionPlace(DesktopRect? Area, int? Screen)
{
    /// <summary>The <see cref="Screen"/> that stands for every screen being captured: "all".</summary>
    public const int AllScreens = 0;

    /// <summary>
    /// "left,top,width,height" (desktop pixels), "screen:left,top,width,height" (on that screen),
    /// "screen" (all of it) or "all" (every screen). Throws <see cref="FormatException"/> for anything else.
    /// </summary>
    public static RedactionPlace Parse(string text)
    {
        if (text.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return new RedactionPlace(null, AllScreens);
        }

        string[] parts = text.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length > 2)
        {
            throw new FormatException("more than one ':'");
        }

        int? screen = parts.Length == 2 || !parts[0].Contains(',') ? Number(parts[0], min: 1) : null;
        string? area = parts.Length == 2 ? parts[1] : screen is null ? parts[0] : null;
        if (area is null)
        {
            return new RedactionPlace(null, screen);
        }

        string[] values = area.Split(',', StringSplitOptions.TrimEntries);
        if (values.Length != 4)
        {
            throw new FormatException("the area is left,top,width,height");
        }

        return new RedactionPlace(new DesktopRect(Number(values[0]), Number(values[1]), Number(values[2], min: 1), Number(values[3], min: 1)), screen);
    }

    public override string ToString() => (Area, Screen) switch
    {
        (null, AllScreens) => "every screen",
        ({ } area, { } screen) => $"{area} on screen {screen}",
        ({ } area, null) => area.ToString(),
        (null, { } screen) => $"all of screen {screen}",
        _ => "nowhere",
    };

    private static int Number(string text, int min = int.MinValue) =>
        int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int value) && value >= min
            ? value
            : throw new FormatException($"'{text}' is not {(min > 0 ? "a whole number above 0" : "a whole number")}");
}

/// <summary>A redaction set in the options (--redact): where it goes, and how it looks ("1:0,1040,1920,40/gray").</summary>
internal readonly record struct FixedRedaction(RedactionPlace Place, RedactionLook Look)
{
    /// <summary>A <see cref="RedactionPlace"/>, then optionally "/" and a <see cref="RedactionLook"/> (black when not given).</summary>
    public static FixedRedaction Parse(string text)
    {
        int slash = text.IndexOf('/');
        return slash < 0
            ? new FixedRedaction(RedactionPlace.Parse(text), default)
            : new FixedRedaction(RedactionPlace.Parse(text[..slash]), RedactionLook.Parse(text[(slash + 1)..]));
    }

    public override string ToString() => Look == default ? Place.ToString() : $"{Place}, {Look}";
}
