using System.Globalization;
using Capture.Audio;
using Capture.Output;
using Capture.Video;

namespace Capture;

/// <summary>
/// The line the capture client logs every few seconds (--stats): for each stream that is being
/// captured, its frame rate and where the time per frame goes; then audio, streaming and
/// recording. When nothing is being captured it says so once instead.
/// </summary>
internal sealed class StatusLine : IDisposable
{
    private readonly MediaClock _clock;
    private readonly Func<IReadOnlyList<VideoPipeline>> _pipelines;
    private readonly Mp4Recorder _recorder;
    private readonly AudioMixer? _audio;
    private readonly StreamServer? _server;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new(false);

    // The figures at the last line, to report the change since. Only the status line's thread uses them.
    // By pipeline, not by stream id: a stream that is rebuilt (a new camera, a new layout) keeps its id but starts counting again.
    private readonly Dictionary<VideoPipeline, VideoStats> _lastStats = [];
    private long _lastAudioFrames;
    private long _lastTime;
    private bool _wasIdle;
    private volatile bool _disposed;
    private int _failed;

    /// <summary>Starts the status line's own thread, which logs a line every <paramref name="interval"/> until disposed; the first after one interval.</summary>
    /// <param name="interval">The time between lines (--stats).</param>
    /// <param name="clock">The session clock, which the rates are worked out on.</param>
    /// <param name="pipelines">The current streams; they change with the layout.</param>
    /// <param name="recorder">The recorder, whose state, length and size the line ends with.</param>
    /// <param name="audio">The audio mixer, for the audio sample rate it reaches; null without audio.</param>
    /// <param name="server">The stream server, for the viewers; null without one.</param>
    public StatusLine(TimeSpan interval, MediaClock clock, Func<IReadOnlyList<VideoPipeline>> pipelines, Mp4Recorder recorder, AudioMixer? audio, StreamServer? server)
    {
        _clock = clock;
        _pipelines = pipelines;
        _recorder = recorder;
        _audio = audio;
        _server = server;
        _lastTime = clock.Now;

        // A thread of its own rather than a thread-pool timer, whose callbacks can wait for a free
        // pool thread long enough for a short run to end without a single line.
        _thread = new Thread(() =>
        {
            while (!_stop.Wait(interval))
            {
                Print();
            }
        })
        { IsBackground = true, Name = "status-line" };
        _thread.Start();
    }

    /// <summary>Stops the thread, waiting up to 2 s for a line being written.</summary>
    public void Dispose()
    {
        _disposed = true;
        _stop.Set();
        Threads.Stop(_thread, TimeSpan.FromSeconds(2), "carrying on without it");
    }

    private static string Milliseconds(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    private void Print()
    {
        try
        {
            long now = _clock.Now;
            double seconds = (now - _lastTime) / (double)MediaClock.TicksPerSecond;
            if (seconds <= 0)
            {
                return;
            }

            var parts = new List<string>();
            var current = new Dictionary<VideoPipeline, VideoStats>();
            foreach (VideoPipeline pipeline in _pipelines())
            {
                string id = pipeline.Id;
                VideoStats stats = pipeline.GetStats();
                current[pipeline] = stats;
                if (DescribeStream(id, stats, _lastStats.GetValueOrDefault(pipeline), seconds) is { } line)
                {
                    parts.Add(line);
                }
            }

            _lastStats.Clear();
            foreach ((VideoPipeline pipeline, VideoStats stats) in current)
            {
                _lastStats[pipeline] = stats;
            }

            // Read every time, so that the first line after an idle spell covers only its own interval.
            long audioFrames = _audio?.FramesProduced ?? 0;
            long newAudioFrames = audioFrames - _lastAudioFrames;
            _lastAudioFrames = audioFrames;

            RecordingStatus recording = _recorder.GetStatus();

            // Someone listening to the sound alone keeps the audio devices open: not idle.
            bool idle = parts.Count == 0 && newAudioFrames == 0 && recording.State != RecordingState.Recording;
            if (idle)
            {
                if (!_wasIdle)
                {
                    Log.Info("Idle: nothing is being recorded or watched, so nothing is being captured.");
                }
            }
            else
            {
                if (_audio is not null)
                {
                    parts.Add($"audio {newAudioFrames * PcmFormat.SamplesPerFrame / seconds:0} samples/s");
                }

                if (_server is not null)
                {
                    parts.Add(_server.State switch
                    {
                        StreamingState.Stopped => "streaming stopped",
                        StreamingState.Paused => "streaming paused",
                        _ => $"streaming to {_server.ViewerCount} of {_server.ClientCount} clients",
                    });
                }

                parts.Add(recording.State switch
                {
                    RecordingState.Stopped => "not recording",
                    RecordingState.Paused => $"recording paused ({recording.PauseReason?.Label()}), {MediaClock.Describe(recording.Duration)}, {recording.Bytes / 1_048_576.0:0.0} MB",
                    _ => $"recorded {MediaClock.Describe(recording.Duration)}, {recording.Bytes / 1_048_576.0:0.0} MB",
                });

                Log.Info(string.Join(" | ", parts));
            }

            _wasIdle = idle;
            _lastTime = now;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // A line was being made while the capture client shut down.
        }
        catch (Exception ex)
        {
            // Said once, not every interval: the line is missing, and this says why.
            if (Interlocked.Exchange(ref _failed, 1) == 0)
            {
                Log.Warn($"The status line could not be made: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// "screen1 29.8 fps, capture 7.1 ms, copy 1.2 ms, H.264 2400 kbit/s (convert 3.0 ms, encode
    /// 9.2 ms, deliver 0.4 ms, 45 ms behind)", or null if it captured nothing. Every time is an
    /// average per frame over the interval; "behind" is how long after its capture a frame came
    /// out of the encoder. Pictures that went to the encoder on the GPU path (--gpu-path) are counted
    /// as "GPU path ... fps" (their painting and converting is in "copy"; "convert" is the CPU path's).
    /// A stream with a live encoder for viewers on slow networks, or a VP8 encoder for viewers that
    /// get VP8, says so at the end.
    /// </summary>
    internal static string? DescribeStream(string id, VideoStats stats, VideoStats last, double seconds)
    {
        long captured = stats.FramesCaptured - last.FramesCaptured;
        if (captured == 0)
        {
            return null;
        }

        long encoded = stats.FramesEncoded - last.FramesEncoded;
        long pictures = stats.JpegFrames - last.JpegFrames;
        long dropped = stats.FramesDropped - last.FramesDropped;
        long replaced = stats.JpegReplaced - last.JpegReplaced;
        long unchanged = stats.FramesUnchanged - last.FramesUnchanged;

        string line = $"{id} {captured / seconds:0.0} fps{(unchanged > 0 ? $" ({unchanged * 100 / captured}% unchanged)" : string.Empty)}, " +
                      $"capture {Milliseconds((stats.CaptureMs - last.CaptureMs) / captured)} ms, copy {Milliseconds((stats.CopyMs - last.CopyMs) / captured)} ms";
        if (encoded > 0)
        {
            line += $", H.264 {(stats.BytesEncoded - last.BytesEncoded) * 8 / seconds / 1000:0} kbit/s " +
                    $"(convert {Milliseconds((stats.ConvertMs - last.ConvertMs) / encoded)} ms, encode {Milliseconds((stats.EncodeMs - last.EncodeMs) / encoded)} ms, " +
                    $"deliver {Milliseconds((stats.DeliverMs - last.DeliverMs) / encoded)} ms, {(stats.LatencyMs - last.LatencyMs) / encoded:0} ms behind)";
        }

        if (pictures > 0)
        {
            line += $", JPEG {pictures / seconds:0.0} fps {(stats.JpegBytes - last.JpegBytes) * 8 / seconds / 1000:0} kbit/s " +
                    $"({Milliseconds((stats.JpegMs - last.JpegMs) / pictures)} ms{(replaced > 0 ? $", {replaced} replaced by newer ones before they were encoded" : string.Empty)})";
        }

        if (dropped > 0)
        {
            line += $", dropped {dropped}";
        }

        long onGpu = stats.GpuFrames - last.GpuFrames;
        if (onGpu > 0)
        {
            line += $", GPU path {onGpu / seconds:0.0} fps";
        }

        if (stats.LiveEncoding)
        {
            line += ", and a second encoder for slow networks";
        }

        if (stats.Vp8Encoding)
        {
            line += ", and a VP8 encoder for VP8 viewers";
        }

        return line;
    }
}
