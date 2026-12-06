using System.Net;
using System.Text.Json;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>Who may list and download the recordings over HTTP, and what they get (<see cref="RecordingDownloads"/>).</summary>
public sealed class RecordingDownloadsTests : IDisposable
{
    private const string Token = "a-test-token-0123";
    private const string ViewToken = "a-view-token-4567";
    private const string MovedTo = @"\\fileserver\recordings\take-3.mp4"; // where --copy-to moved file 5
    private static readonly IReadOnlySet<string> ThisPc = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CAPTURE-PC" };

    private readonly string _folder = Directory.CreateTempSubdirectory("capture-downloads-").FullName;
    private readonly FakeRemoteControl _control = new();

    public RecordingDownloadsTests()
    {
        File.WriteAllBytes(Path.Combine(_folder, "take-screen1.mp4"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(_folder, "take-screen2.mp4"), new byte[2000]);
        File.WriteAllBytes(Path.Combine(_folder, "take-2.mp4"), new byte[300]);
        File.WriteAllBytes(Path.Combine(_folder, "not-recorded-here.mp4"), new byte[10]);
        var started = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        _control.Recordings = (_folder,
        [
            new RecordedFile(1, Path.Combine(_folder, "take-screen1.mp4"), started, Finished: true),
            new RecordedFile(2, Path.Combine(_folder, "take-screen2.mp4"), started, Finished: true),
            new RecordedFile(3, Path.Combine(_folder, "deleted-since.mp4"), started, Finished: true),
            new RecordedFile(4, Path.Combine(_folder, "take-2.mp4"), started.AddMinutes(5), Finished: false),
            new RecordedFile(5, Path.Combine(_folder, "take-3.mp4"), started.AddMinutes(10), Finished: true, new MovedFile(MovedTo, 4000)),
        ]);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void The_list_has_only_this_runs_files_that_are_still_there_or_were_moved_newest_first()
    {
        var listing = Assert.IsType<RecordingDownloads.Listing>(Decide("/recordings"));

        Assert.Equal(_folder, listing.List.Folder);
        Assert.Equal(
            [(5, "take-3.mp4", 4000L, true, MovedTo), (4, "take-2.mp4", 300L, false, null), (2, "take-screen2.mp4", 2000L, true, null), (1, "take-screen1.mp4", 1000L, true, null)],
            listing.List.Files.Select(file => (file.Id, file.Name, file.Bytes, file.Finished, file.MovedTo)));

        JsonElement json = JsonDocument.Parse(ViewerProtocol.Serialize(listing.List)).RootElement;
        Assert.Equal(["files", "folder"], json.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(["bytes", "finished", "id", "movedTo", "name", "started"], json.GetProperty("files")[0].EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public void A_finished_file_is_downloaded_by_its_number()
    {
        var download = Assert.IsType<RecordingDownloads.Download>(Decide("/recordings/2"));
        Assert.Equal((Path.Combine(_folder, "take-screen2.mp4"), "take-screen2.mp4"), (download.Path, download.Name));
    }

    [Theory]
    [InlineData("/recordings/3", 404)]             // listed once, but deleted since
    [InlineData("/recordings/9", 404)]             // never recorded
    [InlineData("/recordings/..%5Cnot-recorded-here.mp4", 404)]
    [InlineData("/recordings/not-recorded-here.mp4", 404)]
    [InlineData("/recordings/-1", 404)]
    [InlineData("/recordings/4", 409)]             // still being recorded
    [InlineData("/recordings/5", 410)]             // moved off this PC
    public void Anything_else_is_not_served(string path, int status)
    {
        Assert.Equal(status, Assert.IsType<RecordingDownloads.Refusal>(Decide(path)).Status);
    }

    [Fact]
    public void A_file_moved_off_this_pc_says_where_it_went()
    {
        RecordingDownloads.Refusal refusal = Assert.IsType<RecordingDownloads.Refusal>(Decide("/recordings/5"));
        Assert.Equal(410, refusal.Status);
        Assert.Contains(MovedTo, refusal.Message);
    }

    [Theory]
    [InlineData(null, "localhost:8081", true)]
    [InlineData(null, "127.0.0.1:8081", true)]
    [InlineData(null, "192.168.1.20:8081", true)]
    [InlineData(null, "capture-pc:8081", true)]
    [InlineData(null, "attacker.example:8081", false)]          // a name pointed at this PC (DNS rebinding)
    [InlineData(null, null, false)]
    [InlineData("http://localhost:8081", "localhost:8081", true)] // the page served here
    [InlineData("http://attacker.example:8081", "attacker.example:8081", false)]
    [InlineData("https://elsewhere.example", "localhost:8081", false)]
    [InlineData("https://viewer.example", "localhost:8081", true)] // given with --allow-origin
    public void Only_clients_that_could_reach_the_WebSocket_are_served(string? origin, string? host, bool served)
    {
        RecordingDownloads.Answer answer = Decide("/recordings", origin: origin, host: host, allowedOrigins: ["https://viewer.example"]);
        Assert.Equal(served, answer is RecordingDownloads.Listing);
    }

    [Fact]
    public void The_token_is_needed_when_there_is_one()
    {
        Assert.Equal(403, Assert.IsType<RecordingDownloads.Refusal>(Decide("/recordings", token: null, needsToken: true)).Status);
        Assert.Equal(403, Assert.IsType<RecordingDownloads.Refusal>(Decide("/recordings/1", token: "wrong-token-0123", needsToken: true)).Status);
        Assert.IsType<RecordingDownloads.Listing>(Decide("/recordings", token: Token, needsToken: true));
        Assert.IsType<RecordingDownloads.Listing>(Decide("/recordings", token: null, needsToken: false));
    }

    [Fact]
    public void Viewers_that_may_only_watch_get_nothing()
    {
        RecordingDownloads.Refusal refusal = Assert.IsType<RecordingDownloads.Refusal>(Decide("/recordings/1", remoteControl: false));
        Assert.Equal(403, refusal.Status);
        Assert.Contains("--no-remote-control", refusal.Message);
    }

    [Theory]
    [InlineData("/recordings")]
    [InlineData("/recordings/1")]
    public void The_view_only_token_gets_neither_the_list_nor_a_file(string path)
    {
        RecordingDownloads.Refusal refusal = Assert.IsType<RecordingDownloads.Refusal>(Decide(path, token: ViewToken, viewToken: ViewToken));
        Assert.Equal(403, refusal.Status);
        Assert.Contains("view-only token", refusal.Message);

        Assert.IsNotType<RecordingDownloads.Refusal>(Decide(path, token: Token, viewToken: ViewToken));
    }

    [Theory]
    [InlineData("/recordings", true)]
    [InlineData("/recordings/12", true)]
    [InlineData("/Recordings/", true)]
    [InlineData("/recordingsx", false)]
    [InlineData("/viewer.js", false)]
    [InlineData("/", false)]
    public void Only_the_recordings_paths_are_answered_here(string path, bool handled)
    {
        Assert.Equal(handled, RecordingDownloads.Handles(path));
    }

    [Fact]
    public void A_download_keeps_its_name_in_full_and_plainly_for_older_browsers()
    {
        Assert.Equal("attachment; filename=\"take.mp4\"; filename*=UTF-8''take.mp4", RecordingDownloads.ContentDisposition("take.mp4"));
        Assert.Equal("attachment; filename=\"_ber _quoted_.mp4\"; filename*=UTF-8''%C3%BCber%20%22quoted%22.mp4", RecordingDownloads.ContentDisposition("über \"quoted\".mp4"));
    }

    [Fact]
    public void An_encrypted_file_is_listed_and_downloaded_as_it_is_and_sent_as_bytes_rather_than_video()
    {
        string encrypted = Path.Combine(_folder, "take-4.mp4.enc");
        File.WriteAllBytes(encrypted, new byte[500]);
        _control.Recordings = (_folder, [new RecordedFile(6, encrypted, DateTimeOffset.Now, Finished: true)]);

        var listing = Assert.IsType<RecordingDownloads.Listing>(Decide("/recordings"));
        Assert.Equal(("take-4.mp4.enc", 500L), (listing.List.Files[0].Name, listing.List.Files[0].Bytes));
        var download = Assert.IsType<RecordingDownloads.Download>(Decide("/recordings/6"));
        Assert.Equal((encrypted, "take-4.mp4.enc"), (download.Path, download.Name));
        Assert.Equal("application/octet-stream", RecordingDownloads.ContentType(download.Name));
        Assert.Equal("video/mp4", RecordingDownloads.ContentType("take-4.mp4"));
    }

    private RecordingDownloads.Answer Decide(
        string path,
        string? token = Token,
        string? origin = null,
        string? host = "localhost:8081",
        bool needsToken = true,
        bool remoteControl = true,
        IReadOnlyList<string>? allowedOrigins = null,
        string? viewToken = null)
    {
        var settings = new StreamSettings(IPAddress.Loopback, 8081, allowedOrigins ?? [], null, H264Profile.Baseline, remoteControl, needsToken ? Token : null, viewToken);
        return RecordingDownloads.Decide(Uri.UnescapeDataString(path), token, origin, host, settings, _control, ThisPc);
    }
}
