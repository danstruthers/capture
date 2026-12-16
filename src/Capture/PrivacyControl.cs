using Capture.Audio;
using Capture.Output;
using Capture.Video;

namespace Capture;

/// <summary>
/// Carries out the privacy requests: redactions, and screens, the cameras, the microphones or the
/// speakers paused on their own. Each change is checked against the screens being captured, made
/// in <see cref="Privacy"/> (which the streams and the audio follow), logged, and written in the
/// event log of every file being recorded; <see cref="Changed"/> then tells the session, which sends
/// viewers the new state.
/// <para>Threads: any; requests arrive on the server's threads.</para>
/// </summary>
internal sealed class PrivacyControl
{
    private readonly Privacy _privacy;
    private readonly IReadOnlyList<FixedRedaction> _fixed;
    private readonly Func<IReadOnlyList<DisplayInfo>> _displays;
    private readonly Action<RecordingEvent> _note;
    private readonly bool _audio;

    /// <param name="privacy">What the streams and the audio follow.</param>
    /// <param name="fixedRedactions">The redactions set in the options (--redact), which cannot be changed or removed.</param>
    /// <param name="displays">The screens being captured now.</param>
    /// <param name="note">Writes an event in the event log of every file being recorded (<see cref="Mp4Recorder.Note"/>).</param>
    /// <param name="audio">Whether audio is on: without it, the microphones and the speakers cannot be paused.</param>
    public PrivacyControl(Privacy privacy, IReadOnlyList<FixedRedaction> fixedRedactions, Func<IReadOnlyList<DisplayInfo>> displays, Action<RecordingEvent> note, bool audio)
    {
        _privacy = privacy;
        _fixed = fixedRedactions;
        _displays = displays;
        _note = note;
        _audio = audio;
    }

    /// <summary>Raised after a request changed what is kept out of the capture.</summary>
    public event Action? Changed;

    /// <summary>
    /// Hides an area of the screens from now on, moves one, changes how it looks or sounds, or
    /// stops. An area is cut to the screens being captured. Every screen's stream, recorded or
    /// watched, shows the redactions from its next picture; while a pci or sensitive redaction is there,
    /// the audio is silence or garbled (and is still recorded). Redactions set in the options
    /// (--redact) cannot be changed or removed.
    /// </summary>
    /// <exception cref="RefusedException">The request cannot be carried out; nothing changed.</exception>
    public void Redact(RedactRequest request)
    {
        RedactionAudio audioBefore = _privacy.Audio;
        try
        {
            switch (request.Action)
            {
                case RedactAction.Add:
                    var look = new RedactionLook(request.Video ?? RedactionVideo.Blank, request.Color ?? RedactionColor.Black);
                    Redaction added = _privacy.Add(Place(new RedactionPlace(request.Area, request.Screen)), request.Kind!.Value, look, request.Audio);
                    Log.Info($"Redacting {added.Area} (redaction {added.Id}: {added.Describe()}).");
                    Note("redact", $"redaction {added.Id} added over {added.Area}: {added.Describe()}", redaction: added);
                    break;

                case RedactAction.Update:
                    int id = request.Redaction!.Value;
                    DesktopRect? area = request.Area is not null || request.Screen is not null ? Place(new RedactionPlace(request.Area, request.Screen)) : null;
                    Redaction updated = _privacy.Update(id, area, request.Kind, request.Video, request.Color, request.Audio) ?? throw NoSuchRedaction(id);
                    Log.Info($"Redaction {id} is now {updated.Area} ({updated.Describe()}).");
                    Note("redact", $"redaction {id} is now over {updated.Area}: {updated.Describe()}", redaction: updated);
                    break;

                case RedactAction.Remove:
                    Redaction? removed = _privacy.Screens.Redactions.FirstOrDefault(redaction => redaction.Id == request.Redaction);
                    if (!_privacy.Remove(request.Redaction!.Value))
                    {
                        throw NoSuchRedaction(request.Redaction.Value);
                    }

                    Log.Info($"Stopped redaction {request.Redaction}; {Count(_privacy.Screens.Redactions.Count, "redaction")} left.");
                    Note("redact", $"redaction {request.Redaction} removed", redaction: removed);
                    break;

                default:
                    int cleared = _privacy.Clear();
                    Log.Info(cleared == 0 ? "No redaction to stop." : $"Stopped {Count(cleared, "redaction")}.");
                    if (cleared > 0)
                    {
                        Note("redact", $"{Count(cleared, "redaction")} removed: every one but those set in the options and kept by privacy rules");
                    }

                    break;
            }
        }
        catch (Exception ex) when (ex is (InvalidOperationException or ArgumentException) and not RefusedException)
        {
            throw new RefusedException(ex.Message, ex); // one set in the options, or a sound its kind does not allow (Privacy throws these)
        }

        NoteSoundChange(audioBefore);
        Changed?.Invoke();
    }

    /// <summary>
    /// Puts the privacy rules' redactions over the windows they match now (<paramref name="wanted"/>),
    /// where <see cref="Placed"/> says. Logs, and writes in the recordings' event logs, each one that
    /// begins (where) and ends; one that only follows its window as it moves is not written down
    /// each time.
    /// </summary>
    public void ApplyRules(IReadOnlyList<RuleRedaction> wanted)
    {
        DesktopRect bounds = DesktopRect.Bounds(_displays().Select(display => display.Rect));
        RuleRedaction[] onScreens = [.. Placed(wanted, bounds)];
        RedactionAudio audioBefore = _privacy.Audio;
        int versionBefore = _privacy.Screens.Version;
        (IReadOnlyList<Redaction> began, IReadOnlyList<Redaction> ended) = _privacy.SetRuled(onScreens);
        foreach (Redaction redaction in began)
        {
            string title = onScreens.First(rule => rule.Window == redaction.Window).Title;
            Log.Info($"Privacy rule \"{redaction.Rule}\": redacting the window \"{title}\" at {redaction.Area} (redaction {redaction.Id}: {redaction.Describe()}).");
            Note("redact", $"redaction {redaction.Id} added over {redaction.Area} by the privacy rule \"{redaction.Rule}\", for the window \"{title}\": {redaction.Describe()}", redaction: redaction);
        }

        foreach (Redaction redaction in ended)
        {
            Log.Info($"Privacy rule \"{redaction.Rule}\": redaction {redaction.Id} ended; its window has gone, or no longer matches.");
            Note("redact", $"redaction {redaction.Id} removed: the window the privacy rule \"{redaction.Rule}\" kept it over has gone, or no longer matches", redaction: redaction);
        }

        NoteSoundChange(audioBefore);
        if (_privacy.Screens.Version != versionBefore)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Where the privacy rules' redactions go: over their windows, cut to the screens being
    /// captured (<paramref name="screens"/>). A window with too little of it on them to redact
    /// (<see cref="Privacy.Hides"/>) keeps its redaction over all of it all the same, as its own
    /// picture is captured wherever it is (--window-source window), and its redaction there covers
    /// all of that picture: off the screens it covers nothing on them. Only a window too small to
    /// redact at all gets none.
    /// </summary>
    internal static IEnumerable<RuleRedaction> Placed(IReadOnlyList<RuleRedaction> wanted, DesktopRect screens)
    {
        foreach (RuleRedaction rule in wanted)
        {
            DesktopRect onScreens = rule.Area.Intersect(screens);
            if (Privacy.Hides(onScreens))
            {
                yield return rule with { Area = onScreens };
            }
            else if (Privacy.Hides(rule.Area))
            {
                yield return rule;
            }
        }
    }

    /// <summary>Pauses a screen on its own (its streams show PAUSED over it), or with a null reason captures it again.</summary>
    /// <exception cref="RefusedException">The screen is not being captured.</exception>
    public void PauseScreen(int number, PauseReason? reason)
    {
        IReadOnlyList<DisplayInfo> displays = _displays();
        if (reason is not null && !displays.Any(display => display.Number == number))
        {
            throw new RefusedException(RedactionPlace.NotCaptured(number, displays));
        }

        if (_privacy.PauseScreen(number, reason))
        {
            Log.Info(reason is { } r ? $"Screen {number} is paused ({r.Label()}): it is not recorded or streamed, and shows PAUSED instead." : $"Screen {number} is captured again.");
            Note(reason is null ? "resume-screen" : "pause-screen", reason is { } why ? $"screen {number} paused for {why.Label()}" : $"screen {number} resumed", reason, number);
            Changed?.Invoke();
        }
    }

    /// <summary>Pauses the cameras on their own, every one of them together (each shows the PAUSED card), or with a null reason captures them again.</summary>
    public void PauseCamera(PauseReason? reason)
    {
        if (_privacy.PauseCamera(reason))
        {
            Log.Info(reason is { } r ? $"The cameras are paused ({r.Label()}): every camera shows the PAUSED card and is not captured." : "The cameras are captured again.");
            Note(reason is null ? "resume-camera" : "pause-camera", reason is { } why ? $"the cameras paused for {why.Label()}" : "the cameras resumed", reason);
            Changed?.Invoke();
        }
    }

    /// <summary>Pauses the microphones or the speakers on their own (the audio goes on, as silence from them), or with a null reason resumes them.</summary>
    /// <exception cref="RefusedException">Audio is off.</exception>
    public void PauseAudio(AudioDeviceKind kind, PauseReason? reason)
    {
        if (!_audio)
        {
            throw new RefusedException("Audio is turned off on the capture client (--no-audio).");
        }

        if (_privacy.PauseAudio(kind, reason))
        {
            string devices = kind == AudioDeviceKind.Input ? "microphones" : "speakers";
            Log.Info(reason is { } r ? $"The {devices} are paused ({r.Label()}): silence from them is recorded." : $"The {devices} are recorded again.");
            Note(reason is null ? $"resume-{devices}" : $"pause-{devices}", reason is { } why ? $"the {devices} paused for {why.Label()}" : $"the {devices} resumed", reason);
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Puts the redactions set in the options (--redact) where they belong on the screens as they
    /// are now: at the start, and whenever the screens change. One that does not fit is left out,
    /// with a warning, until it does.
    /// </summary>
    public void PlaceFixed()
    {
        IReadOnlyList<DisplayInfo> displays = _displays();
        var areas = new List<(DesktopRect Area, RedactionLook Look)>();
        foreach (FixedRedaction redaction in _fixed)
        {
            if (redaction.Place.TryResolve(displays, out DesktopRect area, out string? problem))
            {
                areas.Add((area, redaction.Look));
            }
            else
            {
                Log.Warn($"--redact {redaction}: {problem} It is left out until it fits.");
            }
        }

        _privacy.SetFixed(areas);
        if (areas.Count > 0)
        {
            Log.Info($"Always redacted: {string.Join("; ", areas.Select(fixedOne => fixedOne.Look == default ? fixedOne.Area.ToString() : $"{fixedOne.Area} ({fixedOne.Look})"))}.");
        }
    }

    /// <summary>What is kept out of the capture now, as viewers are told.</summary>
    public PrivacyInfo Describe()
    {
        ScreenPrivacy screens = _privacy.Screens;
        return new PrivacyInfo(
            screens.Redactions,
            screens.PausedScreens,
            _privacy.Camera,
            _privacy.Microphone.Current,
            _privacy.Speakers.Current,
            Privacy.AudioOf(screens.Redactions));
    }

    /// <summary>What is kept out of the capture now, as events for a file that begins: each redaction, and what is paused on its own.</summary>
    public IEnumerable<RecordingEvent> InForce()
    {
        PrivacyInfo now = Describe();
        foreach (Redaction redaction in now.Redactions)
        {
            string by = redaction.Rule is { } rule ? $" (the privacy rule \"{rule}\")" : string.Empty;
            yield return new RecordingEvent(0, default, "redact", $"redaction {redaction.Id} over {redaction.Area}{by}: {redaction.Describe()}") { Redaction = redaction };
        }

        foreach (PausedScreen paused in now.Screens)
        {
            yield return new RecordingEvent(0, default, "pause-screen", $"screen {paused.Screen} paused for {paused.Reason.Label()}") { Reason = paused.Reason, Screen = paused.Screen };
        }

        if (now.Camera is { } camera)
        {
            yield return new RecordingEvent(0, default, "pause-camera", $"the cameras paused for {camera.Label()}") { Reason = camera };
        }

        foreach ((string devices, PauseReason? reason) in new[] { ("microphones", now.Microphone), ("speakers", now.Speakers) })
        {
            if (reason is { } why)
            {
                yield return new RecordingEvent(0, default, $"pause-{devices}", $"the {devices} paused for {why.Label()}") { Reason = why };
            }
        }

        if (now.Audio.Describe() is { } sound)
        {
            yield return new RecordingEvent(0, default, "sound", sound);
        }
    }

    /// <summary>Where a redaction goes on the desktop now (<see cref="RedactionPlace.TryResolve"/>); refused if it does not fit.</summary>
    private DesktopRect Place(RedactionPlace place) =>
        place.TryResolve(_displays(), out DesktopRect area, out string? problem) ? area : throw new RefusedException(problem);

    /// <summary>Says when the redactions start or stop muting or garbling the sound.</summary>
    private void NoteSoundChange(RedactionAudio before)
    {
        RedactionAudio audio = _privacy.Audio;
        if (audio == before)
        {
            return;
        }

        Log.Info(audio switch
        {
            RedactionAudio.Mute => "The sound is muted while card details or other sensitive data are redacted.",
            RedactionAudio.Garble => "The sound is garbled while card details or other sensitive data are redacted.",
            _ => "The sound is back: no redaction mutes or garbles it now.",
        });
        Note("sound", audio.Describe() ?? "the sound back");
    }

    private void Note(string type, string text, PauseReason? reason = null, int? screen = null, Redaction? redaction = null) =>
        _note(new RecordingEvent(0, default, type, text) { Reason = reason, Screen = screen, Redaction = redaction });

    private static RefusedException NoSuchRedaction(int id) => new($"There is no redaction {id} (any more).");

    private static string Count(int count, string what) => count == 1 ? $"1 {what}" : $"{count} {what}s";
}
