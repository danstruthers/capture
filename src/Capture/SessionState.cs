using Capture.Audio;
using Capture.Output;
using Capture.Video;

namespace Capture;

/// <summary>
/// The parts of the state viewers are sent (<see cref="StateMessage"/>), each made from what one
/// piece of the session reports; <see cref="CaptureSession.GetState"/> puts them together. The
/// first camera's part is <see cref="CameraStream.Describe(ICameraSource?, int, string?, IReadOnlyList{CameraDevice})"/>,
/// every camera's <see cref="CameraStreams.Describe"/>,
/// the audio devices' list <see cref="AudioDeviceList.Build"/>.
/// </summary>
internal static class SessionState
{
    /// <summary>The "recording" part: the recorder's status, and the files this run has recorded.</summary>
    public static RecordingInfo Recording(RecordingStatus status, string folder, IReadOnlyList<RecordedFile> files) =>
        new(
            status.State,
            [.. status.Files.Select(file => Path.GetFileName(file))],
            folder,
            Math.Round(status.Duration / (double)MediaClock.TicksPerSecond, 1),
            status.Bytes,
            status.Problem,
            files.Count(file => file.Finished) + files.Count(file => file.MovedTo is not null), // a move changes the list too
            status.PauseReason);

    /// <summary>One stream of the "sources" part, watched by <paramref name="viewers"/> viewers.</summary>
    public static SourceInfo Source(VideoPipeline pipeline, int viewers)
    {
        H264EncoderConfig config = pipeline.Config;
        CaptureArea? area = (pipeline.Source as IScreenSource)?.Area;
        return new SourceInfo(
            pipeline.Id,
            pipeline.Source.Number,
            pipeline.Source.Kind,
            pipeline.Source.Name,
            area is null ? [] : [.. area.Displays.Select(display => display.Number)],
            area?.IsPrimary ?? false,
            area?.Left ?? 0,
            area?.Top ?? 0,
            pipeline.Source.Width,
            pipeline.Source.Height,
            config.Width,
            config.Height,
            pipeline.FrameRate,
            config.BitrateBps / 1000,
            pipeline.IsCapturing,
            viewers,
            pipeline.Source.Method,
            pipeline.EncoderName,
            pipeline.EncoderIsHardware,
            pipeline.Problem,
            area?.Monitor,
            pipeline.IsOnGpuPath,
            pipeline.Vp8Failed);
    }

    /// <summary>The "audio" part, with audio on: what is selected, the devices connected now, and how the recordings' sound is laid out.</summary>
    public static AudioInfo Audio(AudioDeviceSupervisor devices, IReadOnlyList<AudioDeviceInfo> connected, AudioChannels channels)
    {
        IReadOnlyList<string> selection = devices.Selection;
        return new AudioInfo(
            Enabled: true,
            Source: AudioSelection.AsSource([.. selection])?.ToString().ToLowerInvariant() ?? "devices",
            Selected: selection,
            SampleRate: StreamFormat.SampleRate,
            Channels: channels,
            Devices: AudioDeviceList.Build(devices.GetEntries(), connected));
    }
}
