namespace Capture.Video;

/// <summary>
/// A video stream as the outputs (the recorder and the viewers) see it: which one it is, the
/// configuration of its H.264, and how to ask it for a key frame. A pipeline makes its own once
/// (<see cref="VideoPipeline.Stream"/>), so an output can tell, by reference, a stream it already
/// has from another one put in its place with the same id (another camera, a screen set up again).
/// </summary>
/// <param name="id">"screen1", "desktop", "camera".</param>
/// <param name="number">
/// Identifies the stream in binary messages (0-255): the screen number, 0 for the desktop, 100 for
/// the camera. Viewers treat it as a handle, looked up in the state's sources.
/// </param>
internal sealed class EncodedStream(string id, int number, Func<H264EncoderConfig> config, Action requestKeyFrame)
{
    /// <summary>The stream's name in the protocol and the recordings: "screen1", "desktop", "camera".</summary>
    public string Id { get; } = id;

    /// <summary>The stream's number in binary messages (0-255): the screen number, 0 for the desktop, 100 for the camera.</summary>
    public int Number { get; } = number;

    /// <summary>The configuration of the H.264 the stream is producing now.</summary>
    public H264EncoderConfig Config => config();

    /// <summary>Asks for a key frame soon, rather than at the next scheduled one.</summary>
    public void RequestKeyFrame() => requestKeyFrame();

    public override string ToString() => Id;
}
