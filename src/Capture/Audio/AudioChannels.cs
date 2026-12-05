namespace Capture.Audio;

/// <summary>
/// How the recordings' sound is laid out (--audio-channels). Viewers get the mono mix either way,
/// and it is chosen at startup only.
/// </summary>
internal enum AudioChannels
{
    /// <summary>One channel: every device mixed together.</summary>
    Mono,

    /// <summary>
    /// Two channels: the recording devices (microphones, line in) on the left and the playback
    /// devices (recorded as what they play) on the right, each the mix of its own devices, so that
    /// the agent and the customer can be told apart.
    /// </summary>
    Split,
}

/// <summary>What an <see cref="AudioChannels"/> layout means for the recorded PCM and AAC.</summary>
internal static class AudioChannelsExtensions
{
    /// <summary>How many channels the recordings have: 1, or 2 when split.</summary>
    public static int Count(this AudioChannels channels) => channels == AudioChannels.Split ? 2 : 1;
}
