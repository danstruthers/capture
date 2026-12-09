using System.Text.Json;
using Capture.Audio;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// The recorder's bookkeeping, with stand-in files (<see cref="FakeRecordingFiles"/>) and frames
/// at exact times: which file each frame goes to, where it lands on that file's timeline, and what
/// happens at a pause, a new part, a new segment and a failure. RecordingRoundTripTests checks
/// that real files play back.
/// </summary>
public sealed class RecorderTests
{
    private static readonly long FrameDuration = Ms(100);
    private static readonly byte[] FirstSequenceHeader = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps);
    private static readonly byte[] OtherSequenceHeader = TestNals.AccessUnit([0x67, 0x64, 0x00, 0x28], TestNals.Pps); // another SPS: High profile, level 4

    [Fact]
    public void Pauses_markers_and_what_the_session_notes_go_in_every_files_event_log()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder(hasAudio: false);
        Stream[] streams = Attach(recorder, "screen1", "screen2");
        recorder.Start();
        foreach (Stream stream in streams)
        {
            stream.Frame(Ms(0), key: true);
        }

        recorder.Pause(PauseReason.Pci);
        recorder.Mark("complaint");
        recorder.Note(new RecordingEvent(0, default, "redact", "redaction 1 added"));
        recorder.Resume();
        recorder.Stop();
        Assert.True(SpinWait.SpinUntil(() => recorder.GetFiles().All(file => file.Finished), TestTimeouts.Slow), "the files were not finished");

        Assert.Equal(2, files.Journals.Count);
        foreach (string json in files.Journals.Values)
        {
            using JsonDocument log = JsonDocument.Parse(json);
            Assert.Equal(["begin", "pause", "marker", "redact", "resume"], log.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));
            Assert.Equal("0123", log.RootElement.GetProperty("sha256").GetString());
            Assert.Equal(1000, log.RootElement.GetProperty("bytes").GetInt64());
        }

        Assert.Throws<RefusedException>(() => recorder.Mark("too late"));
    }

    [Fact]
    public void Nothing_is_written_until_the_first_key_frame()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];

        recorder.Start();
        Assert.Equal(1, screen.KeyFramesRequested);

        screen.Frame(Ms(0));
        screen.Frame(Ms(100));
        Assert.Empty(files.Created);

        screen.Frame(Ms(200), key: true);
        screen.Frame(Ms(300));

        FakeRecordingFile file = files.Single();
        Assert.Equal(Path.Combine(FakeRecordingFiles.Folder, "take.mp4"), file.Path);
        Assert.Equal([(0, FrameDuration, true), (Ms(100), FrameDuration, false)], file.Video);
    }

    [Fact]
    public void A_new_encoder_configuration_continues_in_the_next_part()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();

        screen.Frames(from: 0, count: 5);
        screen.Frame(Ms(500), key: true, sequenceHeader: OtherSequenceHeader);
        screen.Frame(Ms(600));
        recorder.Dispose();

        Assert.Equal(["take.mp4", "take-part2.mp4"], files.Created.Select(file => Path.GetFileName(file.Path)));
        Assert.Equal(5, files.Named("take.mp4").Video.Count);

        // The new part has a timeline of its own, beginning with the key frame.
        FakeRecordingFile part2 = files.Named("take-part2.mp4");
        Assert.Equal(OtherSequenceHeader, part2.SequenceHeader);
        Assert.Equal([(0, FrameDuration, true), (Ms(100), FrameDuration, false)], part2.Video);
        Assert.All(files.Created, file => Assert.Equal(1, file.TimesFinished));
    }

    [Fact]
    public void Switching_the_camera_on_off_or_to_another_leaves_the_screens_file_alone()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder(hasAudio: false);
        var screen = new Stream("screen1", recorder);
        recorder.SetSources([screen.Source]);
        recorder.Start();
        screen.Frames(from: 0, count: 5);

        // On: the camera joins the recording in a file of its own, named with its id; only it is asked for a key frame.
        var camera = new Stream("camera", recorder);
        recorder.SetSources([screen.Source, camera.Source]);
        Assert.Equal((1, 1), (screen.KeyFramesRequested, camera.KeyFramesRequested));
        screen.Frames(from: 5, count: 5);
        camera.Frames(from: 5, count: 3);

        // Another camera: the camera's next file.
        var other = new Stream("camera", recorder);
        recorder.SetSources([screen.Source, other.Source]);
        screen.Frames(from: 10, count: 2);
        other.Frames(from: 10, count: 2);

        // Off, and on again: its next file once more.
        recorder.SetSources([screen.Source]);
        screen.Frames(from: 12, count: 2);
        var again = new Stream("camera", recorder);
        recorder.SetSources([screen.Source, again.Source]);
        screen.Frames(from: 14, count: 2);
        again.Frames(from: 14, count: 2);
        Assert.Equal(Ms(1600), recorder.GetStatus().Duration);
        recorder.Dispose();

        Assert.Equal(
            ["take.mp4", "take-camera.mp4", "take-camera-part2.mp4", "take-camera-part3.mp4"],
            files.Created.Select(file => Path.GetFileName(file.Path)));
        Assert.Equal(16, files.Named("take.mp4").Video.Count);
        Assert.Equal([3, 2, 2], [.. files.Created.Skip(1).Select(file => file.Video.Count)]);
        Assert.All(files.Created, file => Assert.Equal(1, file.TimesFinished));
    }

    [Fact]
    public void A_stream_that_joins_later_passes_over_names_an_earlier_run_left()
    {
        var files = new FakeRecordingFiles();
        files.Existing.Add(Path.Combine(FakeRecordingFiles.Folder, "take-camera.mp4"));
        Mp4Recorder recorder = files.NewRecorder(hasAudio: false);
        var screen = new Stream("screen1", recorder);
        recorder.SetSources([screen.Source]);
        recorder.Start();
        screen.Frames(from: 0, count: 2);

        var camera = new Stream("camera", recorder);
        recorder.SetSources([screen.Source, camera.Source]);
        camera.Frames(from: 2, count: 2);
        recorder.Dispose();

        Assert.Equal(["take.mp4", "take-camera-part2.mp4"], files.Created.Select(file => Path.GetFileName(file.Path)));
    }

    [Fact]
    public void A_segment_asks_for_a_key_frame_in_time_and_the_next_file_begins_with_it()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder(segmentLength: TimeSpan.FromSeconds(1));
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();

        screen.Frames(from: 0, count: 9);
        Assert.Equal(1, screen.KeyFramesRequested);

        screen.Frame(Ms(900)); // ends at the segment length: the next frame should be a key frame
        Assert.Equal(2, screen.KeyFramesRequested);

        screen.Frame(Ms(1000), key: true);
        recorder.Dispose();

        Assert.Equal(["take-001.mp4", "take-002.mp4"], files.Created.Select(file => Path.GetFileName(file.Path)));
        Assert.Equal(10, files.Named("take-001.mp4").Video.Count);
        Assert.Equal([(0, FrameDuration, true)], files.Named("take-002.mp4").Video);
    }

    [Fact]
    public void The_key_frame_asked_for_starts_the_next_segment_even_if_it_lands_a_little_short()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder(segmentLength: TimeSpan.FromSeconds(1));
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();

        screen.Frames(from: 0, count: 10);           // the last one asks for a key frame
        screen.Frame(Ms(1000) - 10, key: true);      // captured 1 µs early
        recorder.Dispose();

        Assert.Equal(["take-001.mp4", "take-002.mp4"], files.Created.Select(file => Path.GetFileName(file.Path)));
        Assert.Equal(10, files.Named("take-001.mp4").Video.Count);
    }

    [Fact]
    public void A_write_error_stops_the_recording_and_finishes_the_file()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        int changes = 0;
        recorder.StateChanged += () => changes++;

        screen.Frames(from: 0, count: 3);
        files.Single().FailWrites = true;
        screen.Frame(Ms(300));

        Assert.Equal(RecordingState.Stopped, recorder.State);
        Assert.Equal(1, changes);
        Assert.Equal("There is not enough space on the disk.", recorder.GetStatus().Problem);

        // Later frames go nowhere, and a new start makes a new recording.
        screen.Frame(Ms(400), key: true);
        Assert.Single(files.Created);
        recorder.Start();
        Assert.Null(recorder.GetStatus().Problem);
        screen.Frame(Ms(500), key: true);
        recorder.Dispose();

        Assert.Equal(["take.mp4", "take-2.mp4"], files.Created.Select(file => Path.GetFileName(file.Path)));
        Assert.Equal(3, files.Named("take.mp4").Video.Count);
        Assert.All(files.Created, file => Assert.Equal(1, file.TimesFinished));
    }

    [Fact]
    public void A_file_that_cannot_be_created_stops_the_recording_and_the_one_before_is_finished_once()
    {
        var files = new FakeRecordingFiles { FailCreating = 2 };
        Mp4Recorder recorder = files.NewRecorder(segmentLength: TimeSpan.FromSeconds(1));
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();

        screen.Frames(from: 0, count: 10);
        screen.Frame(Ms(1000), key: true);
        Assert.Equal(RecordingState.Stopped, recorder.State);
        recorder.Dispose();

        FakeRecordingFile first = files.Single();
        Assert.Equal(10, first.Video.Count);
        Assert.Equal(1, first.TimesFinished);
    }

    [Fact]
    public void Audio_goes_into_every_file_on_the_files_own_timeline()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Stream[] screens = Attach(recorder, "screen1", "screen2");
        recorder.Start();

        // Audio captured before a file's first video frame is not part of it.
        Audio(recorder, from: 0, to: Ms(40));
        screens[0].Frame(Ms(50), key: true);
        screens[1].Frame(Ms(90), key: true);
        Audio(recorder, from: Ms(60), to: Ms(100));

        Assert.Equal([(Ms(10), PcmFormat.SamplesPerFrame), (Ms(30), PcmFormat.SamplesPerFrame), (Ms(50), PcmFormat.SamplesPerFrame)], files.Named("take-screen1.mp4").Audio);
        Assert.Equal([(Ms(10), PcmFormat.SamplesPerFrame)], files.Named("take-screen2.mp4").Audio);
    }

    [Fact]
    public void Split_recordings_have_two_audio_channels_and_take_the_frames_two_channels()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder(audioChannels: AudioChannels.Split);
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frame(0, key: true);

        // A frame's two channels are written: as many samples of each, and the time they cover.
        recorder.WriteAudio(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Recorded = new short[2 * PcmFormat.SamplesPerFrame], Timestamp = 0 });
        FakeRecordingFile file = files.Single();
        Assert.Equal(2, file.AudioChannels);
        Assert.Equal([(0L, PcmFormat.SamplesPerFrame)], file.Audio);
        Assert.Equal(PcmFormat.FrameDuration, file.AudioEnd);

        // A mono frame does not fit, and is refused rather than written as half the time.
        Assert.Throws<ArgumentException>(() => recorder.WriteAudio(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Timestamp = PcmFormat.FrameDuration }));
        Assert.Single(file.Audio);

        // Two channels of AAC take twice the bit rate: 192 kbit/s rather than 96, for each file.
        Assert.Contains("(8384 kbit/s)", recorder.DescribeCost([4_000_000, 4_000_000]).Rate);
    }

    [Fact]
    public void A_pause_keeps_its_length_in_the_file_and_says_why()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frames(from: 0, count: 10);
        Audio(recorder, from: 0, to: Ms(980));

        recorder.Pause(PauseReason.Pci);
        Assert.Equal((RecordingState.Paused, PauseReason.Pci), (recorder.State, recorder.GetStatus().PauseReason));
        Assert.Equal(PauseReason.Pci, files.Pauses.Current); // what the streams and the audio follow

        // The streams go on, showing the PAUSED card, with silence; so do the files.
        Assert.True(recorder.WantsMedia);
        Assert.True(recorder.WantsAudio);
        screen.Frames(from: 10, count: 20);
        Audio(recorder, from: Ms(1000), to: Ms(2980));

        recorder.Resume();
        Assert.Null(files.Pauses.Current);
        Assert.Null(recorder.GetStatus().PauseReason);
        screen.Frames(from: 30, count: 10);

        FakeRecordingFile file = files.Single();
        Assert.Equal(40, file.Video.Count);
        Assert.Equal((Ms(3900), FrameDuration, false), file.Video[^1]);
        Assert.Equal(Ms(3000), file.AudioEnd);
        Assert.Equal(Ms(4000), recorder.GetStatus().Duration);
    }

    [Fact]
    public void After_the_mixer_skips_ahead_the_gap_is_filled_so_the_audio_stays_in_step_with_the_video()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frame(0, key: true);

        Audio(recorder, from: 0, to: Ms(980));
        Audio(recorder, from: Ms(3000), to: Ms(3100)); // two seconds the mixer never produced

        FakeRecordingFile file = files.Single();
        Assert.Equal([Ms(3000)], file.Padding);
        Assert.Equal(Ms(3000), file.Audio[50].Time);
        Assert.Equal(Ms(3120), file.AudioEnd);
    }

    [Fact]
    public void Audio_a_file_already_has_is_left_out()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frame(0, key: true);

        Audio(recorder, from: 0, to: Ms(100));
        Audio(recorder, from: Ms(60), to: Ms(100));

        Assert.Equal(6, files.Single().Audio.Count);
        Assert.Equal(Ms(120), files.Single().AudioEnd);
    }

    [Fact]
    public void A_file_that_ends_takes_the_audio_captured_before_its_end_which_arrives_later()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder(segmentLength: TimeSpan.FromSeconds(1));
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();

        // The video of the first second, and the key frame that begins the next file, arrive
        // before the audio that goes with them.
        screen.Frames(from: 0, count: 10);
        screen.Frame(Ms(1000), key: true);
        Audio(recorder, from: 0, to: Ms(980));
        Assert.True(recorder.WantsAudio);

        Audio(recorder, from: Ms(1000), to: Ms(1100));
        recorder.Dispose();

        FakeRecordingFile first = files.Named("take-001.mp4");
        Assert.Equal(50, first.Audio.Count);
        Assert.Equal(Ms(1000), first.AudioEnd);
        Assert.Equal(1, first.TimesFinished);

        FakeRecordingFile second = files.Named("take-002.mp4");
        Assert.Equal([0, Ms(20), Ms(40), Ms(60), Ms(80), Ms(100)], second.Audio.Select(block => block.Time));
    }

    [Fact]
    public void Stopping_keeps_the_audio_coming_until_it_has_reached_the_end_of_the_video()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frames(from: 0, count: 10);
        Audio(recorder, from: 0, to: Ms(500));

        recorder.Stop();
        Assert.False(recorder.WantsMedia);
        Assert.True(recorder.WantsAudio);

        Audio(recorder, from: Ms(520), to: Ms(980));
        Assert.True(recorder.WantsAudio);
        Audio(recorder, from: Ms(1000), to: Ms(1000));
        Assert.False(recorder.WantsAudio);

        Assert.Equal(Ms(1000), files.Single().AudioEnd);
        AssertFinishedSoon(files);
    }

    [Fact]
    public void At_shutdown_nothing_captured_after_the_end_is_written_though_what_was_captured_before_it_still_is()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder();
        Stream[] screens = Attach(recorder, "screen1", "screen2");
        recorder.Start();
        screens[0].Frames(from: 0, count: 5);
        screens[1].Frames(from: 0, count: 5);
        Audio(recorder, from: 0, to: Ms(300));

        // The program stops at 1 s. The first screen's encoder still has the pictures up to then;
        // the second screen goes on capturing while the first stops, and so does the sound.
        recorder.EndAt(Ms(1000));
        recorder.EndAt(Ms(1500)); // a later end does not move it
        screens[0].Frames(from: 5, count: 5);
        screens[1].Frames(from: 5, count: 20);
        screens[1].Frame(Ms(2500), key: true); // would have begun another file
        Audio(recorder, from: Ms(320), to: Ms(2500));
        recorder.Dispose();

        foreach (string name in (string[])["take-screen1.mp4", "take-screen2.mp4"])
        {
            FakeRecordingFile file = files.Named(name);
            Assert.Equal((Ms(900), FrameDuration, false), file.Video[^1]);
            Assert.Equal(Ms(1000), file.AudioEnd);
            Assert.Equal(1, file.TimesFinished);
        }

        Assert.Equal(2, files.Created.Count);
    }

    [Fact]
    public void Pausing_again_for_another_reason_carries_on_paused_for_that_reason()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Attach(recorder, "screen1");
        int changes = 0;
        recorder.StateChanged += () => changes++;
        recorder.Start();

        recorder.Pause();
        Assert.Equal(PauseReason.Manual, recorder.GetStatus().PauseReason);
        recorder.Pause(PauseReason.Privacy);
        Assert.Equal((RecordingState.Paused, PauseReason.Privacy), (recorder.State, recorder.GetStatus().PauseReason));
        Assert.Equal(PauseReason.Privacy, files.Pauses.Current);

        recorder.Pause(PauseReason.Privacy); // nothing new
        Assert.Equal(3, changes);
    }

    [Fact]
    public void A_recording_that_stops_by_itself_while_paused_ends_the_pause()
    {
        var files = new FakeRecordingFiles { FailCreating = 1 };
        using Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        recorder.Pause(PauseReason.Pci);

        screen.Frames(from: 0, count: 1); // the file cannot be created

        // Otherwise every stream would show the PAUSED card for good.
        Assert.Equal(RecordingState.Stopped, recorder.State);
        Assert.Null(files.Pauses.Current);
    }

    [Fact]
    public void Audio_that_never_comes_does_not_hold_a_file_open()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder(audioGrace: TimeSpan.FromMilliseconds(100));
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frames(from: 0, count: 10);

        recorder.Stop();
        AssertFinishedSoon(files);
        Assert.False(recorder.WantsAudio);
    }

    [Fact]
    public void Without_audio_a_file_is_finished_as_soon_as_its_video_ends()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder(hasAudio: false);
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frames(from: 0, count: 3);

        recorder.Stop();
        Assert.False(recorder.WantsAudio);
        AssertFinishedSoon(files);
    }

    [Fact]
    public void Recording_does_not_start_where_its_folder_cannot_be_made()
    {
        var files = new FakeRecordingFiles { FolderFails = true };
        using Mp4Recorder recorder = files.NewRecorder();
        Attach(recorder, "screen1");

        RefusedException refusal = Assert.Throws<RefusedException>(recorder.Start);
        Assert.Contains(FakeRecordingFiles.Folder, refusal.Message);
        Assert.Contains("--output-dir", refusal.Message);
        Assert.Equal(RecordingState.Stopped, recorder.State);
        Assert.Null(recorder.GetStatus().Problem); // refused, not failed: the one who asked is told
    }

    [Fact]
    public void Recording_does_not_start_without_room_for_it()
    {
        var files = new FakeRecordingFiles { FreeSpace = 100L * 1024 * 1024 };
        using Mp4Recorder recorder = files.NewRecorder();
        Attach(recorder, "screen1");

        RefusedException refusal = Assert.Throws<RefusedException>(recorder.Start);
        Assert.Contains("Only 100 MB is free", refusal.Message);
        Assert.Equal(RecordingState.Stopped, recorder.State);

        files.FreeSpace = null; // cannot be found out: no reason to refuse
        recorder.Start();
        Assert.Equal(RecordingState.Recording, recorder.State);
    }

    [Fact]
    public void Recording_stops_while_the_files_can_still_be_finalized_when_space_runs_low()
    {
        var files = new FakeRecordingFiles { FreeSpace = 10L * 1024 * 1024 * 1024 };
        using Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frames(from: 0, count: 3);
        int changes = 0;
        recorder.StateChanged += () => Interlocked.Increment(ref changes);

        files.FreeSpace = 400L * 1024 * 1024;

        Assert.True(SpinWait.SpinUntil(() => recorder.State == RecordingState.Stopped, TestTimeouts.Slow), "recording went on");
        AssertFinishedSoon(files);

        // The timer thread stops the recording under the recorder's lock and says so only after
        // letting go of it, so the change can be seen a moment before it is announced.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref changes) > 0, TestTimeouts.Brief), "the stop was not announced");
        Assert.Equal(1, Volatile.Read(ref changes));
        Assert.StartsWith("Only 400 MB is free", recorder.GetStatus().Problem);
    }

    [Fact]
    public void The_free_space_of_a_folder_that_does_not_exist_yet_is_that_of_the_nearest_one_above_it()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"capture-{Guid.NewGuid():N}", "deeper");

        long? free = Capture.Interop.Win32.FreeSpace(missing);

        Assert.NotNull(free);
        Assert.True(free > 0);
    }

    [Fact]
    public void The_cost_of_an_hour_is_logged_and_less_room_than_that_is_a_warning()
    {
        // Two streams at 4 Mbit/s with the 96 kbit/s audio track in each file: 1,024,000 bytes a second,
        // 3.4 GB an hour. Recording stops with 500 MB left, so 2 GB is 26 minutes.
        var files = new FakeRecordingFiles { FreeSpace = 2L * 1024 * 1024 * 1024 };
        using Mp4Recorder recorder = files.NewRecorder();

        (string rate, string? warning) = recorder.DescribeCost([4_000_000, 4_000_000]);
        Assert.Equal("Recording writes up to 3.4 GB an hour (8192 kbit/s); a still screen takes far less.", rate);
        Assert.Equal($"Only 2.0 GB is free in {FakeRecordingFiles.Folder}: about 26 minutes of recording before it stops for lack of space.", warning);

        files.FreeSpace = 4L * 1024 * 1024 * 1024;
        Assert.Null(recorder.DescribeCost([4_000_000, 4_000_000]).Warning);
        files.FreeSpace = null;
        Assert.Null(recorder.DescribeCost([4_000_000, 4_000_000]).Warning);
    }

    [Fact]
    public void Stopping_a_paused_recording_finishes_its_files()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder();
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();
        screen.Frames(from: 0, count: 3);
        recorder.Pause();

        recorder.Stop();
        Assert.Equal(RecordingState.Stopped, recorder.State);
        Assert.Null(files.Pauses.Current);
        recorder.Dispose();

        Assert.Equal(1, files.Single().TimesFinished);
    }

    [Fact]
    public void The_status_names_each_streams_file_and_counts_time_and_bytes()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Stream[] screens = Attach(recorder, "screen1", "screen2");
        recorder.Start();

        // The names are known before the first key frame arrives.
        Assert.Equal(["take-screen1.mp4", "take-screen2.mp4"], recorder.GetStatus().Files.Select(Path.GetFileName));

        screens[0].Frames(from: 0, count: 5);
        screens[1].Frames(from: 0, count: 3);

        RecordingStatus status = recorder.GetStatus();
        Assert.Equal(RecordingState.Recording, status.State);
        Assert.Equal(Ms(500), status.Duration);
        Assert.Equal(8 * Stream.FrameSize, status.Bytes);
    }

    [Fact]
    public void The_recorded_time_counts_across_parts_and_changes_of_streams_and_starts_again_with_a_new_recording()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder(hasAudio: false);
        Stream screen = Attach(recorder, "screen1")[0];
        recorder.Start();

        screen.Frames(from: 0, count: 5);                                      // 0.5 s in the first file
        screen.Frame(Ms(500), key: true, sequenceHeader: OtherSequenceHeader); // a new part
        screen.Frame(Ms(600));
        Assert.Equal(Ms(700), recorder.GetStatus().Duration);

        // The streams change: new files, and the time goes on from where it was.
        Stream[] streams = Attach(recorder, "screen1", "camera");
        Assert.Equal(Ms(700), recorder.GetStatus().Duration);
        streams[0].Frames(from: 8, count: 2);
        streams[1].Frames(from: 8, count: 1);
        Assert.Equal(Ms(900), recorder.GetStatus().Duration);

        recorder.Stop();
        recorder.Start();
        Assert.Equal(0, recorder.GetStatus().Duration);
    }

    [Fact]
    public void The_files_written_are_listed_each_with_its_own_number_and_whether_it_is_finished()
    {
        var files = new FakeRecordingFiles();
        Mp4Recorder recorder = files.NewRecorder(hasAudio: false);
        Stream[] screens = Attach(recorder, "screen1", "screen2");
        Assert.Empty(recorder.GetFiles());

        recorder.Start();
        screens[0].Frames(from: 0, count: 3);
        IReadOnlyList<RecordedFile> recording = recorder.GetFiles();
        Assert.Equal(["take-screen1.mp4"], recording.Select(file => Path.GetFileName(file.Path))); // the other has no frame yet
        Assert.False(recording.Single().Finished);

        screens[1].Frames(from: 0, count: 3);
        recorder.Stop();
        Assert.True(SpinWait.SpinUntil(() => recorder.GetFiles().All(file => file.Finished), TestTimeouts.Slow), "the files were not marked finished");

        // The next recording's files are added after them, numbered on.
        recorder.Start();
        screens[0].Frame(Ms(1000), key: true, sequenceHeader: FirstSequenceHeader);
        recorder.Dispose();
        Assert.Equal(
            [(1, "take-screen1.mp4"), (2, "take-screen2.mp4"), (3, "take-2-screen1.mp4")],
            recorder.GetFiles().Select(file => (file.Id, Path.GetFileName(file.Path))));
        Assert.All(recorder.GetFiles(), file => Assert.True(file.Finished));
    }

    [Fact]
    public void Every_change_of_state_is_announced()
    {
        var files = new FakeRecordingFiles();
        using Mp4Recorder recorder = files.NewRecorder();
        Attach(recorder, "screen1");
        var states = new List<RecordingState>();
        recorder.StateChanged += () => states.Add(recorder.State);

        recorder.Start();
        recorder.Pause();
        recorder.Resume();
        recorder.Stop();

        Assert.Equal([RecordingState.Recording, RecordingState.Paused, RecordingState.Recording, RecordingState.Stopped], states);
    }

    private static long Ms(long milliseconds) => milliseconds * MediaClock.TicksPerSecond / 1000;

    /// <summary>Waits for the recording's one file to be finished, which the recorder does in the background.</summary>
    private static void AssertFinishedSoon(FakeRecordingFiles files) =>
        Assert.True(SpinWait.SpinUntil(() => files.Single().TimesFinished == 1, TestTimeouts.Slow), "the file was not finished");

    private static Stream[] Attach(Mp4Recorder recorder, params string[] ids)
    {
        Stream[] streams = [.. ids.Select(id => new Stream(id, recorder))];
        recorder.SetSources([.. streams.Select(stream => stream.Source)]);
        return streams;
    }

    /// <summary>20 ms audio frames captured at <paramref name="from"/> up to and including <paramref name="to"/>.</summary>
    private static void Audio(Mp4Recorder recorder, long from, long to)
    {
        for (long time = from; time <= to; time += PcmFormat.FrameDuration)
        {
            recorder.WriteAudio(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Timestamp = time });
        }
    }

    /// <summary>A video stream feeding the recorder at 10 fps.</summary>
    private sealed class Stream(string id, Mp4Recorder recorder)
    {
        public const int FrameSize = 1000;

        public int KeyFramesRequested { get; private set; }

        /// <summary>The stream as the recorder sees it: one for the life of this stream, as a pipeline has.</summary>
        public EncodedStream Source => field ??= new(id, 1, () => TestFrames.Config, () => KeyFramesRequested++);

        public void Frame(long time, bool key = false, byte[]? sequenceHeader = null) =>
            recorder.WriteVideo(id, new EncodedVideoFrame
            {
                Data = new byte[FrameSize],
                Timestamp = time,
                Duration = FrameDuration,
                IsKeyFrame = key,
                SequenceHeader = key ? sequenceHeader ?? FirstSequenceHeader : null,
            });

        /// <summary>Frames <paramref name="from"/> to <paramref name="from"/> + <paramref name="count"/> - 1, the first of them a key frame.</summary>
        public void Frames(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                Frame(i * FrameDuration, key: i == from);
            }
        }
    }
}
