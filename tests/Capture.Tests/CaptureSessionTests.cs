using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Capture.Audio;
using Capture.Output;
using Capture.Phone;
using Capture.Video;
using static Capture.Tests.TestTimeouts;

namespace Capture.Tests;

/// <summary>
/// The capture session on a stand-in machine (<see cref="FakeSessionHost"/>): stand-in screens and
/// cameras, but the real encoder and recorder. What the session's requests (layout, frame rate,
/// bit rate and JPEG quality, the camera, redactions and pauses), refusals, a camera or screen that
/// fails, and shutdown do to the streams and the recording.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed class CaptureSessionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("capture-session-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [FactNeeding(Needs.MediaFoundation)]
    public void A_layout_change_rebuilds_the_streams_and_the_recording_carries_on_with_the_new_ones()
    {
        var machine = new FakeSessionHost(screens: 2);
        using (CaptureSession session = Session(machine))
        {
            session.Start();
            Assert.Equal(["screen1", "screen2"], SourceIds(session));
            WaitForFrames(machine.Screens);

            session.Configure(Configure("""{"layout":"desktop"}"""));

            Assert.Equal(["desktop"], SourceIds(session));
            Assert.Equal(ScreenLayout.Desktop, session.GetState().Layout);
            Assert.All(machine.Screens.Where(screen => screen.Id != "desktop"), screen => Assert.True(screen.IsDisposed));
            WaitForFrames(machine.Screens.Where(screen => screen.Id == "desktop"));
        }

        Assert.Equal(["take-desktop.mp4", "take-screen1.mp4", "take-screen2.mp4"], Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order());
        Assert.All(Directory.GetFiles(_directory, "*.mp4"), file => Assert.True(Mp4File.Read(file).VideoFrames > 0, file));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_layout_that_cannot_be_set_up_is_refused_and_nothing_changes()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        machine.ScreensMissing = "Screen 2 is not connected.";

        RefusedException refusal = Assert.Throws<RefusedException>(() => session.Configure(Configure("""{"layout":"desktop","frameRate":10}""")));

        Assert.StartsWith("layout: Screen 2 is not connected.", refusal.Message);
        Assert.Equal(["screen1", "screen2"], SourceIds(session));
        Assert.Equal(ScreenLayout.Separate, session.GetState().Layout);
        Assert.Equal(15, session.GetState().Video.FrameRate); // the frame rate in the same request was not applied either
        Assert.All(machine.Screens, screen => Assert.False(screen.IsDisposed));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_layout_change_while_Windows_lists_no_screens_is_refused_rather_than_failing()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        machine.NoScreensForAMoment = true; // as while the screens change, after the request was checked

        Assert.Throws<RefusedException>(() => session.SetLayout(ScreenLayout.Desktop));
        Assert.Equal(["screen1", "screen2"], SourceIds(session));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_that_fails_is_dropped_and_the_screens_carry_on()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using CaptureSession session = Session(machine, "--camera", "Test Camera");
        int faults = 0;
        session.Faulted += _ => Interlocked.Increment(ref faults);
        session.Start();
        Assert.Equal(["screen1", "camera"], SourceIds(session));
        FakeCamera camera = Assert.Single(machine.CamerasOpened);
        WaitForFrames([camera]);

        camera.FailWith = new InvalidOperationException("the camera was unplugged");

        Assert.True(SpinWait.SpinUntil(() => session.GetState().Camera.Selected is null, Brief), "the camera is still in the state");
        CameraState state = session.GetState().Camera;
        Assert.Contains("the camera was unplugged", state.Problem);
        Assert.Equal(["screen1"], SourceIds(session));
        Assert.True(camera.IsDisposed);
        Assert.Equal(RecordingState.Recording, session.RecordingState);

        int before = machine.Screens.Single().Captures;
        Assert.True(SpinWait.SpinUntil(() => machine.Screens.Single().Captures > before + 5, Brief), "the screen stopped being captured");
        Assert.Equal(0, faults);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Screens_that_fail_end_the_capture_and_say_so_once()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        var faults = new List<Exception>();
        session.Faulted += exception =>
        {
            lock (faults)
            {
                faults.Add(exception);
            }
        };
        session.Start();
        WaitForFrames(machine.Screens);

        foreach (FakeScreen screen in machine.Screens)
        {
            screen.FailWith = new InvalidOperationException($"{screen.Id} broke");
        }

        Assert.True(SpinWait.SpinUntil(() => session.Failure is not null, Brief));
        Thread.Sleep(500); // the other screen fails too, by now
        lock (faults)
        {
            Assert.Single(faults);
            Assert.Same(session.Failure, faults[0]);
        }
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Switching_the_camera_on_while_recording_adds_its_file_and_leaves_the_screens_alone()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using (CaptureSession session = Session(machine))
        {
            session.Start();
            WaitForFrames(machine.Screens);

            session.Configure(Configure("""{"camera":"camera-id-0"}"""));

            Assert.Equal(["screen1", "camera"], SourceIds(session));
            WaitForFrames(machine.CamerasOpened);
        }

        string[] files = [.. Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order()!];
        Assert.Equal(["take-camera.mp4", "take.mp4"], files);
        Assert.All(files, file => Assert.True(Mp4File.Read(Path.Combine(_directory, file)).VideoFrames > 0, file));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void For_the_phone_the_camera_last_used_is_switched_on_and_only_one_it_switched_on_is_switched_off()
    {
        var machine = new FakeSessionHost(1, "Test Camera", "Document camera");
        using CaptureSession session = Session(machine);
        session.Start();
        IPhoneCamera phone = session.PhoneCamera;
        string? Selected() => session.GetState().Camera.Selected;

        // None used yet and none named at the start: the first connected. On like any camera, so recorded.
        Assert.Null(phone.TurnOn());
        Assert.Equal("camera-id-0", Selected());
        Assert.Equal(["screen1", "camera"], SourceIds(session));
        Assert.True(phone.TurnedOn);
        phone.TurnOff();
        Assert.Null(Selected());
        Assert.False(phone.TurnedOn);

        // The one the person used last.
        session.Configure(Configure("""{"camera":"camera-id-1"}"""));
        session.Configure(Configure("""{"camera":false}"""));
        Assert.Null(phone.TurnOn());
        Assert.Equal("camera-id-1", Selected());

        // Changed by the person since: no longer the phone's to switch off.
        session.Configure(Configure("""{"camera":"camera-id-0"}"""));
        Assert.False(phone.TurnedOn);
        phone.TurnOff();
        Assert.Equal("camera-id-0", Selected());

        // One on already is left as it is.
        Assert.Null(phone.TurnOn());
        Assert.False(phone.TurnedOn);
        phone.TurnOff();
        Assert.Equal("camera-id-0", Selected());
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void For_the_phone_the_camera_named_at_the_start_comes_first_and_one_that_cannot_be_used_says_why()
    {
        var machine = new FakeSessionHost(1, "Test Camera", "Document camera");
        machine.Unusable["camera-id-1"] = "another program has it";
        using CaptureSession session = Session(machine, "--camera", "Document camera");
        session.Start();
        IPhoneCamera phone = session.PhoneCamera;
        Assert.Null(session.GetState().Camera.Selected);

        Assert.Equal("Document camera cannot be used: another program has it", phone.TurnOn());
        Assert.Null(session.GetState().Camera.Selected);
        Assert.False(phone.TurnedOn);

        machine.Unusable.Clear();
        Assert.Null(phone.TurnOn());
        Assert.Equal("camera-id-1", session.GetState().Camera.Selected);
        Assert.True(phone.TurnedOn);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void For_the_phone_the_camera_chosen_is_the_one_switched_on_and_one_on_is_changed()
    {
        var machine = new FakeSessionHost(1, "Test Camera", "Document camera");
        using CaptureSession session = Session(machine);
        session.Start();
        IPhoneCamera phone = session.PhoneCamera;
        string? Selected() => session.GetState().Camera.Selected;
        Assert.Equal([new PhoneDevice("camera-id-0", "Test Camera", true), new("camera-id-1", "Document camera", false)], phone.Cameras);

        // With none on, choosing switches none on: the next call does.
        Assert.Null(phone.Choose("camera-id-1"));
        Assert.Null(Selected());
        Assert.Equal("camera-id-1", phone.Cameras.Single(camera => camera.Chosen).Id);
        Assert.Null(phone.TurnOn());
        Assert.Equal("camera-id-1", Selected());

        // Changed for the call, it is still the phone's to switch off.
        Assert.Null(phone.Choose("camera-id-0"));
        Assert.Equal("camera-id-0", Selected());
        Assert.True(phone.TurnedOn);
        phone.TurnOff();
        Assert.Null(Selected());

        // One the person switched on is changed too, as from the viewer page, and is left on.
        session.Configure(Configure("""{"camera":"camera-id-1"}"""));
        Assert.Null(phone.Choose("camera-id-0"));
        Assert.Equal("camera-id-0", Selected());
        Assert.False(phone.TurnedOn);
        phone.TurnOff();
        Assert.Equal("camera-id-0", Selected());
        Assert.Equal("that camera is not connected (any more).", phone.Choose("camera-id-9"));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void For_the_phone_a_camera_that_cannot_be_changed_to_leaves_the_one_that_is_on_and_says_why()
    {
        var machine = new FakeSessionHost(1, "Test Camera", "Document camera");
        using CaptureSession session = Session(machine);
        session.Start();
        IPhoneCamera phone = session.PhoneCamera;
        Assert.Null(phone.TurnOn());
        machine.Unusable["camera-id-1"] = "another program has it";
        Assert.Equal("Document camera cannot be used: another program has it", phone.Choose("camera-id-1"));
        Assert.Equal("camera-id-0", session.GetState().Camera.Selected);
        Assert.True(phone.TurnedOn);
        Assert.Equal("camera-id-0", phone.Cameras.Single(camera => camera.Chosen).Id);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void For_the_phone_with_no_camera_connected_none_is_switched_on_and_it_says_so()
    {
        var machine = new FakeSessionHost(1);
        using CaptureSession session = Session(machine);
        session.Start();

        Assert.Equal("no camera is connected", session.PhoneCamera.TurnOn());
        Assert.False(session.PhoneCamera.TurnedOn);
        Assert.Equal(["screen1"], SourceIds(session));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Disposing_the_session_saves_playable_files_and_lets_go_of_every_source()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using (CaptureSession session = Session(machine, "--camera", "Test Camera"))
        {
            session.Start();
            WaitForFrames(machine.Opened);
        }

        Assert.All(machine.Opened, source => Assert.True(source.IsDisposed, source.Id));
        string[] files = [.. Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order()!];
        Assert.Equal(["take-camera.mp4", "take-screen1.mp4"], files);
        Assert.All(files, file => Assert.True(Mp4File.Read(Path.Combine(_directory, file)).VideoFrames > 0, file));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_still_opening_when_the_session_is_disposed_is_let_go_with_the_rest_when_it_opens_and_never_recorded()
    {
        var machine = new FakeSessionHost(1, "Test Camera", "Document camera");
        using var opening = new ManualResetEventSlim();
        using var opened = new ManualResetEventSlim();
        machine.OpeningCamera = device =>
        {
            if (device.Id == "camera-id-1")
            {
                opening.Set();
                opened.Wait(); // a camera that takes its time
            }
        };

        CaptureSession session = Session(machine, "--camera", "Test Camera");
        session.Start();
        WaitForFrames(machine.Opened);
        Task change = Task.Run(() => session.Configure(Configure("""{"cameras":[{"device":"camera-id-1"}]}""")));
        Assert.True(opening.Wait(Patience), "the camera was not opened");

        // Disposing waits 2 s for the change of streams, then finishes the recording without it.
        session.Dispose();
        string[] files = [.. Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order()!];
        Assert.Equal(["take-camera.mp4", "take-screen1.mp4"], files);

        // When the camera has opened, the change lets go of every stream, its own too, and records nothing more.
        opened.Set();
        Assert.True(change.Wait(Patience), "the change of cameras did not end");
        Assert.All(machine.Opened, source => Assert.True(source.IsDisposed, source.Id));
        Assert.Equal(3, machine.Opened.Count);
        Assert.Equal(files, Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order()!);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_bit_rate_and_JPEG_quality_set_from_a_viewer_apply_to_every_stream_and_to_new_ones()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        WaitForFrames(machine.Screens);
        Assert.Null(session.GetState().Video.BitrateKbps); // automatic unless set

        session.Configure(Configure("""{"bitrateKbps":800,"jpegQuality":35}"""));

        Assert.Equal((800, 35), (session.GetState().Video.BitrateKbps, session.GetState().Video.JpegQuality));
        Assert.True(SpinWait.SpinUntil(() => session.GetState().Sources.All(source => source.BitrateKbps == 800), Slow), "not every stream took the new bit rate");

        // A stream set up afterwards (a layout change) has them from the start.
        session.Configure(Configure("""{"layout":"desktop"}"""));
        Assert.True(SpinWait.SpinUntil(() => session.GetState().Sources.Single().BitrateKbps == 800, Slow), "the new stream did not get the bit rate");

        session.Configure(Configure("""{"bitrateKbps":0}"""));
        Assert.Null(session.GetState().Video.BitrateKbps);
        Assert.Equal(35, session.GetState().Video.JpegQuality); // left as it was
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_camera_has_its_own_size_limit_and_the_screens_limit_does_not_apply_to_it()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using CaptureSession session = Session(machine, "--camera", "Test Camera", "--max-height", "120", "--camera-max-height", "240");
        session.Start();

        SourceInfo screen = session.GetState().Sources.Single(source => source.Kind == SourceKind.Screen);
        SourceInfo camera = session.GetState().Sources.Single(source => source.Kind == SourceKind.Camera);
        Assert.Equal((212, 120), (screen.VideoWidth, screen.VideoHeight));
        Assert.Equal((426, 240), (camera.VideoWidth, camera.VideoHeight));
        Assert.Equal(240, Assert.Single(machine.CamerasOpened).MaxVideoSize.Height); // and its mode is chosen for that size
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_screen_that_stands_still_is_recorded_at_the_full_frame_rate_all_the_same()
    {
        var machine = new FakeSessionHost(screens: 1);
        long stillFrames;
        bool keptUp;
        using (CaptureSession session = Session(machine))
        {
            session.Start();
            FakeScreen screen = machine.Screens.Single();
            WaitForFrames([screen]);

            // Most of the recording is the same picture over and over, which is not converted again.
            VideoStats before = session.GetVideoStats().Single().Stats;
            screen.Still = true;
            Thread.Sleep(2000);
            VideoStats after = session.GetVideoStats().Single().Stats;
            long captured = after.FramesCaptured - before.FramesCaptured;
            Assert.True(captured >= 10, $"only {captured} pictures taken in 2 s");
            Assert.True(after.FramesUnchanged - before.FramesUnchanged >= captured - 2, $"{after.FramesUnchanged - before.FramesUnchanged} of {captured} pictures the same: the screen did not stand still");

            // Every one goes to the encoder all the same: each is encoded, or dropped only because
            // the encoder had no room (on a busy PC), never left out for being the same.
            long Handled(VideoStats stats) => stats.FramesEncoded + stats.FramesDropped;
            Assert.True(SpinWait.SpinUntil(() => Handled(session.GetVideoStats().Single().Stats) - Handled(before) >= captured, Slow), $"of {captured} pictures, {Handled(session.GetVideoStats().Single().Stats) - Handled(before)} encoded or dropped");
            stillFrames = session.GetVideoStats().Single().Stats.FramesEncoded - before.FramesEncoded;
            keptUp = captured >= 28 && session.GetVideoStats().Single().Stats.FramesDropped == before.FramesDropped;
        }

        // The recording has every frame encoded meanwhile, and on a PC that kept up, 15 fps throughout.
        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        if (keptUp)
        {
            Assert.InRange(file.VideoFrames / file.VideoSeconds, 13, 17);
        }

        Assert.True(file.VideoFrames >= stillFrames, $"{file.VideoFrames} frames in the recording, {stillFrames} encoded while the screen stood still");
        Assert.True(file.VideoSeconds >= 2, $"only {file.VideoSeconds:0.0} s of video");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_pause_for_PCI_keeps_every_screen_out_of_the_recording_until_it_is_resumed()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        WaitForFrames(machine.Screens);

        session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Pci));

        RecordingInfo recording = session.GetState().Recording;
        Assert.Equal((RecordingState.Paused, PauseReason.Pci), (recording.State, recording.PauseReason));

        // The streams show the PAUSED card: the screens are not read at all (one capture may have been under way).
        Thread.Sleep(200);
        int[] reads = [.. machine.Screens.Select(screen => screen.Captures)];
        Thread.Sleep(500);
        Assert.Equal(reads, machine.Screens.Select(screen => screen.Captures));

        session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Resume));
        Assert.Null(session.GetState().Recording.PauseReason);
        WaitForFrames(machine.Screens);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_redaction_is_a_black_box_in_the_recording_and_the_rest_of_the_screen_is_as_it_was()
    {
        var machine = new FakeSessionHost(screens: 1);
        using (CaptureSession session = Session(machine))
        {
            session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(320, 0, 320, 180), Kind: RedactionKind.Display));
            session.Start();
            WaitForFrames(machine.Screens);
        }

        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        Assert.True(file.FirstFramePixel(480, 20).Blue < 30, $"the redaction is {file.FirstFramePixel(480, 20)}");
        Assert.InRange(file.FirstFramePixel(160, 270).Blue, 100, 160); // the grey picture
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_event_log_has_the_redactions_in_force_and_those_made_while_recording_with_who_asked_and_their_name()
    {
        var machine = new FakeSessionHost(screens: 1);
        using (CaptureSession session = Session(machine))
        {
            session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(320, 0, 320, 180), Kind: RedactionKind.Display));
            session.Start();
            WaitForFrames(machine.Screens);
            using (RequestContext.Asking("Alice Smith (a viewer at 10.0.0.5:50123)", "Alice Smith"))
            {
                session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(0, 0, 100, 100), Kind: RedactionKind.Pci));
            }

            session.Execute(new CommandRequest(CommandTarget.Screen, CommandAction.Pause, PauseReason.Break, Screen: 1));
        }

        using JsonDocument log = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "take.events.json")));
        JsonElement[] events = [.. log.RootElement.GetProperty("events").EnumerateArray()];
        Assert.Equal(["begin", "redact", "redact", "sound", "pause-screen"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(0, events[1].GetProperty("time").GetDouble()); // in force when the file began
        Assert.False(events[1].TryGetProperty("from", out _));
        Assert.Equal("Alice Smith (a viewer at 10.0.0.5:50123)", events[2].GetProperty("from").GetString());
        Assert.Equal("Alice Smith", events[2].GetProperty("person").GetString()); // the name alone, for programs that read the log
        Assert.False(events[4].TryGetProperty("person", out _));
        Assert.Equal("pci", events[2].GetProperty("redaction").GetProperty("kind").GetString());
        Assert.Equal("the sound muted", events[3].GetProperty("text").GetString());
        Assert.Equal(1, events[4].GetProperty("screen").GetInt32());
        Assert.True(log.RootElement.TryGetProperty("sha256", out _));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Encrypted_to_a_certificate_the_file_and_its_log_are_there_only_encrypted_and_decrypt_to_a_playable_file()
    {
        using X509Certificate2 certificate = TestCertificates.Rsa();
        string cer = TestCertificates.ExportCer(certificate, Path.Combine(_directory, "recordings.cer"));
        using EncryptionRecipient recipient = EncryptionRecipient.FromFile(cer);
        var machine = new FakeSessionHost(screens: 1);
        machine.AudioDevices.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 4000;
        using (CaptureSession session = Session(machine, audio: [AudioSelection.DefaultInput], recipient, "--encrypt-to", cer))
        {
            session.Start();
            WaitForFrames(machine.Screens);
            session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Mark, Label: "encrypted"));
        }

        string file = Path.Combine(_directory, "take.mp4.enc");
        string log = Path.Combine(_directory, "take.events.json.enc");
        Assert.Equal(["take.events.json.enc", "take.mp4.enc"], Directory.GetFiles(_directory, "take*").Select(Path.GetFileName).Order());
        Assert.True(EncryptedFile.IsComplete(file));

        string pfx = TestCertificates.ExportPfx(certificate, Path.Combine(_directory, "recordings.pfx"), "test-password");
        string decrypted = Directory.CreateDirectory(Path.Combine(_directory, "decrypted")).FullName;
        Options decrypt = Options.Load(["--decrypt", file, log, "--cert", pfx, "--cert-password", "test-password", "--output-dir", decrypted]);
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, DecryptCommand.Run(decrypt, output, error));
        Assert.Equal(string.Empty, error.ToString());

        Mp4File mp4 = Mp4File.Read(Path.Combine(decrypted, "take.mp4"));
        Assert.Equal((TestFrames.Width, TestFrames.Height), (mp4.Width, mp4.Height));
        Assert.True(mp4.VideoFrames > 0 && mp4.HasAudio);
        using JsonDocument events = JsonDocument.Parse(File.ReadAllText(Path.Combine(decrypted, "take.events.json")));
        Assert.Equal("take.mp4.enc", events.RootElement.GetProperty("file").GetString());
        Assert.Contains(events.RootElement.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "marker");
        Assert.Equal(new FileInfo(file).Length, events.RootElement.GetProperty("bytes").GetInt64()); // of the encrypted file, as it is on the disk
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))), events.RootElement.GetProperty("sha256").GetString());
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Redactions_are_placed_on_the_screens_and_those_in_the_options_stay()
    {
        var machine = new FakeSessionHost(screens: 2); // screen 1 at 0,0 and screen 2 at 640,0, each 640x360
        using CaptureSession session = Session(machine, "--redact", "2:0,320,640,40");

        Redaction always = Assert.Single(session.GetState().Privacy.Redactions);
        Assert.Equal((640, 320, 640, 40, true), (always.Left, always.Top, always.Width, always.Height, always.Fixed));

        // On a screen, relative to it; a whole screen; and an area cut to the screens.
        session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(10, 10, 50, 50), Screen: 2, Kind: RedactionKind.Pci));
        session.Redact(new RedactRequest(RedactAction.Add, Screen: 1, Kind: RedactionKind.Display));
        session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(1200, -100, 500, 200), Kind: RedactionKind.Display));
        PrivacyInfo privacy = session.GetState().Privacy;
        Assert.Equal(
            [new DesktopRect(640, 320, 640, 40), new DesktopRect(650, 10, 50, 50), new DesktopRect(0, 0, 640, 360), new DesktopRect(1200, 0, 80, 100)],
            privacy.Redactions.Select(redaction => redaction.Area));
        Assert.Equal(RedactionAudio.Mute, privacy.Audio);

        Assert.Throws<RefusedException>(() => session.Redact(new RedactRequest(RedactAction.Add, Screen: 3, Kind: RedactionKind.Pci)));
        Assert.Throws<RefusedException>(() => session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(5000, 0, 100, 100), Kind: RedactionKind.Pci)));
        Assert.Throws<RefusedException>(() => session.Redact(new RedactRequest(RedactAction.Remove, always.Id)));
        Assert.Throws<RefusedException>(() => session.Redact(new RedactRequest(RedactAction.Remove, 99)));

        session.Redact(new RedactRequest(RedactAction.Clear));
        Assert.Equal([always], session.GetState().Privacy.Redactions);
        Assert.Equal(RedactionAudio.None, session.GetState().Privacy.Audio);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_redaction_can_cover_every_screen_blurred_and_one_in_the_options_has_its_look()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine, "--redact", "1:0,0,100,20/white");
        Assert.Equal((RedactionVideo.Blank, RedactionColor.White), (session.GetState().Privacy.Redactions[0].Video, session.GetState().Privacy.Redactions[0].Color));

        session.Redact(new RedactRequest(RedactAction.Add, Screen: RedactionPlace.AllScreens, Kind: RedactionKind.Pci, Video: RedactionVideo.Blur, Audio: RedactionAudio.Garble));
        Redaction all = session.GetState().Privacy.Redactions[1];
        Assert.Equal((new DesktopRect(0, 0, 1280, 360), RedactionVideo.Blur, RedactionAudio.Garble), (all.Area, all.Video, all.Audio));
        Assert.Equal(RedactionAudio.Garble, session.GetState().Privacy.Audio);

        // A display redaction leaves the sound alone: asking it to garble is refused.
        Assert.Throws<RefusedException>(() => session.Redact(new RedactRequest(RedactAction.Add, Screen: 1, Kind: RedactionKind.Display, Audio: RedactionAudio.Garble)));

        // The streams go on, blurred.
        session.Start();
        WaitForFrames(machine.Screens);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void One_screen_can_be_paused_while_the_other_is_captured()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        WaitForFrames(machine.Screens);
        FakeScreen first = machine.Screens.Single(screen => screen.Id == "screen1");
        FakeScreen second = machine.Screens.Single(screen => screen.Id == "screen2");

        session.Execute(new CommandRequest(CommandTarget.Screen, CommandAction.Pause, PauseReason.Pci, Screen: 2));
        Assert.Equal([new PausedScreen(2, PauseReason.Pci)], session.GetState().Privacy.Screens);

        // Screen 2 shows the PAUSED card and is not read at all; screen 1 goes on.
        Thread.Sleep(200);
        int reads = second.Captures;
        WaitForFrames([first]);
        Assert.Equal(reads, second.Captures);

        Assert.Throws<RefusedException>(() => session.Execute(new CommandRequest(CommandTarget.Screen, CommandAction.Pause, Screen: 3)));
        Assert.Throws<RefusedException>(() => session.Execute(new CommandRequest(CommandTarget.Microphone, CommandAction.Pause))); // --no-audio

        session.Execute(new CommandRequest(CommandTarget.Screen, CommandAction.Resume, Screen: 2));
        Assert.Empty(session.GetState().Privacy.Screens);
        WaitForFrames([second]);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void With_audio_on_the_devices_are_listed_and_recorded_and_the_microphones_can_be_paused_on_their_own()
    {
        var machine = new FakeSessionHost(screens: 1);
        machine.AudioDevices.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 4000;
        machine.AudioDevices.Add("speakers", AudioDeviceKind.Output, isDefault: true);
        using (CaptureSession session = Session(machine, audio: [AudioSelection.DefaultInput]))
        {
            session.Start();
            Assert.True(SpinWait.SpinUntil(() => machine.AudioDevices.OpenIds.SequenceEqual(["mic"]), Patience), "the microphone was not opened");
            AudioInfo audio = session.GetState().Audio;
            Assert.True(audio.Enabled);
            Assert.Equal(["mic", "speakers"], audio.Devices.Where(device => device.Present && device.Device is null).Select(device => device.Id).Order());
            WaitForFrames(machine.Screens);

            session.Execute(new CommandRequest(CommandTarget.Microphone, CommandAction.Pause, PauseReason.Pci));
            Assert.Equal(PauseReason.Pci, session.GetState().Privacy.Microphone);
            Assert.True(
                SpinWait.SpinUntil(() => machine.Titles.LastOrDefault() == "capture: recording · microphones paused", Patience),
                $"the title says {machine.Titles.LastOrDefault()}");
        }

        // Kept awake while recording, and let sleep again at the end.
        Assert.Equal([true, false], machine.AwakeRequests);

        string file = Assert.Single(Directory.GetFiles(_directory, "*.mp4"));
        Assert.True(Mp4File.Read(file).HasAudio, "the recording has no sound");
        Assert.Contains("\"pause-microphones\"", File.ReadAllText(RecordingJournal.PathFor(file)));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_stream_slow_to_stop_lets_neither_the_sound_nor_the_other_stream_run_on_past_the_stop()
    {
        var machine = new FakeSessionHost(screens: 2);
        machine.AudioDevices.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 4000;
        using (CaptureSession session = Session(machine, audio: [AudioSelection.DefaultInput]))
        {
            session.Start();
            WaitForFrames(machine.Screens);
            Thread.Sleep(1000);

            // The first screen's stream takes 3 s to stop (its encoder finishing on a busy PC), while
            // the second screen and the sound go on until their turn comes.
            machine.Screens.Single(screen => screen.Id == "screen1").DisposeDelay = TimeSpan.FromSeconds(3);
        }

        Mp4File first = Mp4File.Read(Path.Combine(_directory, "take-screen1.mp4"));
        Mp4File second = Mp4File.Read(Path.Combine(_directory, "take-screen2.mp4"));
        foreach (Mp4File file in (Mp4File[])[first, second])
        {
            Assert.True(file.HasAudio, "the recording has no sound");
            Assert.True(file.AudioSeconds <= file.VideoSeconds + 0.5, $"{file.AudioSeconds:0.00} s of sound for {file.VideoSeconds:0.00} s of video");
        }

        Assert.True(second.VideoSeconds <= first.VideoSeconds + 0.5, $"the second screen has {second.VideoSeconds:0.00} s of video, the first {first.VideoSeconds:0.00} s");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void What_the_person_at_the_PC_is_shown_follows_the_recording()
    {
        var machine = new FakeSessionHost(screens: 1);
        using CaptureSession session = Session(machine);
        var shown = new System.Collections.Concurrent.ConcurrentQueue<PresenceState>();
        session.PresenceUpdated += shown.Enqueue;
        Assert.Null(session.ViewerAddress); // --no-server: no viewer page to open

        session.Start();
        var recording = new PresenceState(RecordingState.Recording, null, null, 0);
        Assert.True(SpinWait.SpinUntil(() => shown.LastOrDefault() == recording, Patience), $"shown: {shown.LastOrDefault()}");

        session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Break));
        var paused = new PresenceState(RecordingState.Paused, PauseReason.Break, null, 0);
        Assert.True(SpinWait.SpinUntil(() => shown.LastOrDefault() == paused, Patience), $"shown: {shown.LastOrDefault()}");
        Assert.Equal(paused, session.GetPresence());

        session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Stop));
        Assert.True(SpinWait.SpinUntil(() => shown.LastOrDefault().Recording == RecordingState.Stopped, Patience), $"shown: {shown.LastOrDefault()}");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Privacy_rules_cover_the_windows_they_match_and_pause_the_recording_while_one_is_in_the_foreground()
    {
        var machine = new FakeSessionHost(screens: 2);
        WindowInfo payment = FakeWindows.Window(1, "Payment - Chrome", "chrome.exe", new DesktopRect(10, 10, 200, 100));
        WindowInfo vault = FakeWindows.Window(2, "Passwords - KeePass", "KeePass.exe", new DesktopRect(300, 50, 200, 100), foreground: true);
        using (CaptureSession session = Session(machine, "--privacy-rule", "redact:pci; window=*Payment*", "--privacy-rule", "pause:pci; process=keepass"))
        {
            session.Start();
            WaitForFrames(machine.Screens);

            machine.Windows.Show(payment);
            Redaction covering = WaitFor(() => session.GetState().Privacy.Redactions.SingleOrDefault(), "the payment window was not covered");
            Assert.Equal(("redact:pci; window=*Payment*", new DesktopRect(10, 10, 200, 100), RedactionAudio.Mute), (covering.Rule, covering.Area, covering.Audio));
            Assert.Throws<RefusedException>(() => session.Redact(new RedactRequest(RedactAction.Remove, Redaction: covering.Id)));

            // It follows the window, as the same redaction.
            machine.Windows.Show(payment with { Rect = new DesktopRect(60, 20, 200, 100) });
            Redaction moved = WaitFor(() => session.GetState().Privacy.Redactions.SingleOrDefault(redaction => redaction.Left == 60), "the redaction did not follow the window");
            Assert.Equal(covering.Id, moved.Id);

            // A window a pause rule names comes to the foreground, and goes.
            machine.Windows.Show(payment, vault);
            WaitFor(() => session.RecordingState == RecordingState.Paused ? "paused" : null, "the recording was not paused");
            Assert.Equal(PauseReason.Pci, session.GetState().Recording.PauseReason);
            machine.Windows.Show(payment);
            WaitFor(() => session.RecordingState == RecordingState.Recording ? "recording" : null, "the recording was not resumed");

            // Someone resumes a rule's pause by hand: the rule leaves it until the foreground changes again.
            machine.Windows.Show(payment, vault);
            WaitFor(() => session.RecordingState == RecordingState.Paused ? "paused" : null, "the recording was not paused again");
            session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Resume));
            machine.Windows.Show(payment, vault with { Title = "Other passwords - KeePass" });
            Thread.Sleep(500);
            Assert.Equal(RecordingState.Recording, session.RecordingState);

            machine.Windows.Show();
            WaitFor(() => session.GetState().Privacy.Redactions.Count == 0 ? "gone" : null, "the redaction outlived its window");
        }

        string journal = File.ReadAllText(RecordingJournal.PathFor(Path.Combine(_directory, "take-screen1.mp4")));
        Assert.Contains("by the privacy rule", journal);
        Assert.Contains("the privacy rule \\\"pause:pci; process=keepass\\\"", journal); // who asked for the pause
    }


    [FactNeeding(Needs.MediaFoundation)]
    public void A_region_is_the_one_stream_and_a_redaction_on_it_lands_on_the_right_pixels()
    {
        var machine = new FakeSessionHost(screens: 2);
        using (CaptureSession session = Session(machine, "--region", "320,0,640,360"))
        {
            SourceInfo region = Assert.Single(session.GetState().Sources);
            Assert.Equal(("region", SourceKind.Region, 320, 0, 640, 360), (region.Id, region.Kind, region.Left, region.Top, region.Width, region.Height));
            Assert.Equal([1, 2], region.Screens);

            // A redaction in desktop pixels, on the second screen: 400 pixels into the region.
            session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(720, 100, 160, 100), Kind: RedactionKind.Display));
            session.Start();
            WaitForFrames(machine.Screens);

            RefusedException refusal = Assert.Throws<RefusedException>(() => session.Configure(Configure("""{"layout":"desktop"}""")));
            Assert.Contains("--region", refusal.Message);
        }

        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        Assert.Equal((640, 360), (file.Width, file.Height));
        Assert.True(file.FirstFramePixel(410, 110).Blue < 30, $"the redaction is {file.FirstFramePixel(410, 110)}");
        Assert.InRange(file.FirstFramePixel(300, 110).Blue, 100, 160); // beside it, the grey picture
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_region_whose_width_is_not_a_multiple_of_16_is_recorded_upright()
    {
        // Regions and windows have any width: a vertical line has to stay one.
        var machine = new FakeSessionHost(screens: 2);
        const int width = 626;
        using (CaptureSession session = Session(machine, "--region", $"0,0,{width},360"))
        {
            FakeScreen screen = Assert.Single(machine.Screens);
            byte[] picture = new byte[screen.SizeInBytes];
            for (int y = 0; y < 360; y++)
            {
                picture.AsSpan(((y * width) + 300) * 4, 16).Fill(0xFF);
            }

            screen.Still = true;
            System.Runtime.InteropServices.Marshal.Copy(picture, 0, screen.Pixels, picture.Length);
            session.Start();
            WaitForFrames([screen]);
        }

        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        Assert.Equal((width, 360), (file.Width, file.Height));
        Assert.All([10, 180, 350], y => Assert.True(file.LastFramePixel(301, y).Blue > 200, $"row {y}: the line is not at its place"));
        Assert.True(file.LastFramePixel(100, 350).Blue < 40);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_window_is_followed_and_while_none_can_be_seen_its_stream_says_so()
    {
        var machine = new FakeSessionHost(screens: 2);
        WindowInfo notepad = FakeWindows.Window(7, "notes.txt - Notepad", "notepad.exe", new DesktopRect(100, 50, 320, 180));
        machine.Windows.Show(notepad);
        using (CaptureSession session = Session(machine, "--window", "*Notepad*"))
        {
            SourceInfo window = Assert.Single(session.GetState().Sources);
            Assert.Equal(("window", SourceKind.Window, 320, 180), (window.Id, window.Kind, window.Width, window.Height));
            Assert.Equal([1, 2], window.Screens);

            // A redaction in desktop pixels: 50 pixels into the window.
            session.Redact(new RedactRequest(RedactAction.Add, Area: new DesktopRect(150, 100, 100, 60), Kind: RedactionKind.Display));
            session.Start();
            FakeScreen desktop = Assert.Single(machine.Screens);
            Assert.Equal("desktop", desktop.Id); // the screens it is cut from
            WaitForFrames([desktop]);

            machine.Windows.Show(notepad with { Rect = new DesktopRect(700, 100, 320, 180) });
            WaitForFrames([desktop]);
            Assert.Null(session.GetState().Sources.Single().Problem);

            machine.Windows.Show();
            WaitFor(() => session.GetState().Sources.Single().Problem, "the stream does not say that the window cannot be seen");
            Assert.Contains("*Notepad*", session.GetState().Sources.Single().Problem);

            // The problem shows as soon as the picture that says so is made, a moment before it is
            // encoded; every picture encoded from now on is that one.
            long encoded = session.GetVideoStats().Single().Stats.FramesEncoded;
            Assert.True(
                SpinWait.SpinUntil(() => session.GetVideoStats().Single().Stats.FramesEncoded >= encoded + 10, Slow),
                "the picture saying the window cannot be seen is not being encoded");
        }

        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        Assert.Equal((320, 180), (file.Width, file.Height));
        Assert.True(file.FirstFramePixel(60, 60).Blue < 30, $"the redaction is {file.FirstFramePixel(60, 60)}");
        Assert.InRange(file.FirstFramePixel(20, 20).Blue, 100, 160);
        Assert.True(file.LastFramePixel(5, 5).Blue < 30, "the last picture is not WINDOW NOT FOUND"); // black, never the desktop's grey
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_windows_own_picture_is_recorded_and_one_that_cannot_be_captured_says_why_and_never_shows_the_screen()
    {
        var machine = new FakeSessionHost(screens: 2);
        WindowInfo notepad = FakeWindows.Window(7, "notes.txt - Notepad", "notepad.exe", new DesktopRect(100, 50, 320, 180));
        machine.Windows.Show(notepad);
        machine.WindowContent.Send(7, new TestPicture(320, 180, fill: 0xC0));
        using (CaptureSession session = Session(machine, "--window", "*Notepad*", "--window-source", "window"))
        {
            SourceInfo window = Assert.Single(session.GetState().Sources);
            Assert.Equal(("window", 320, 180, machine.WindowContent.Method), (window.Id, window.Width, window.Height, window.Capture));
            session.Start();
            WaitFor(() => machine.WindowContent.Draws > 0 ? "drawn" : null, "the window's own picture was not taken");
            Assert.Empty(machine.Screens); // no screen is captured at all
            Assert.Null(session.GetState().Sources.Single().Problem);
            WaitForEncoded(session, 10);

            // Windows will not capture it now: the stream says why, and so does /health.
            machine.WindowContent.Refusals[7] = "a program with higher rights owns it (Access is denied (0x80070005))";
            string problem = WaitFor(() => session.GetState().Sources.Single().Problem, "the stream does not say that the window cannot be captured");
            Assert.Contains("cannot be captured", problem);
            Assert.Contains("higher rights", problem);
            Assert.Equal([$"window: {problem}"], HealthEndpoint.Health(session, _ => null).Problems);
            WaitForEncoded(session, 10);
        }

        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        Assert.Equal((320, 180), (file.Width, file.Height));
        Assert.InRange(file.FirstFramePixel(20, 20).Blue, 0xB0, 0xD0);
        Assert.True(file.LastFramePixel(5, 5).Blue < 30, "the last picture is not WINDOW CANNOT BE CAPTURED"); // black, never the screen
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void With_the_camera_inset_one_file_has_the_screen_and_the_camera_in_its_corner()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using (CaptureSession session = Session(machine, "--camera", "Test Camera", "--camera-inset", "top-left/50"))
        {
            FakeCamera camera = Assert.Single(machine.CamerasOpened);
            byte[] white = new byte[camera.SizeInBytes];
            Array.Fill(white, (byte)0xFF);
            System.Runtime.InteropServices.Marshal.Copy(white, 0, camera.Pixels, white.Length);

            session.Start();
            Assert.Equal(["screen1", "camera"], SourceIds(session)); // viewers can still watch the camera on its own
            WaitForFrames([.. machine.Screens, camera]);
            Assert.Equal(1, session.GetPresence().CamerasOn);
            Assert.True(session.GetState().Sources.Single(source => source.Id == "camera").Capturing);
        }

        Assert.Equal(["take.mp4"], Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName)); // no file of the camera's own
        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        Assert.InRange(file.LastFramePixel(500, 300).Blue, 100, 160);                                      // the screen
        Assert.True(file.LastFramePixel(166, 96).Blue > 200, $"the camera is not in the corner: {file.LastFramePixel(166, 96)}"); // the camera, white
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Several_cameras_are_each_a_stream_with_files_of_their_own_and_the_first_is_still_the_camera()
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera");
        using (CaptureSession session = Session(machine, "--camera", "Webcam", "--camera", "Document camera"))
        {
            session.Start();
            Assert.Equal(["screen1", "camera", "camera2"], SourceIds(session));
            Assert.Equal([100, 103], session.GetState().Sources.Where(source => source.Kind == SourceKind.Camera).Select(source => source.Number));

            CamerasState cameras = session.GetState().Cameras;
            Assert.Equal(CameraSlot.MaxCameras, cameras.Max);
            Assert.Equal([("camera", "camera-id-0"), ("camera2", "camera-id-1")], cameras.Streams.Select(stream => (stream.Id, stream.Selected)));
            Assert.Equal([("camera-id-0", "camera"), ("camera-id-1", "camera2")], cameras.Devices.Select(device => (device.Id, device.Stream)));

            // What a page or script made for one camera reads: the first.
            CameraState first = session.GetState().Camera;
            Assert.Equal("camera-id-0", first.Selected);
            Assert.Equal([("camera-id-0", true), ("camera-id-1", false)], first.Devices.Select(device => (device.Id, device.Selected)));

            WaitForFrames(machine.CamerasOpened);
            Assert.True(SpinWait.SpinUntil(() => session.GetPresence().CamerasOn == 2, Patience), $"cameras on: {session.GetPresence().CamerasOn}");
            Assert.True(SpinWait.SpinUntil(() => machine.Titles.LastOrDefault() == "capture: recording · 2 cameras on", Patience), $"the title says {machine.Titles.LastOrDefault()}");
        }

        string[] files = [.. Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order()!];
        Assert.Equal(["take-camera.mp4", "take-camera2.mp4", "take-screen1.mp4"], files);
        Assert.All(files, file => Assert.True(Mp4File.Read(Path.Combine(_directory, file)).VideoFrames > 0, file));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_that_cannot_be_used_at_the_start_keeps_its_place_and_says_why_and_the_others_carry_on()
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera");
        machine.Unusable["camera-id-0"] = "it is in use by another program";
        using CaptureSession session = Session(machine, "--camera", "Webcam", "--camera", "Document camera");
        session.Start();

        Assert.Equal(["screen1", "camera2"], SourceIds(session));
        CamerasState cameras = session.GetState().Cameras;
        Assert.Equal([("camera", null), ("camera2", "camera-id-1")], cameras.Streams.Select(stream => (stream.Id, stream.Selected)));
        Assert.Equal("Webcam cannot be used: it is in use by another program", cameras.Streams[0].Problem);
        Assert.Equal(cameras.Streams[0].Problem, session.GetState().Camera.Problem);
        Assert.Null(cameras.Streams[1].Problem);
        WaitForFrames(machine.CamerasOpened);

        HealthReport health = HealthEndpoint.Health(session, _ => null);
        Assert.Equal(["camera: Webcam cannot be used: it is in use by another program"], health.Problems);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void One_camera_that_fails_is_dropped_and_the_other_camera_and_the_screens_carry_on()
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera");
        using CaptureSession session = Session(machine, "--camera", "Webcam", "--camera", "Document camera");
        session.Start();
        FakeCamera webcam = machine.CamerasOpened.Single(camera => camera.Id == "camera");
        FakeCamera document = machine.CamerasOpened.Single(camera => camera.Id == "camera2");
        WaitForFrames([webcam, document]);

        document.FailWith = new InvalidOperationException("it was unplugged");

        Assert.True(SpinWait.SpinUntil(() => session.GetState().Cameras.Streams[1].Selected is null, Brief), "camera2 is still in the state");
        CamerasState cameras = session.GetState().Cameras;
        Assert.Equal(["camera", "camera2"], cameras.Streams.Select(stream => stream.Id)); // it keeps its place, to be switched on again
        Assert.Contains("it was unplugged", cameras.Streams[1].Problem);
        Assert.Null(cameras.Streams[0].Problem);
        Assert.Equal(["screen1", "camera"], SourceIds(session));
        Assert.True(document.IsDisposed);
        Assert.False(webcam.IsDisposed);
        WaitForFrames([webcam, .. machine.Screens]);
        Assert.Null(session.Failure);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Viewers_add_switch_off_switch_on_and_remove_cameras_each_on_its_own()
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera", "Ceiling camera");
        using CaptureSession session = Session(machine, "--camera", "Webcam");
        session.Start();

        // Added without an id: the first place free, at a frame rate of its own.
        session.Configure(Configure("""{"cameras":[{"device":"camera-id-1","frameRate":10}]}"""));
        Assert.Equal(["screen1", "camera", "camera2"], SourceIds(session));
        Assert.Equal([("camera", 15), ("camera2", 10)], session.GetState().Cameras.Streams.Select(stream => (stream.Id, stream.FrameRate)));
        Assert.Equal(10, session.GetState().Sources.Single(source => source.Id == "camera2").FrameRate);
        FakeCamera document = machine.CamerasOpened.Single(camera => camera.Device.Id == "camera-id-1");
        Assert.Equal("camera2", document.Id);
        WaitForFrames([document]);

        // Switched off, it stays to be switched on again; the first camera is not touched.
        session.Configure(Configure("""{"cameras":[{"id":"camera2","device":"none"}]}"""));
        Assert.Equal(["screen1", "camera"], SourceIds(session));
        Assert.Equal([("camera", "camera-id-0"), ("camera2", null)], session.GetState().Cameras.Streams.Select(stream => (stream.Id, stream.Selected)));
        Assert.True(document.IsDisposed);
        Assert.False(machine.CamerasOpened.Single(camera => camera.Device.Id == "camera-id-0").IsDisposed);

        session.Configure(Configure("""{"cameras":[{"id":"camera2","device":"camera-id-2"}]}"""));
        Assert.Equal(["screen1", "camera", "camera2"], SourceIds(session));
        Assert.Equal("camera-id-2", session.GetState().Cameras.Streams[1].Selected);

        // Removed, it is gone; the next one added takes its place.
        session.Configure(Configure("""{"cameras":[{"id":"camera2","remove":true}]}"""));
        Assert.Equal(["camera"], session.GetState().Cameras.Streams.Select(stream => stream.Id));
        Assert.Equal(["screen1", "camera"], SourceIds(session));

        // camera and cameraFrameRate are the first camera's, as they were with one camera; removing it switches it off.
        session.Configure(Configure("""{"cameraFrameRate":20}"""));
        Assert.Equal(20, session.GetState().Camera.FrameRate);
        session.Configure(Configure("""{"cameras":[{"id":"camera","remove":true}]}"""));
        Assert.Equal([("camera", null)], session.GetState().Cameras.Streams.Select(stream => (stream.Id, stream.Selected)));
        Assert.Null(session.GetState().Camera.Selected);
        Assert.Equal(["screen1"], SourceIds(session));
    }

    [TheoryNeeding(Needs.MediaFoundation)]
    [InlineData("""{"cameras":[{"device":"camera-id-1"},{"id":"camera2","device":"camera-id-2"}]}""")]
    [InlineData("""{"cameras":[{"id":"camera2","device":"camera-id-2"},{"device":"camera-id-1"}]}""")]
    public void A_camera_added_with_another_named_in_the_same_request_goes_where_none_is_named(string request)
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera", "Ceiling camera");
        using CaptureSession session = Session(machine, "--camera", "Webcam");
        session.Start();

        session.Configure(Configure(request));

        // In either order the same: and no camera opened only to be replaced.
        Assert.Equal([("camera", "camera-id-0"), ("camera2", "camera-id-2"), ("camera3", "camera-id-1")], session.GetState().Cameras.Streams.Select(stream => (stream.Id, stream.Selected)));
        Assert.Equal(3, machine.CamerasOpened.Count());
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_change_that_cannot_be_carried_out_is_refused_and_nothing_changes()
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera", "Ceiling camera", "Spare camera", "Fifth camera");
        machine.Unusable["camera-id-3"] = "it is in use by another program";
        using CaptureSession session = Session(machine, "--camera", "Webcam", "--camera", "Document camera");
        session.Start();

        string Refusal(string json) => Assert.Throws<RefusedException>(() => session.Configure(Configure(json))).Message;
        Assert.Equal("camera3: Webcam is captured as camera already; switch it off there first.", Refusal("""{"cameras":[{"device":"camera-id-0"}]}"""));
        Assert.Equal("camera: Document camera is captured as camera2 already; switch it off there first.", Refusal("""{"camera":"camera-id-1"}"""));
        Assert.StartsWith("camera4: Ceiling camera is chosen for camera3 too", Refusal("""{"cameras":[{"device":"camera-id-2"},{"device":"camera-id-2"}]}"""));
        Assert.Equal("camera3: there is no such camera; give it a device to add it.", Refusal("""{"cameras":[{"id":"camera3","frameRate":10}]}"""));
        Assert.Equal("camera3: that camera is not connected (any more).", Refusal("""{"frameRate":10,"cameras":[{"device":"camera-id-9"}]}"""));
        Assert.Equal(15, session.GetState().Video.FrameRate); // the frame rate in the same request was not applied either

        // A camera added that cannot be used is not added.
        Assert.Equal("camera3: Spare camera cannot be used: it is in use by another program", Refusal("""{"cameras":[{"device":"camera-id-3"}]}"""));
        Assert.Equal(["camera", "camera2"], session.GetState().Cameras.Streams.Select(stream => stream.Id));

        // Up to the most there can be, and no more.
        machine.Unusable.Clear();
        session.Configure(Configure("""{"cameras":[{"device":"camera-id-2"},{"device":"camera-id-3"}]}"""));
        Assert.Equal(["screen1", "camera", "camera2", "camera3", "camera4"], SourceIds(session));
        Assert.Equal([100, 103, 104, 105], session.GetState().Sources.Where(source => source.Kind == SourceKind.Camera).Select(source => source.Number));
        Assert.Equal($"cameras: {CameraSlot.MaxCameras} cameras are there already, the most there can be.", Refusal("""{"cameras":[{"device":"camera-id-4"}]}"""));

        // A camera switched off in one place can be captured in another by the same request.
        session.Configure(Configure("""{"cameras":[{"id":"camera","device":"none"},{"id":"camera4","device":"camera-id-0"}]}"""));
        Assert.Equal([("camera", null), ("camera2", "camera-id-1"), ("camera3", "camera-id-2"), ("camera4", "camera-id-0")], session.GetState().Cameras.Streams.Select(stream => (stream.Id, stream.Selected)));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void With_the_camera_inset_only_the_first_camera_goes_in_the_corner_and_the_others_are_recorded_on_their_own()
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera");
        using (CaptureSession session = Session(machine, "--camera", "Webcam", "--camera", "Document camera", "--camera-inset", "top-left/50"))
        {
            session.Start();
            Assert.Equal(["screen1", "camera", "camera2"], SourceIds(session));
            WaitForFrames([.. machine.Screens, .. machine.CamerasOpened]);
        }

        Assert.Equal(["take-camera2.mp4", "take-screen1.mp4"], Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order());
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Pausing_the_camera_pauses_every_camera_together()
    {
        var machine = new FakeSessionHost(1, "Webcam", "Document camera");
        using CaptureSession session = Session(machine, "--camera", "Webcam", "--camera", "Document camera");
        session.Start();
        WaitForFrames(machine.CamerasOpened);

        session.Execute(new CommandRequest(CommandTarget.Camera, CommandAction.Pause, PauseReason.Privacy));

        Assert.Equal(PauseReason.Privacy, session.GetState().Privacy.Camera);
        Assert.True(
            SpinWait.SpinUntil(() => machine.Titles.LastOrDefault() == "capture: recording · 2 cameras on · cameras paused", Patience),
            $"the title says {machine.Titles.LastOrDefault()}");

        // Neither camera is read while paused: each shows the PAUSED card.
        Thread.Sleep(300);
        int[] before = [.. machine.CamerasOpened.Select(camera => camera.Captures)];
        Thread.Sleep(500);
        Assert.Equal(before, machine.CamerasOpened.Select(camera => camera.Captures));
        WaitForFrames(machine.Screens);
    }

    /// <summary>Waits until <paramref name="find"/> gives something, and returns it.</summary>
    private static T WaitFor<T>(Func<T?> find, string failure)
        where T : class
    {
        T? found = null;
        Assert.True(SpinWait.SpinUntil(() => (found = find()) is not null, Patience), failure);
        return found!;
    }

    /// <summary>Waits until the session's one stream has encoded <paramref name="frames"/> more pictures: every one encoded from then on is what its source shows now.</summary>
    private static void WaitForEncoded(CaptureSession session, int frames)
    {
        long encoded = session.GetVideoStats().Single().Stats.FramesEncoded;
        Assert.True(
            SpinWait.SpinUntil(() => session.GetVideoStats().Single().Stats.FramesEncoded >= encoded + frames, Slow),
            $"{frames} more pictures were not encoded");
    }

    /// <summary>A session on the stand-in machine: no server, no audio, recording from the start to the test's folder at 15 fps.</summary>
    private CaptureSession Session(FakeSessionHost machine, params string[] extra) => Session(machine, audio: null, extra);

    /// <summary>As <see cref="Session(FakeSessionHost, string[])"/>, with audio recorded from <paramref name="audio"/> (null: no audio).</summary>
    private CaptureSession Session(FakeSessionHost machine, IReadOnlyList<string>? audio, params string[] extra) => Session(machine, audio, encryptTo: null, extra);

    /// <summary>As <see cref="Session(FakeSessionHost, IReadOnlyList{string}, string[])"/>, recording encrypted to <paramref name="encryptTo"/> unless it is null.</summary>
    private CaptureSession Session(FakeSessionHost machine, IReadOnlyList<string>? audio, EncryptionRecipient? encryptTo, params string[] extra)
    {
        string config = Path.Combine(_directory, "capture.json");
        File.WriteAllText(config, "{}");
        Options options = Options.Load([
            "--config", config, "--no-server", .. audio is null ? ["--no-audio"] : Array.Empty<string>(), "--stats", "0", "--fps", "15", "--camera-fps", "15",
            "--output-dir", _directory, "-o", "take.mp4", "--encoder", "software", .. extra]);
        CameraDevice[] cameras = [.. options.CameraSelectors.Select(name => machine.Cameras.Single(device => device.Name == name))];
        return new CaptureSession(options, machine.Displays, audio ?? [], cameras, machine.Host, encryptTo: encryptTo);
    }

    private static string[] SourceIds(CaptureSession session) => [.. session.GetState().Sources.Select(source => source.Id)];

    private static ConfigureRequest Configure(string json) => ConfigureRequest.Parse(JsonDocument.Parse(json).RootElement);

    /// <summary>Waits until each source has been captured a few times: frames are on their way to the files.</summary>
    private static void WaitForFrames(IEnumerable<FakeFrameSource> sources)
    {
        foreach (FakeFrameSource source in sources)
        {
            int before = source.Captures;
            Assert.True(SpinWait.SpinUntil(() => source.Captures >= before + 10, Slow), $"{source.Id} is not being captured");
        }
    }
}
