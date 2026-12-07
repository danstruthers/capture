using System.Text.RegularExpressions;

namespace Capture.Output;

/// <summary>
/// What recording files are called. A recording has one file per video stream at a time, and
/// those can run to several files each (segments, or a change of encoder configuration):
/// <list type="bullet">
/// <item>a recording: take.mp4 (--output), then take-2.mp4, take-3.mp4, ... for the next ones;
/// without --output, capture-&lt;date&gt;-&lt;time&gt;.mp4;</item>
/// <item>a stream's file, with several streams: take-screen1.mp4, take-screen2.mp4; a stream that joins
/// the recording later (a camera, switched on) always has its id: take-camera.mp4, take-camera2.mp4;</item>
/// <item>a stream's n-th file: take-001.mp4, take-002.mp4, ... with a segment length; otherwise
/// take.mp4, then take-part2.mp4, ... if the encoder configuration changes, or another stream
/// takes the place of this one (another camera);</item>
/// <item>an encrypted file (--encrypt-to) has <see cref="EncryptedFile.Extension"/> added: take.mp4.enc,
/// take-screen1-001.mp4.enc.</item>
/// </list>
/// A recording's and a stream's names (<see cref="ForRecording"/>, <see cref="ForStream"/>) are
/// without it; the files' (<see cref="ForFile"/>, <see cref="NextFile"/>) have it. Only
/// <see cref="ForRecording"/> and <see cref="NextFile"/> look at the disk, through the function
/// they are given.
/// </summary>
/// <param name="directory">The folder recordings go to.</param>
/// <param name="output">The recording's name (relative to <paramref name="directory"/> unless it is a full path), or null for timestamped names.</param>
/// <param name="segmented">Whether a segment length is set (--segment): a stream's files are then numbered -001, -002, ...</param>
/// <param name="overwrite">Whether names already taken are used again (--overwrite) rather than passed over.</param>
/// <param name="encrypted">Whether the files are encrypted (--encrypt-to), and so named with <see cref="EncryptedFile.Extension"/> at the end.</param>
internal sealed class RecordingNames(string directory, string? output, bool segmented, bool overwrite, bool encrypted = false)
{
    private readonly string _suffix = encrypted ? EncryptedFile.Extension : string.Empty;

    private readonly string _directory = Path.GetFullPath(directory);
    private readonly string? _output = output is null ? null : Path.GetFullPath(output, Path.GetFullPath(directory));

    /// <summary>The folder the recording files are written to.</summary>
    public string Folder => _output is null ? _directory : Path.GetDirectoryName(_output)!;

    /// <summary>The name of a stream's files within a recording: the recording's own, or with the stream's id added when there are <paramref name="several"/> streams (or may be: one joined later).</summary>
    /// <param name="recording">The recording's name, a full path (<see cref="ForRecording"/>).</param>
    /// <param name="streamId">The stream's id: screen1, desktop, camera and so on.</param>
    public static string ForStream(string recording, string streamId, bool several) =>
        several ? $"{Stem(recording)}-{streamId}{Path.GetExtension(recording)}" : recording;

    /// <summary>The <paramref name="number"/>-th file of a stream, counting from 1.</summary>
    /// <param name="stream">The name of the stream's files (<see cref="ForStream"/>), a full path.</param>
    public string ForFile(string stream, int number) =>
        (segmented ? $"{Stem(stream)}-{number:000}{Path.GetExtension(stream)}"
        : number == 1 ? stream
        : $"{Stem(stream)}-part{number}{Path.GetExtension(stream)}") + _suffix;

    /// <summary>
    /// The stream's next file after its <paramref name="last"/>-th (0 for its first): the next
    /// number whose name is free, unless --overwrite. A recording's name is chosen so that its
    /// streams' first files are free, but not the names of a stream that joins it later
    /// (take-camera.mp4), nor those of later parts, which an earlier run may have left.
    /// </summary>
    /// <param name="stream">The name of the stream's files (<see cref="ForStream"/>), a full path.</param>
    /// <param name="exists">Whether a file of that full path exists already.</param>
    /// <returns>The file's full path, and its number for the next call.</returns>
    public (string Path, int Number) NextFile(string stream, int last, Func<string, bool> exists)
    {
        for (int number = last + 1; ; number++)
        {
            string path = ForFile(stream, number);
            if (overwrite || !exists(path))
            {
                return (path, number);
            }
        }
    }

    /// <summary>
    /// The name of the <paramref name="number"/>-th recording (counting from 1) of the given
    /// streams. A name is taken if the first file of any of its streams <paramref name="exists"/>;
    /// a taken name is passed over, except that with --output (and without --overwrite) the first
    /// recording is refused instead, so that nobody's file is replaced by surprise.
    /// </summary>
    /// <param name="streamIds">The ids of the streams being recorded.</param>
    /// <param name="now">The local time the recording starts, for the timestamped name.</param>
    /// <returns>The recording's name, a full path; its streams' files are named from it.</returns>
    /// <exception cref="RefusedException">The first recording's --output name is taken, without --overwrite.</exception>
    public string ForRecording(int number, IReadOnlyList<string> streamIds, DateTime now, Func<string, bool> exists)
    {
        bool Taken(string recording) =>
            streamIds.Any(id => exists(ForFile(ForStream(recording, id, several: streamIds.Count > 1), 1)));

        if (_output is null)
        {
            string stem = Path.Combine(_directory, $"capture-{now:yyyyMMdd-HHmmss}");
            string path = $"{stem}.mp4";
            for (int n = 2; Taken(path); n++)
            {
                path = $"{stem}-{n}.mp4";
            }

            return path;
        }

        if (number == 1)
        {
            if (!overwrite && Taken(_output))
            {
                throw new RefusedException($"A recording called {Path.GetFileName(_output)} already exists in {Path.GetDirectoryName(_output)}. Choose another --output name or pass --overwrite.");
            }

            return _output;
        }

        for (int n = number; ; n++)
        {
            string path = $"{Stem(_output)}-{n}{Path.GetExtension(_output)}";
            if (overwrite || !Taken(path))
            {
                return path;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a file of this naming in <see cref="Folder"/>: the
    /// recording's name (capture-&lt;date&gt;-&lt;time&gt; without --output), then optionally a
    /// recording's number, a stream's id and a part or segment number, as the names above have them,
    /// encrypted or not (so that the files of runs with and without --encrypt-to are both).
    /// What retention may delete, so that nothing else in the folder ever is.
    /// </summary>
    public bool Makes(string path)
    {
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Folder, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string stem = _output is null ? @"capture-\d{8}-\d{6}" : Regex.Escape(Path.GetFileNameWithoutExtension(_output));
        string extension = Regex.Escape(_output is null ? ".mp4" : Path.GetExtension(_output));
        return Regex.IsMatch(
            Path.GetFileName(path),
            $@"^{stem}(-\d+)?(-(screen\d+|desktop|region|window|camera\d?))?(-part\d+|-\d{{3}})?{extension}({Regex.Escape(EncryptedFile.Extension)})?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// A file's name split where a number can go in it: take.mp4 into take and .mp4, and an
    /// encrypted take.mp4.enc into take and .mp4.enc.
    /// </summary>
    /// <param name="fileName">A file's name, without its folder.</param>
    public static (string Stem, string Extension) Split(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(EncryptedFile.WithoutExtension(fileName));
        return (stem, fileName[stem.Length..]);
    }

    private static string Stem(string path) => Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path));
}
