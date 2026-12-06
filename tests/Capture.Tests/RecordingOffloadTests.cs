using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Capture.Output;
using Capture.Output.Storage;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// Moving finished recordings off the PC (<see cref="RecordingOffload"/>, --copy-to) to a folder
/// (<see cref="FileSystemStore"/>), with real files in temporary folders: a "share" is just another folder, and one that cannot be reached is
/// a path that runs through a file.
/// </summary>
public sealed class RecordingOffloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("capture-offload-").FullName;
    private readonly string _local;
    private readonly string _destination;
    private readonly RecordingNames _names;
    private TimeSpan _now = TimeSpan.FromHours(1);

    public RecordingOffloadTests()
    {
        _local = Directory.CreateDirectory(Path.Combine(_root, "local")).FullName;
        _destination = Path.Combine(_root, "share", "recordings");
        _names = new RecordingNames(_local, "take.mp4", segmented: false, overwrite: false);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_file_the_recorder_finishes_is_moved_with_its_event_log()
    {
        using var recorder = new Mp4Recorder(_local, "take.mp4", segmentLength: null, overwrite: false, hasAudio: false, createFile: (path, _, _, _) => new DiskFile(path));
        using (var offload = new RecordingOffload(new FileSystemStore(_destination), OffloadMode.Move, recorder.Folder, recorder.IsRecordingFile, () => [], clock: () => _now))
        {
            recorder.FileFinished += offload.Enqueue;
            var screen = new EncodedStream("screen1", 1, () => TestFrames.Config, () => { });
            recorder.SetSources([screen]);
            recorder.Start();
            for (int i = 0; i < 5; i++)
            {
                byte[] data = RandomNumberGenerator.GetBytes(5000);
                recorder.WriteVideo("screen1", new EncodedVideoFrame
                {
                    Data = data,
                    Timestamp = i * 1_000_000L,
                    Duration = 1_000_000,
                    IsKeyFrame = i == 0,
                    SequenceHeader = i == 0 ? TestNals.AccessUnit(TestNals.Sps, TestNals.Pps) : null,
                });
            }

            string local = Path.Combine(_local, "take.mp4");
            Assert.False(File.Exists(Path.Combine(_destination, "take.mp4")), "nothing goes while the file is being written");
            recorder.Stop();

            string moved = Path.Combine(_destination, "take.mp4");
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(local) && File.Exists(moved), TestTimeouts.Slow), "the file was not moved");
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(RecordingJournal.PathFor(local)), TestTimeouts.Slow), "its event log was not moved");

            using JsonDocument log = JsonDocument.Parse(File.ReadAllText(RecordingJournal.PathFor(moved)));
            Assert.Equal(Sha256(moved), log.RootElement.GetProperty("sha256").GetString());
            Assert.Equal(new MovedFile(moved, 25_000), offload.MovedTo(local));
            Assert.Equal((0, 1), (offload.GetStatus().Waiting, offload.GetStatus().Offloaded));
        }
    }

    [Fact]
    public void In_copy_mode_the_local_files_stay_and_are_not_copied_again_at_the_next_start()
    {
        string local = Recorded("take.mp4");
        using (RecordingOffload offload = Offload(OffloadMode.Copy))
        {
            offload.RunOnce();
            Assert.Equal(0, offload.GetStatus().Waiting);
            Assert.Null(offload.MovedTo(local));
        }

        Assert.True(File.Exists(local) && File.Exists(RecordingJournal.PathFor(local)));
        Assert.Equal(File.ReadAllBytes(local), File.ReadAllBytes(Path.Combine(_destination, "take.mp4")));
        Assert.Equal(File.ReadAllBytes(RecordingJournal.PathFor(local)), File.ReadAllBytes(Path.Combine(_destination, "take.events.json")));

        // The next start finds the file again, and sees that it is there already.
        using (RecordingOffload again = Offload(OffloadMode.Copy))
        {
            Assert.Equal([local], again.Waiting);
            again.RunOnce();
            Assert.Equal((0, 1), (again.GetStatus().Waiting, again.GetStatus().Offloaded));
        }

        Assert.Equal(["take.events.json", "take.mp4"], DestinationFiles());
    }

    [Fact]
    public void A_copy_that_does_not_match_is_thrown_away_and_the_local_file_kept_until_one_does()
    {
        string local = Recorded("take.mp4");
        int copies = 0;
        using RecordingOffload offload = Offload(OffloadMode.Move, afterCopy: temporary =>
        {
            if (copies++ == 0)
            {
                using var file = new FileStream(temporary, FileMode.Open);
                file.WriteByte(0xFF); // spoiled on the way
            }
        });

        offload.RunOnce();
        Assert.True(File.Exists(local) && File.Exists(RecordingJournal.PathFor(local)));
        Assert.Empty(DestinationFiles());
        OffloadStatus status = offload.GetStatus();
        Assert.Equal(1, status.Waiting);
        Assert.Contains("does not match", status.LastError);

        _now += TimeSpan.FromSeconds(1);
        offload.RunOnce();
        Assert.True(File.Exists(local), "tried again before its wait was over");

        _now += TimeSpan.FromSeconds(10);
        offload.RunOnce();
        Assert.False(File.Exists(local) || File.Exists(RecordingJournal.PathFor(local)));
        Assert.Equal(["take.events.json", "take.mp4"], DestinationFiles());
        Assert.Null(offload.GetStatus().LastError);
    }

    [Fact]
    public void A_file_that_is_not_the_one_its_event_log_recorded_is_never_moved()
    {
        string local = Recorded("take.mp4");
        File.AppendAllText(local, "changed since");
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();

        Assert.True(File.Exists(local) && File.Exists(RecordingJournal.PathFor(local)));
        Assert.Empty(DestinationFiles());
        Assert.Equal(0, offload.GetStatus().Waiting); // given up on, not tried for ever
    }

    [Fact]
    public void A_destination_that_cannot_be_reached_is_tried_again_until_it_can()
    {
        string blocker = Path.Combine(_root, "share");
        File.WriteAllText(blocker, "a file where the share's folder should be");
        string local = Recorded("take.mp4");
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();
        OffloadStatus status = offload.GetStatus();
        Assert.Equal(1, status.Waiting);
        Assert.Contains("cannot be reached", status.LastError);
        Assert.True(File.Exists(local));

        File.Delete(blocker); // the share is back
        offload.RunOnce();
        Assert.True(File.Exists(local), "tried again before the wait was over");

        _now += TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.FromMinutes(1), offload.GetStatus().OldestWait);
        offload.RunOnce();
        Assert.False(File.Exists(local));
        Assert.Equal(["take.events.json", "take.mp4"], DestinationFiles());
        Assert.Equal((0, TimeSpan.Zero, null), (offload.GetStatus().Waiting, offload.GetStatus().OldestWait, offload.GetStatus().LastError));
    }

    [Fact]
    public void What_an_earlier_run_finished_is_picked_up_and_nothing_being_written_or_not_ours_is_touched()
    {
        string finished = Recorded("take.mp4");
        string beingWritten = Path.Combine(_local, "take-2.mp4");
        File.WriteAllBytes(beingWritten, new byte[100]);
        File.WriteAllText(RecordingJournal.PathFor(beingWritten), """{ "file": "take-2.mp4", "stream": "screen1", "finished": null, "events": [] }""");
        string inUse = Recorded("take-3.mp4");
        string withoutLog = Path.Combine(_local, "take-4.mp4");
        File.WriteAllBytes(withoutLog, new byte[100]);
        string notOurs = Recorded("holiday.mp4");

        using var offload = new RecordingOffload(new FileSystemStore(_destination), OffloadMode.Move, _local, _names.Makes, () => [inUse], start: false, clock: () => _now);
        Assert.Equal([finished], offload.Waiting);
        offload.RunOnce();

        Assert.Equal(["take.events.json", "take.mp4"], DestinationFiles());
        Assert.All(new[] { beingWritten, inUse, withoutLog, notOurs }, path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public void A_name_the_destination_has_for_another_file_gets_a_number()
    {
        Directory.CreateDirectory(_destination);
        File.WriteAllText(Path.Combine(_destination, "take.mp4"), "another PC's take.mp4");
        string local = Recorded("take.mp4");
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();

        Assert.Equal(["take (2).events.json", "take (2).mp4", "take.mp4"], DestinationFiles());
        Assert.Equal("another PC's take.mp4", File.ReadAllText(Path.Combine(_destination, "take.mp4")));
        Assert.Equal(Path.Combine(_destination, "take (2).mp4"), offload.MovedTo(local)?.Path);
    }

    [Fact]
    public void A_file_an_earlier_try_copied_already_is_not_copied_twice()
    {
        string local = Recorded("take.mp4");
        Directory.CreateDirectory(_destination);
        File.Copy(local, Path.Combine(_destination, "take.mp4")); // copied and checked, then the program stopped before deleting it here
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();

        Assert.False(File.Exists(local));
        Assert.Equal(["take.events.json", "take.mp4"], DestinationFiles());
    }

    [Fact]
    public void An_encrypted_file_an_earlier_run_finished_is_moved_with_its_log_though_this_pc_can_read_neither()
    {
        using X509Certificate2 certificate = TestCertificates.Rsa();
        using EncryptionRecipient recipient = TestCertificates.Recipient(certificate);
        string finished = RecordedEncrypted("take.mp4.enc", recipient, finished: true);
        string unfinished = RecordedEncrypted("take-2.mp4.enc", recipient, finished: false);
        Directory.CreateDirectory(_destination);
        File.WriteAllText(Path.Combine(_destination, "take.mp4.enc"), "another PC's take");

        using RecordingOffload offload = Offload(OffloadMode.Move);
        Assert.Equal([finished], offload.Waiting);
        offload.RunOnce();

        Assert.Equal(["take (2).events.json.enc", "take (2).mp4.enc", "take.mp4.enc"], DestinationFiles());
        Assert.False(File.Exists(finished) || File.Exists(RecordingJournal.PathFor(finished)));
        Assert.True(File.Exists(unfinished));
    }

    private RecordingOffload Offload(OffloadMode mode, Action<string>? afterCopy = null) =>
        new(new FileSystemStore(_destination) { AfterCopy = afterCopy }, mode, _local, _names.Makes, () => [], start: false, clock: () => _now);

    /// <summary>A finished recording in the local folder: random bytes, with its event log finished as the recorder does it.</summary>
    private string Recorded(string name)
    {
        string path = Path.Combine(_local, name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(300_000));
        new RecordingJournal(path, "screen1", DateTimeOffset.Now).Finish(10);
        return path;
    }

    /// <summary>An encrypted recording in the local folder, finished or not, with its encrypted event log finished as the recorder does it.</summary>
    private string RecordedEncrypted(string name, EncryptionRecipient recipient, bool finished)
    {
        string path = Path.Combine(_local, name);
        using (var sink = new EncryptedFileSink(new FileStream(path, FileMode.Create, FileAccess.ReadWrite), recipient))
        {
            sink.Append(RandomNumberGenerator.GetBytes(300_000));
            if (finished)
            {
                sink.Finish();
            }
        }

        new RecordingJournal(path, "screen1", DateTimeOffset.Now, encryptTo: recipient).Finish(10);
        return path;
    }

    private string[] DestinationFiles() =>
        Directory.Exists(_destination) ? [.. Directory.GetFiles(_destination).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)] : [];

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>A recording file that is just the video's bytes, one after another, on the disk.</summary>
    private sealed class DiskFile(string path) : IRecordingFile
    {
        private readonly FileStream _file = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);

        public string Path { get; } = path;

        public long Duration { get; private set; }

        public long AudioEnd => 0;

        public void WriteVideo(ReadOnlySpan<byte> data, long time, long duration, bool isKeyFrame)
        {
            _file.Write(data);
            Duration = time + duration;
        }

        public void WriteAudio(long time, ReadOnlySpan<byte> pcm)
        {
        }

        public void PadAudioTo(long time)
        {
        }

        public void Finish() => _file.Dispose();
    }
}
