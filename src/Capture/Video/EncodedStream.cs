namespace Capture.Video;

/// <summary>
/// A video stream as the outputs (the recorder and the viewers) see it: which one it is, the
/// configuration of its H.264, and how to ask it for a key frame. A pipeline makes its own once
/// (<see cref="VideoPipeline.Stream"/>), so an output can tell, by reference, a stream it already
/// has from another one put in its place with the same id (another camera, a screen set up again).
/// </summary>
/// <param name="id">"screen1", "desktop", "camera", "camera2".</param>
/// <param name="number">
/// Identifies the stream in binary messages (0-255): the screen number, 0 for the desktop, 100 for
/// the first camera (103 to 105 for the others). Viewers treat it as a handle, looked up in the
/// state's sources.
/// </param>
/// <param name="liveConfig">The settings of the stream's live encoder for viewers on slow networks while one runs (<see cref="VideoPipeline.SetLiveTarget"/>); none if not given.</param>
/// <param name="requestLiveKeyFrame">Asks that live encoder for a key frame; nothing if not given.</param>
internal sealed class EncodedStream(string id, int number, Func<H264EncoderConfig> config, Action requestKeyFrame, Func<H264EncoderConfig?>? liveConfig = null, Action? requestLiveKeyFrame = null)
{
    /// <summary>The stream's name in the protocol and the recordings: "screen1", "desktop", "camera", "camera2".</summary>
    public string Id { get; } = id;

    /// <summary>The stream's number in binary messages (0-255): the screen number, 0 for the desktop, 100 for the first camera (103 to 105 for the others).</summary>
    public int Number { get; } = number;

    /// <summary>The configuration of the H.264 the stream is producing now.</summary>
    public H264EncoderConfig Config => config();

    /// <summary>The configuration of the H.264 its live encoder is producing for viewers on slow networks; null while none runs.</summary>
    public H264EncoderConfig? LiveConfig => liveConfig?.Invoke();

    /// <summary>Asks for a key frame soon, rather than at the next scheduled one.</summary>
    public void RequestKeyFrame() => requestKeyFrame();

    /// <summary>Asks its live encoder, if one runs, for a key frame soon.</summary>
    public void RequestLiveKeyFrame() => requestLiveKeyFrame?.Invoke();

    public override string ToString() => Id;
}
