using System.Collections.Concurrent;
using Capture.Video;

namespace Capture.Phone;

/// <summary>
/// The phone window's small picture of what a call sends: the frames the call is sent
/// (<see cref="PhoneLine.VideoSent"/>), decoded on a thread of its own, the newest picture handed
/// to <c>show</c>. Frames that come faster than they are decoded are dropped, and decoding starts
/// again at the next key frame.
/// </summary>
internal sealed class PhonePreview : IDisposable
{
    private const int MaxQueued = 30; // a second of video, at most

    private readonly BlockingCollection<(string Source, EncodedVideoFrame Frame)> _frames = new(MaxQueued);
    private readonly Action<DecodedPicture> _show;
    private readonly Thread _thread;
    private volatile bool _dropped;

    /// <param name="show">Given each picture decoded, on the preview's thread.</param>
    public PhonePreview(Action<DecodedPicture> show)
    {
        _show = show;
        _thread = new Thread(Run) { IsBackground = true, Name = "phone-preview" };
        _thread.Start();
    }

    /// <summary>A frame a call was sent, from stream <paramref name="source"/>. Does not wait.</summary>
    public void Add(string source, EncodedVideoFrame frame)
    {
        if (!_frames.IsAddingCompleted && !_frames.TryAdd((source, frame)))
        {
            _dropped = true;
        }
    }

    /// <summary>Stops decoding.</summary>
    public void Dispose()
    {
        _frames.CompleteAdding();
        Threads.Stop(_thread, TimeSpan.FromSeconds(1), "the phone's preview may still be decoding");
    }

    private void Run()
    {
        H264Decoder? decoder = null;
        string? source = null;
        bool needKeyFrame = true;
        bool toldFailure = false;
        try
        {
            foreach ((string from, EncodedVideoFrame frame) in _frames.GetConsumingEnumerable())
            {
                if (from != source || _dropped)
                {
                    // Another stream, or frames lost: from its next key frame, with a new decoder for another.
                    if (from != source)
                    {
                        decoder?.Dispose();
                        decoder = null;
                        source = from;
                    }

                    _dropped = false;
                    needKeyFrame = true;
                }

                if (needKeyFrame && !frame.IsKeyFrame)
                {
                    continue;
                }

                needKeyFrame = false;
                DecodedPicture? picture;
                try
                {
                    picture = (decoder ??= new H264Decoder()).Decode(frame.Data);
                }
                catch (InvalidDataException)
                {
                    needKeyFrame = true;
                    continue;
                }
                catch (InvalidOperationException ex)
                {
                    if (!toldFailure)
                    {
                        toldFailure = true;
                        Log.Warn($"Phone: the window cannot show what calls are sent (no H.264 decoder: {ex.Message}).");
                    }

                    continue;
                }

                if (picture is not null)
                {
                    _show(picture);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn($"Phone: showing what calls are sent stopped: {ex.Message}", ex);
        }
        finally
        {
            decoder?.Dispose();
        }
    }
}
