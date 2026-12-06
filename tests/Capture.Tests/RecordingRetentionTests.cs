using Capture.Output;

namespace Capture.Tests;

/// <summary>Which files retention may delete (<see cref="RecordingNames.Makes"/>), and when it does (<see cref="RecordingRetention"/>).</summary>
public sealed class RecordingRetentionTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _folder = Directory.CreateTempSubdirectory("capture-retention-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("capture-20261201-101500.mp4", true)]
    [InlineData("capture-20261201-101500-2-screen1-part2.mp4", true)]
    [InlineData("CAPTURE-20261201-101500-camera-001.mp4", true)]
    [InlineData("capture-20261201-101500-desktop.mp4", true)]
    [InlineData("holiday.mp4", false)]
    [InlineData("capture-notes.mp4", false)]
    [InlineData("capture-20261201-101500.mkv", false)]
    [InlineData("capture-20261201-101500-screen1.mp4.enc", true)]
    [InlineData("capture-20261201-101500.events.json.enc", false)]
    [InlineData("capture-20261201-101500.enc", false)]
    [InlineData("capture-20261201-101500-edited.mp4", false)]
    public void Only_the_recorders_own_timestamped_names_are_recordings(string name, bool recording) =>
        Assert.Equal(recording, new RecordingNames(_folder, null, segmented: false, overwrite: false).Makes(Path.Combine(_folder, name)));

    [Theory]
    [InlineData("take.mp4", true)]
    [InlineData("take-2.mp4", true)]
    [InlineData("take-screen1-003.mp4", true)]
    [InlineData("take-final.mp4", false)]
    [InlineData("takeover.mp4", false)]
    [InlineData("capture-20261201-101500.mp4", false)]
    public void With_an_output_name_only_its_own_files_are(string name, bool recording) =>
        Assert.Equal(recording, new RecordingNames(_folder, "take.mp4", segmented: false, overwrite: false).Makes(Path.Combine(_folder, name)));

    [Fact]
    public void A_file_in_another_folder_is_never_one()
    {
        var names = new RecordingNames(_folder, null, segmented: false, overwrite: false);
        Assert.False(names.Makes(Path.Combine(Path.GetTempPath(), "capture-20261201-101500.mp4")));
    }

    [Fact]
    public void Recordings_older_than_the_days_kept_are_deleted_and_nothing_else()
    {
        string old = File("capture-20261120-090000.mp4", days: 15);
        string oldButWritten = File("capture-20261121-090000.mp4", days: 14);
        string recent = File("capture-20261203-090000.mp4", days: 2);
        string other = File("holiday.mp4", days: 400);

        IReadOnlyList<string> deleted = Retention(keepDays: 7, inUse: [oldButWritten]).Sweep(Now);

        Assert.Equal([old], deleted);
        Assert.All(new[] { oldButWritten, recent, other }, path => Assert.True(System.IO.File.Exists(path), path));
    }

    [Fact]
    public void The_oldest_go_first_until_the_rest_fit()
    {
        string oldest = File("capture-20261201-090000.mp4", days: 4, megabytes: 4);
        string middle = File("capture-20261202-090000.mp4", days: 3, megabytes: 4);
        string newest = File("capture-20261203-090000.mp4", days: 2, megabytes: 4);

        IReadOnlyList<string> deleted = Retention(maxGigabytes: 9.0 / 1024).Sweep(Now); // 9 MB: two of them fit

        Assert.Equal([oldest], deleted);
        Assert.True(System.IO.File.Exists(middle) && System.IO.File.Exists(newest));
    }

    [Fact]
    public void Encrypted_recordings_are_deleted_with_their_encrypted_event_logs()
    {
        string old = File("capture-20261120-090000.mp4.enc", days: 15);
        string log = File("capture-20261120-090000.events.json.enc", days: 15);
        string recent = File("capture-20261203-090000-screen1.mp4.enc", days: 2);

        IReadOnlyList<string> deleted = Retention(keepDays: 7).Sweep(Now);

        Assert.Equal([old], deleted);
        Assert.False(System.IO.File.Exists(log));
        Assert.True(System.IO.File.Exists(recent));
    }

    private RecordingRetention Retention(double? keepDays = null, double? maxGigabytes = null, string[]? inUse = null)
    {
        var names = new RecordingNames(_folder, null, segmented: false, overwrite: false);
        return new RecordingRetention(_folder, names.Makes, () => inUse ?? [], keepDays, maxGigabytes, start: false);
    }

    private string File(string name, double days, int megabytes = 1)
    {
        string path = Path.Combine(_folder, name);
        System.IO.File.WriteAllBytes(path, new byte[megabytes * 1024 * 1024]);
        System.IO.File.SetLastWriteTimeUtc(path, Now - TimeSpan.FromDays(days));
        return path;
    }
}
