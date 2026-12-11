using System.Security.Cryptography;
using Capture.Output.Storage;

namespace Capture.Tests;

/// <summary>
/// A folder or a share as the destination (<see cref="FileSystemStore"/>), with real files in a
/// temporary folder, and the stream every store reads a recording through
/// (<see cref="VerifyingFileStream"/>). A share is connected to as another account only through a
/// stand-in (<see cref="FakeShareConnector"/>), never for real.
/// </summary>
public sealed class FileSystemStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("capture-store-").FullName;
    private readonly string _destination;
    private readonly string _file;
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(3_000_000);

    public FileSystemStoreTests()
    {
        _destination = Path.Combine(_root, "share", "recordings");
        _file = Path.Combine(_root, "take.mp4");
        File.WriteAllBytes(_file, _content);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_file_is_copied_checked_and_named_and_never_replaces_another()
    {
        using var store = new FileSystemStore(_destination);
        Assert.Null(store.Reach(default));
        Assert.Equal("a folder", store.Kind);

        Assert.Equal(StoreOutcome.Stored, store.Store("take.mp4", Local(), default));
        Assert.Equal(_content, File.ReadAllBytes(Path.Combine(_destination, "take.mp4")));
        Assert.Equal(new StoredObject(_content.Length, null), store.Find("take.mp4", default)); // a folder keeps no SHA-256 ...
        Assert.Equal(Sha256(_content), store.Sha256Of("take.mp4", default)); // ... it reads the file back
        Assert.Null(store.Find("take (2).mp4", default));
        Assert.Null(store.Sha256Of("take (2).mp4", default));

        File.WriteAllText(Path.Combine(_destination, "take (2).mp4"), "another PC's");
        Assert.Equal(StoreOutcome.NameTaken, store.Store("take (2).mp4", Local(), default));
        Assert.Equal("another PC's", File.ReadAllText(Path.Combine(_destination, "take (2).mp4")));
        Assert.Equal(["take (2).mp4", "take.mp4"], Files()); // no temporary copy left behind
        Assert.Equal(Path.Combine(_destination, "take.mp4"), store.Where("take.mp4"));
    }

    [Fact]
    public void A_copy_that_does_not_match_when_read_back_is_thrown_away()
    {
        using var store = new FileSystemStore(_destination)
        {
            AfterCopy = temporary =>
            {
                using var file = new FileStream(temporary, FileMode.Open);
                file.WriteByte(0xFF);
            },
        };
        Assert.Null(store.Check(default));

        StoreException refused = Assert.Throws<StoreException>(() => store.Store("take.mp4", Local(), default));
        Assert.Contains("does not match", refused.Message);
        Assert.Empty(Files());
    }

    [Fact]
    public void A_local_file_that_is_not_the_one_expected_is_never_copied_whole()
    {
        using var store = new FileSystemStore(_destination);
        Directory.CreateDirectory(_destination);

        Assert.Throws<LocalFileChangedException>(() => store.Store("take.mp4", Local() with { Sha256 = Sha256([1, 2, 3]) }, default));
        Assert.Empty(Files());

        Assert.Throws<LocalFileChangedException>(() => store.Store("take.mp4", Local() with { Bytes = _content.Length - 1 }, default)); // longer than it was
        Assert.Empty(Files());
    }

    [Fact]
    public void An_event_log_replaces_one_of_its_name()
    {
        using var store = new FileSystemStore(_destination);
        Directory.CreateDirectory(_destination);
        Assert.Null(store.ReadLog("take.events.json", default));

        store.StoreLog("take.events.json", "{ \"first\": 1 }"u8.ToArray(), default);
        store.StoreLog("take.events.json", "{ \"second\": 2 }"u8.ToArray(), default);

        Assert.Equal("{ \"second\": 2 }"u8.ToArray(), store.ReadLog("take.events.json", default));
        Assert.Equal(["take.events.json"], Files());
    }

    [Fact]
    public void A_folder_that_cannot_be_made_cannot_be_reached()
    {
        File.WriteAllText(Path.Combine(_root, "share"), "a file where the share's folder should be");
        using var store = new FileSystemStore(_destination);

        Assert.NotNull(store.Reach(default));
        Assert.NotNull(store.Check(default));
    }

    [Fact]
    public void A_share_is_connected_to_as_the_account_given_and_the_password_is_never_shown()
    {
        var connector = new FakeShareConnector { Error = 1326 }; // the user name or password is incorrect
        var login = new ShareLogin(@"\\fileserver\recordings", @"FILESERVER\recorder", "hush-p4ssw0rd", connector);
        using (var store = new FileSystemStore(_destination, login))
        {
            string? refused = store.Reach(default);
            Assert.NotNull(refused);
            Assert.Contains(@"\\fileserver\recordings could not be connected to as FILESERVER\recorder: ", refused);
            Assert.DoesNotContain("hush", refused);
            Assert.DoesNotContain("hush", login.ToString());
            Assert.False(Directory.Exists(_destination), "the folder was used without the connection");

            connector.Error = 0;
            Assert.Null(store.Reach(default));
            Assert.Null(store.Reach(default));
            Assert.Equal(StoreOutcome.Stored, store.Store("take.mp4", Local(), default));
            Assert.Equal([@"\\fileserver\recordings FILESERVER\recorder hush-p4ssw0rd", @"\\fileserver\recordings FILESERVER\recorder hush-p4ssw0rd"], connector.Connects);
            Assert.Empty(connector.Disconnects);
        }

        Assert.Equal([@"\\fileserver\recordings"], connector.Disconnects);
    }

    [Fact]
    public void A_share_whose_folder_cannot_be_reached_is_connected_to_again_next_time()
    {
        var connector = new FakeShareConnector();
        using var store = new FileSystemStore(_destination, new ShareLogin(@"\\fileserver\recordings", "recorder", "hush", connector));
        string blocker = Path.Combine(_root, "share");
        File.WriteAllText(blocker, "the share went away");

        Assert.NotNull(store.Reach(default));
        Assert.Single(connector.Disconnects); // ended before it is made again
        File.Delete(blocker);
        Assert.Null(store.Reach(default));

        Assert.Equal(2, connector.Connects.Count);
        store.Dispose();
        Assert.Equal(2, connector.Disconnects.Count);
    }

    [Fact]
    public void A_share_that_cannot_be_connected_to_again_is_left_with_no_connection()
    {
        var connector = new FakeShareConnector();
        var store = new FileSystemStore(_destination, new ShareLogin(@"\\fileserver\recordings", "recorder", "hush", connector));
        File.WriteAllText(Path.Combine(_root, "share"), "the share went away");

        Assert.NotNull(store.Reach(default));
        connector.Error = 53; // the network path was not found
        Assert.NotNull(store.Reach(default));
        store.Dispose();

        // Two tries, of which the first connected; it was ended, so none is left behind for Windows to keep.
        Assert.Equal(2, connector.Connects.Count);
        Assert.Equal([@"\\fileserver\recordings"], connector.Disconnects);
    }

    [Fact]
    public void The_stream_checks_the_sha256_before_it_hands_over_the_last_bytes()
    {
        using var stream = new VerifyingFileStream(Local() with { Sha256 = Sha256([1]) });
        byte[] buffer = new byte[1_000_000];
        long handedOver = 0;
        Assert.Throws<LocalFileChangedException>(() =>
        {
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                handedOver += read;
            }
        });

        Assert.Equal(2_000_000, handedOver);
        Assert.True(stream.Mismatched);
        Assert.False(stream.Verified);
        stream.Position = 0;
        Assert.Throws<LocalFileChangedException>(() => stream.Read(buffer)); // and every read after
    }

    [Fact]
    public void The_stream_hashes_the_file_from_its_start_whatever_is_read_again_or_skipped()
    {
        using var stream = new VerifyingFileStream(Local());
        byte[] buffer = new byte[700_000];
        stream.ReadExactly(buffer);
        stream.Position = 100_000; // a part sent again
        stream.ReadExactly(buffer);
        stream.Seek(2_000_000, SeekOrigin.Begin); // a part skipped
        Assert.Equal(_content.AsSpan(2_000_000, 700_000).ToArray(), Read(stream, 700_000));
        Assert.False(stream.Verified);

        stream.Position = 0;
        using var whole = new MemoryStream();
        stream.CopyTo(whole);
        Assert.Equal(_content, whole.ToArray());
        Assert.True(stream.Verified);
        Assert.Equal(_content.Length, stream.Length);
    }

    [Fact]
    public void The_stream_of_an_empty_file_is_checked_too()
    {
        File.WriteAllBytes(_file, []);
        using (var empty = new VerifyingFileStream(new LocalRecording(_file, 0, Sha256([]), "video/mp4")))
        {
            Assert.Equal(0, empty.Read(new byte[10]));
            Assert.True(empty.Verified);
        }

        using var wrong = new VerifyingFileStream(new LocalRecording(_file, 0, Sha256([1]), "video/mp4"));
        Assert.Throws<LocalFileChangedException>(() => wrong.Read(new byte[10]));
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static byte[] Read(Stream stream, int count)
    {
        byte[] bytes = new byte[count];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private LocalRecording Local() => new(_file, _content.Length, Sha256(_content), "video/mp4");

    private string[] Files() =>
        Directory.Exists(_destination) ? [.. Directory.GetFiles(_destination).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)] : [];

    /// <summary>Stands in for WNetAddConnection2: says what it was asked, and answers with <see cref="Error"/>.</summary>
    private sealed class FakeShareConnector : IShareConnector
    {
        /// <summary>The error code each connection answers with; 0 for success.</summary>
        public int Error { get; set; }

        /// <summary>Each connection asked for: the share, the user and the password.</summary>
        public List<string> Connects { get; } = [];

        /// <summary>Each share disconnected.</summary>
        public List<string> Disconnects { get; } = [];

        public int Connect(string share, string user, string password)
        {
            Connects.Add($"{share} {user} {password}");
            return Error;
        }

        public void Disconnect(string share) => Disconnects.Add(share);
    }
}
