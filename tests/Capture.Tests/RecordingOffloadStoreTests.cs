using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Capture.Output;
using Capture.Output.Storage;

namespace Capture.Tests;

/// <summary>
/// What <see cref="RecordingOffload"/> decides, whatever the destination is: which name a file gets,
/// when it is tried again, and when the local files may be deleted. The destination is a
/// <see cref="FakeRecordingStore"/>; the recordings are real files in a temporary folder.
/// </summary>
public sealed class RecordingOffloadStoreTests : IDisposable
{
    private readonly string _local = Directory.CreateTempSubdirectory("capture-offload-store-").FullName;
    private readonly RecordingNames _names;
    private readonly FakeRecordingStore _store = new();
    private TimeSpan _now = TimeSpan.FromHours(1);

    public RecordingOffloadStoreTests() => _names = new RecordingNames(_local, "take.mp4", segmented: false, overwrite: false);

    public void Dispose() => Directory.Delete(_local, recursive: true);

    [Fact]
    public void A_file_is_stored_with_its_sha256_then_its_event_log_and_only_then_deleted_here()
    {
        string local = Recorded("take.mp4");
        byte[] content = File.ReadAllBytes(local);
        byte[] log = File.ReadAllBytes(RecordingJournal.PathFor(local));
        _store.BeforeStoreLog = _ => Assert.True(File.Exists(local), "the local file was deleted before its event log was stored");

        using (RecordingOffload offload = Offload(OffloadMode.Move))
        {
            offload.RunOnce();
            Assert.Equal(new MovedFile("fake://recordings/take.mp4", content.Length), offload.MovedTo(local));
            Assert.Equal((0, 1, null), (offload.GetStatus().Waiting, offload.GetStatus().Offloaded, offload.GetStatus().LastError));
            Assert.Equal("fake://recordings/", offload.GetStatus().Destination);
        }

        LocalRecording given = Assert.Single(_store.Given);
        Assert.Equal((local, (long)content.Length, Sha256(content), "video/mp4"), (given.Path, given.Bytes, given.Sha256, given.ContentType));
        Assert.Equal(content, _store.Objects["take.mp4"].Content);
        Assert.Equal(log, _store.Objects["take.events.json"].Content);
        Assert.Equal(["Reach", "Find take.mp4", "ReadLog take.events.json", "Store take.mp4", "StoreLog take.events.json"], _store.Calls);
        Assert.False(File.Exists(local) || File.Exists(RecordingJournal.PathFor(local)));
        Assert.True(_store.Disposed, "the offload disposes of its store");
    }

    [Fact]
    public void A_moved_file_whose_event_log_cannot_be_deleted_here_is_moved_all_the_same()
    {
        string local = Recorded("take.mp4");
        string journal = RecordingJournal.PathFor(local);
        using RecordingOffload offload = Offload(OffloadMode.Move);
        using (new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.Read)) // read, as it is, but not deleted
        {
            offload.RunOnce();
        }

        Assert.False(File.Exists(local));
        Assert.True(File.Exists(journal)); // left, and the log says so
        Assert.Equal(new MovedFile("fake://recordings/take.mp4", 300_000), offload.MovedTo(local));
        Assert.Equal((0, 1, null), (offload.GetStatus().Waiting, offload.GetStatus().Offloaded, offload.GetStatus().LastError));
        Assert.True(_store.Objects.ContainsKey("take.events.json"));
    }

    [Fact]
    public void A_file_the_destination_fails_to_take_stays_here_and_is_tried_again_after_a_wait()
    {
        string local = Recorded("take.mp4");
        int tries = 0;
        _store.BeforeStore = (_, _) => tries++ == 0 ? throw new StoreException("503 SlowDown: Please reduce your request rate.") : null;
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();
        Assert.True(File.Exists(local) && File.Exists(RecordingJournal.PathFor(local)));
        Assert.Empty(_store.Objects);
        Assert.Equal(1, offload.GetStatus().Waiting);
        Assert.Equal("take.mp4 could not be moved to fake://recordings/: 503 SlowDown: Please reduce your request rate.", offload.GetStatus().LastError);

        _now += TimeSpan.FromSeconds(5);
        offload.RunOnce();
        Assert.Equal(1, tries); // its wait is not over

        _now += TimeSpan.FromSeconds(5);
        offload.RunOnce();
        Assert.Equal(2, tries);
        Assert.False(File.Exists(local));
        Assert.Equal((0, null), (offload.GetStatus().Waiting, offload.GetStatus().LastError));
    }

    [Fact]
    public void Anything_else_a_store_throws_is_a_failure_of_that_file_and_stops_nothing()
    {
        string local = Recorded("take.mp4");
        _store.BeforeStore = (_, _) => throw new InvalidOperationException("the SDK could not\nmake sense of the answer");
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();

        Assert.True(File.Exists(local));
        Assert.Equal("take.mp4 could not be moved to fake://recordings/: the SDK could not.", offload.GetStatus().LastError);
    }

    [Fact]
    public void If_the_event_log_cannot_be_stored_the_file_stays_here_and_is_not_stored_twice()
    {
        string local = Recorded("take.mp4");
        int logTries = 0;
        _store.BeforeStoreLog = _ =>
        {
            if (logTries++ == 0)
            {
                throw new StoreException("the connection was reset.");
            }
        };
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();
        Assert.True(File.Exists(local) && File.Exists(RecordingJournal.PathFor(local)));
        Assert.True(_store.Objects.ContainsKey("take.mp4"));

        _now += RecordingOffload.FirstRetry;
        offload.RunOnce();
        Assert.False(File.Exists(local) || File.Exists(RecordingJournal.PathFor(local)));
        Assert.Single(_store.Given); // found there, the same size and SHA-256
        Assert.Equal(["take.events.json", "take.mp4"], _store.Objects.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_file_that_is_there_already_and_the_same_counts_as_done()
    {
        string local = Recorded("take.mp4");
        _store.Put("take.mp4", File.ReadAllBytes(local)); // an earlier run stored it, and stopped before deleting it here
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();

        Assert.Empty(_store.Given);
        Assert.False(File.Exists(local));
        Assert.Equal("fake://recordings/take.mp4", offload.MovedTo(local)?.Path);
        Assert.True(_store.Objects.ContainsKey("take.events.json"));
    }

    [Fact]
    public void A_name_another_file_has_gets_a_number()
    {
        string local = Recorded("take.mp4");
        _store.Put("take.mp4", RandomNumberGenerator.GetBytes(300_000)); // the same size, another PC's
        _store.Put("take (2).events.json", "{ \"another\": \"file's log\" }"u8.ToArray()); // a log without its file
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();

        Assert.Equal("fake://recordings/take (3).mp4", offload.MovedTo(local)?.Path);
        Assert.False(File.Exists(local));
        Assert.True(_store.Objects.ContainsKey("take (3).events.json"));
        Assert.Contains("Store take (3).mp4", _store.Calls);
        Assert.DoesNotContain("Store take.mp4", _store.Calls);
    }

    [Fact]
    public void A_name_taken_while_the_file_was_stored_gets_a_number_unless_it_was_taken_by_this_file()
    {
        string first = Recorded("take.mp4");
        _store.BeforeStore = (name, _) =>
        {
            if (name == "take.mp4")
            {
                _store.Put(name, RandomNumberGenerator.GetBytes(10)); // another capture client got there first
                return StoreOutcome.NameTaken;
            }

            return null;
        };
        using (RecordingOffload offload = Offload(OffloadMode.Move))
        {
            offload.RunOnce();
            Assert.Equal("fake://recordings/take (2).mp4", offload.MovedTo(first)?.Path);
        }

        // Taken by the same file (another run of this one, say): that is the file, stored.
        var store = new FakeRecordingStore();
        string second = Recorded("take-2.mp4");
        store.BeforeStore = (name, file) =>
        {
            store.Put(name, File.ReadAllBytes(file.Path));
            return StoreOutcome.NameTaken;
        };
        using (var offload = new RecordingOffload(store, OffloadMode.Move, _local, _names.Makes, () => [], start: false, clock: () => _now))
        {
            offload.RunOnce();
            Assert.Equal("fake://recordings/take-2.mp4", offload.MovedTo(second)?.Path);
        }
    }

    [Fact]
    public void A_destination_that_cannot_be_reached_holds_every_file_until_it_can()
    {
        string first = Recorded("take.mp4");
        string second = Recorded("take-2.mp4");
        _store.Unreachable = "no route to the host";
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();
        OffloadStatus status = offload.GetStatus();
        Assert.Equal((2, "fake://recordings/ cannot be reached: no route to the host."), (status.Waiting, status.LastError));
        Assert.DoesNotContain(_store.Calls, call => call.StartsWith("Find", StringComparison.Ordinal));

        _store.Unreachable = null;
        _now += TimeSpan.FromSeconds(9);
        offload.RunOnce();
        Assert.Equal(2, offload.GetStatus().Waiting); // its wait is not over

        _now += TimeSpan.FromSeconds(1);
        offload.RunOnce();
        Assert.False(File.Exists(first) || File.Exists(second));
        Assert.Equal((0, 2, null), (offload.GetStatus().Waiting, offload.GetStatus().Offloaded, offload.GetStatus().LastError));
    }

    [Fact]
    public void A_file_that_is_not_the_one_its_event_log_recorded_is_given_up_on()
    {
        string local = Recorded("take.mp4");
        File.AppendAllText(local, "changed since");
        using RecordingOffload offload = Offload(OffloadMode.Move);

        offload.RunOnce();

        Assert.True(File.Exists(local) && File.Exists(RecordingJournal.PathFor(local)));
        Assert.Empty(_store.Objects);
        Assert.Equal(0, offload.GetStatus().Waiting);
    }

    [Fact]
    public void Stopping_cancels_an_upload_that_does_not_finish_in_time_and_leaves_the_file_for_the_next_start()
    {
        string local = Recorded("take.mp4");
        _store.Hangs = true;
        var offload = new RecordingOffload(_store, OffloadMode.Move, _local, _names.Makes, () => []) { DrainTime = TimeSpan.FromMilliseconds(300) };
        Assert.True(_store.Hanging.Wait(TestTimeouts.Slow), "the upload did not start");

        var stopping = Stopwatch.StartNew();
        offload.Dispose();
        stopping.Stop();

        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(2), $"stopping took {stopping.Elapsed}");
        Assert.True(File.Exists(local) && File.Exists(RecordingJournal.PathFor(local)));
        Assert.Empty(_store.Objects);
        Assert.True(_store.Disposed);

        // The next start finds it, and moves it.
        var again = new FakeRecordingStore();
        using RecordingOffload next = new(again, OffloadMode.Move, _local, _names.Makes, () => [], start: false, clock: () => _now);
        Assert.Equal([local], next.Waiting);
        next.RunOnce();
        Assert.False(File.Exists(local));
    }

    [Fact]
    public void In_copy_mode_a_destination_that_keeps_no_sha256_is_not_read_back_at_every_start()
    {
        var folderLike = new FakeRecordingStore { KeepsSha256 = false };
        string local = Recorded("take.mp4");
        using (var offload = new RecordingOffload(folderLike, OffloadMode.Copy, _local, _names.Makes, () => [], start: false, clock: () => _now))
        {
            offload.RunOnce();
        }

        var again = new FakeRecordingStore { KeepsSha256 = false };
        foreach ((string name, FakeRecordingStore.Stored stored) in folderLike.Objects)
        {
            again.Objects[name] = stored;
        }

        using (var offload = new RecordingOffload(again, OffloadMode.Copy, _local, _names.Makes, () => [], start: false, clock: () => _now))
        {
            offload.RunOnce();
            Assert.Equal((0, 1), (offload.GetStatus().Waiting, offload.GetStatus().Offloaded));
        }

        Assert.True(File.Exists(local));
        Assert.Empty(again.Given);
        Assert.DoesNotContain(again.Calls, call => call.StartsWith("Sha256Of", StringComparison.Ordinal)); // its event log there said it was the same

        // Moving it reads it back first: the local file is only deleted once the copy itself is checked.
        var moving = new FakeRecordingStore { KeepsSha256 = false };
        foreach ((string name, FakeRecordingStore.Stored stored) in folderLike.Objects)
        {
            moving.Objects[name] = stored;
        }

        using (var offload = new RecordingOffload(moving, OffloadMode.Move, _local, _names.Makes, () => [], start: false, clock: () => _now))
        {
            offload.RunOnce();
        }

        Assert.Contains("Sha256Of take.mp4", moving.Calls);
        Assert.False(File.Exists(local));
    }

    [Fact]
    public void An_encrypted_file_goes_the_same_way_checked_against_the_file_as_it_is_here()
    {
        using X509Certificate2 certificate = TestCertificates.Rsa();
        using EncryptionRecipient recipient = TestCertificates.Recipient(certificate);
        string local = Path.Combine(_local, "take.mp4.enc");
        using (var sink = new EncryptedFileSink(new FileStream(local, FileMode.Create, FileAccess.ReadWrite), recipient))
        {
            sink.Append(RandomNumberGenerator.GetBytes(100_000));
            sink.Finish();
        }

        new RecordingJournal(local, "screen1", DateTimeOffset.Now, encryptTo: recipient).Finish(10);
        using RecordingOffload offload = Offload(OffloadMode.Move);
        Assert.Equal([local], offload.Waiting);
        byte[] content = File.ReadAllBytes(local);

        offload.RunOnce();

        LocalRecording given = Assert.Single(_store.Given);
        Assert.Equal((Sha256(content), "application/octet-stream"), (given.Sha256, given.ContentType));
        Assert.Equal(["take.events.json.enc", "take.mp4.enc"], _store.Objects.Keys.Order(StringComparer.Ordinal));
        Assert.False(File.Exists(local));
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private RecordingOffload Offload(OffloadMode mode) =>
        new(_store, mode, _local, _names.Makes, () => [], start: false, clock: () => _now);

    /// <summary>A finished recording in the local folder: random bytes, with its event log finished as the recorder does it.</summary>
    private string Recorded(string name)
    {
        string path = Path.Combine(_local, name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(300_000));
        new RecordingJournal(path, "screen1", DateTimeOffset.Now).Finish(10);
        return path;
    }
}
