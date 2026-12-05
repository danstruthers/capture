using Capture.Video;

namespace Capture.Output;

/// <summary>
/// One file of a recording, as <see cref="Mp4Recorder"/> sees it: a fragmented MP4 file
/// (<see cref="FragmentedMp4Writer"/>, the default), one in the usual layout
/// (<see cref="Mp4FileWriter"/>; see <see cref="ContainerFormat"/>), or a stand-in that a test
/// can inspect. Times are on the file's own timeline, which starts at zero. The recorder
/// serializes every call, and calls <see cref="Finish"/> once, after the last write.
/// </summary>
internal interface IRecordingFile
{
    /// <summary>Where the file is: a full path.</summary>
    string Path { get; }

    /// <summary>Length of the video written so far, in ticks (100 ns): where its last frame ends.</summary>
    long Duration { get; }

    /// <summary>Where the audio written so far ends, in ticks (100 ns) from the start of the file.</summary>
    long AudioEnd { get; }

    /// <summary>
    /// Adds a frame of video: an H.264 access unit in Annex B (start codes), as the encoder gives
    /// it, at <paramref name="time"/> on the file's timeline. The first frame is a key frame, and
    /// each frame comes after the one before. Throws if an earlier write failed.
    /// </summary>
    void WriteVideo(ReadOnlySpan<byte> data, long time, long duration, bool isKeyFrame);

    /// <summary>
    /// Adds 48 kHz PCM (<see cref="Audio.PcmFormat"/>, in the track's channels, a sample of each in
    /// turn) to the audio track. The track is one continuous run of samples: the first block placed
    /// in it sets where it starts
    /// (<paramref name="time"/>), and every later one follows straight on from the one before,
    /// whatever its own time (<see cref="PcmTrack"/>). A file made without audio ignores it.
    /// </summary>
    void WriteAudio(long time, ReadOnlySpan<byte> pcm);

    /// <summary>
    /// Fills the audio track with silence up to <paramref name="time"/>, so that what is written
    /// next lines up with the video from there; an empty track is filled from the start of the
    /// file. Writes nothing if the track already reaches past that time, or the file has no audio.
    /// </summary>
    void PadAudioTo(long time);

    /// <summary>Makes the file complete and closes it. Logs a failure rather than throwing: it runs in the background.</summary>
    void Finish();
}

/// <summary>
/// Creates a recording file, replacing any file of that name, and its folder if needed. The video
/// is described by the encoder's configuration and the SPS/PPS of its first key frame; its audio
/// track has <c>audioChannels</c> channels (1, or 2 when the recordings are split), or there is
/// none when that is 0.
/// </summary>
internal delegate IRecordingFile RecordingFileFactory(string path, H264EncoderConfig video, byte[] sequenceHeader, int audioChannels);
