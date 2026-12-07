using Capture.Output;

namespace Capture.Tests;

/// <summary>What recording files are called; the disk is a set of names here.</summary>
public sealed class RecordingNamesTests
{
    private static readonly string Folder = Path.GetFullPath(@"C:\recordings");
    private static readonly DateTime Now = new(2026, 11, 23, 9, 5, 7);

    private static string In(string name) => Path.Combine(Folder, name);

    [Fact]
    public void A_streams_files_are_numbered_by_segment_or_by_part()
    {
        var plain = new RecordingNames(Folder, "take.mp4", segmented: false, overwrite: false);
        var segmented = new RecordingNames(Folder, "take.mp4", segmented: true, overwrite: false);

        Assert.Equal([In("take.mp4"), In("take-part2.mp4"), In("take-part3.mp4")], [.. Enumerable.Range(1, 3).Select(n => plain.ForFile(In("take.mp4"), n))]);
        Assert.Equal([In("take-001.mp4"), In("take-002.mp4")], [.. Enumerable.Range(1, 2).Select(n => segmented.ForFile(In("take.mp4"), n))]);
    }

    [Fact]
    public void A_streams_next_file_passes_over_names_an_earlier_run_left_unless_told_to_overwrite()
    {
        HashSet<string> disk = [In("take-camera.mp4"), In("take-camera-part2.mp4")];
        var careful = new RecordingNames(Folder, "take.mp4", segmented: false, overwrite: false);
        var overwriting = new RecordingNames(Folder, "take.mp4", segmented: false, overwrite: true);

        Assert.Equal((In("take-camera-part3.mp4"), 3), careful.NextFile(In("take-camera.mp4"), 0, disk.Contains));
        Assert.Equal((In("take-camera-part4.mp4"), 4), careful.NextFile(In("take-camera.mp4"), 3, disk.Contains));
        Assert.Equal((In("take-camera.mp4"), 1), overwriting.NextFile(In("take-camera.mp4"), 0, disk.Contains));
    }

    [Fact]
    public void With_several_streams_each_files_name_has_the_streams_id()
    {
        Assert.Equal(In("take.mp4"), RecordingNames.ForStream(In("take.mp4"), "screen1", several: false));
        Assert.Equal(In("take-screen2.mp4"), RecordingNames.ForStream(In("take.mp4"), "screen2", several: true));
    }

    [Fact]
    public void Later_recordings_are_numbered_past_the_names_already_taken()
    {
        var names = new RecordingNames(Folder, "take.mp4", segmented: false, overwrite: false);
        HashSet<string> disk = [In("take-2.mp4")];

        Assert.Equal(In("take.mp4"), names.ForRecording(1, ["screen1"], Now, disk.Contains));
        Assert.Equal(In("take-3.mp4"), names.ForRecording(2, ["screen1"], Now, disk.Contains));
    }

    [Fact]
    public void A_name_is_taken_if_the_first_file_of_any_stream_exists()
    {
        var names = new RecordingNames(Folder, "take.mp4", segmented: true, overwrite: false);
        HashSet<string> disk = [In("take-2-screen2-001.mp4")];

        Assert.Equal(In("take-3.mp4"), names.ForRecording(2, ["screen1", "screen2"], Now, disk.Contains));
    }

    [Fact]
    public void A_taken_output_name_is_refused_unless_overwriting()
    {
        HashSet<string> disk = [In("take.mp4")];

        var careful = new RecordingNames(Folder, "take.mp4", segmented: false, overwrite: false);
        Assert.Contains("--overwrite", Assert.Throws<RefusedException>(() => careful.ForRecording(1, ["screen1"], Now, disk.Contains)).Message);

        var overwriting = new RecordingNames(Folder, "take.mp4", segmented: false, overwrite: true);
        Assert.Equal(In("take.mp4"), overwriting.ForRecording(1, ["screen1"], Now, disk.Contains));
    }

    [Fact]
    public void Without_an_output_name_recordings_are_named_after_when_they_started()
    {
        var names = new RecordingNames(Folder, null, segmented: false, overwrite: false);
        HashSet<string> disk = [In("capture-20261123-090507.mp4")];

        Assert.Equal(In("capture-20261123-090507-2.mp4"), names.ForRecording(1, ["screen1"], Now, disk.Contains));
        Assert.Equal(Folder, names.Folder);
    }

    [Fact]
    public void Retention_knows_the_files_of_every_stream_each_camera_a_region_and_a_window_included()
    {
        var names = new RecordingNames(Folder, "take.mp4", segmented: false, overwrite: false);

        Assert.All(
            ["take-camera.mp4", "take-camera2.mp4", "take-camera4-part2.mp4", "take-region.mp4", "take-window.mp4", "take-2-desktop.mp4"],
            name => Assert.True(names.Makes(In(name)), name));
        Assert.False(names.Makes(In("take-cameras.mp4")));
        Assert.False(names.Makes(In("take-microphone.mp4")));
    }

    [Fact]
    public void Encrypted_files_have_the_extension_added_and_taken_names_are_judged_by_it()
    {
        var names = new RecordingNames(Folder, "take.mp4", segmented: true, overwrite: false, encrypted: true);
        HashSet<string> encrypted = [In("take-screen1-001.mp4.enc")];
        HashSet<string> plain = [In("take-screen1-001.mp4")];

        Assert.Throws<RefusedException>(() => names.ForRecording(1, ["screen1", "screen2"], Now, encrypted.Contains));
        string recording = names.ForRecording(1, ["screen1", "screen2"], Now, plain.Contains);
        Assert.Equal(In("take.mp4"), recording);
        Assert.Equal((In("take-screen1-002.mp4.enc"), 2), names.NextFile(RecordingNames.ForStream(recording, "screen1", several: true), 0, encrypted.Contains));
        Assert.True(names.Makes(In("take-screen1-001.mp4.enc")) && names.Makes(In("take-screen1-001.mp4")));
        Assert.False(names.Makes(In("take-screen1-001.mp4.enc.tmp")));
        Assert.Equal(("take (2)", ".mp4.enc"), RecordingNames.Split("take (2).mp4.enc"));
        Assert.Equal(("take", ".mp4"), RecordingNames.Split("take.mp4"));
    }
}
