namespace Capture.Output;

/// <summary>How the MP4 files are laid out (--container).</summary>
internal enum ContainerFormat
{
    /// <summary>
    /// Fragmented MP4 (<see cref="FragmentedMp4Writer"/>): the index is written as the recording goes,
    /// a fragment about every third of a second and at every key frame, so a file that is never
    /// finalized (the process killed, a crash) still plays up to its last fragment.
    /// </summary>
    Fmp4,

    /// <summary>
    /// The usual MP4 layout: one index, written when the file is finalized. A file that is never
    /// finalized cannot be played at all. Some older editing programs need it.
    /// </summary>
    Mp4,
}
