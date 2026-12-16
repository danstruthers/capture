namespace Capture.TalkBack;

/// <summary>
/// The callers' sound as this PC's speakers play it (CallerSpeakers): 48 kHz mono
/// 16-bit samples, a queue for each caller, added together as the speakers take them.
/// <para>
/// Packets come over the network unevenly, so a caller is heard only once <see cref="Prebuffer"/>
/// of their sound is waiting, and again after running dry: a short delay in place of a gap in
/// every word. A caller further ahead than <see cref="MaxQueued"/> (their clock runs faster than
/// the speakers', or packets came in a burst) loses their oldest sound, so that they are heard
/// soon after they speak. Thread-safe: callers' packets come on network threads, and the speakers
/// take the mix on a thread of their own.
/// </para>
/// </summary>
internal sealed class CallerMix
{
    /// <summary>How much of a caller's sound waits before they are heard: 40 ms.</summary>
    public const int Prebuffer = 48000 * 40 / 1000;

    /// <summary>The most of a caller's sound that waits: 200 ms.</summary>
    public const int MaxQueued = 48000 * 200 / 1000;

    private readonly object _lock = new();
    private readonly Dictionary<long, Queue> _callers = [];

    /// <summary>Whether no caller's sound is waiting.</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_lock)
            {
                return _callers.Values.All(queue => queue.Count == 0);
            }
        }
    }

    /// <summary>Adds sound from a caller, after what of theirs is waiting.</summary>
    public void Add(long caller, ReadOnlySpan<short> samples)
    {
        lock (_lock)
        {
            if (!_callers.TryGetValue(caller, out Queue? queue))
            {
                _callers[caller] = queue = new Queue();
            }

            queue.Add(samples);
        }
    }

    /// <summary>Drops every caller's sound that is waiting: when it cannot be played.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _callers.Clear();
        }
    }

    /// <summary>Drops what of a caller's sound is waiting, and the caller with it.</summary>
    public void Remove(long caller)
    {
        lock (_lock)
        {
            _callers.Remove(caller);
        }
    }

    /// <summary>Fills <paramref name="output"/> with the callers' sound added together (silence where there is none); returns how many callers it has sound of.</summary>
    public int Read(Span<short> output)
    {
        Span<int> sum = output.Length <= 4096 ? stackalloc int[output.Length] : new int[output.Length];
        sum.Clear();
        int heard = 0;
        lock (_lock)
        {
            foreach (Queue queue in _callers.Values)
            {
                if (queue.Take(sum))
                {
                    heard++;
                }
            }
        }

        for (int i = 0; i < output.Length; i++)
        {
            output[i] = (short)Math.Clamp(sum[i], short.MinValue, short.MaxValue);
        }

        return heard;
    }

    /// <summary>One caller's sound waiting to be played, oldest first, in a ring.</summary>
    private sealed class Queue
    {
        private readonly short[] _ring = new short[MaxQueued];
        private int _start;
        private bool _playing; // has had Prebuffer waiting since it last ran dry

        public int Count { get; private set; }

        public void Add(ReadOnlySpan<short> samples)
        {
            if (samples.Length > MaxQueued)
            {
                samples = samples[^MaxQueued..];
            }

            int over = Count + samples.Length - MaxQueued;
            if (over > 0)
            {
                _start = (_start + over) % MaxQueued;
                Count -= over;
            }

            int end = (_start + Count) % MaxQueued;
            int first = Math.Min(samples.Length, MaxQueued - end);
            samples[..first].CopyTo(_ring.AsSpan(end));
            samples[first..].CopyTo(_ring);
            Count += samples.Length;
            _playing |= Count >= Prebuffer;
        }

        /// <summary>Adds as much as is waiting, up to the sum's length, to it; false if this caller is not heard yet.</summary>
        public bool Take(Span<int> sum)
        {
            if (!_playing)
            {
                return false;
            }

            int count = Math.Min(Count, sum.Length);
            for (int i = 0; i < count; i++)
            {
                sum[i] += _ring[(_start + i) % MaxQueued];
            }

            _start = (_start + count) % MaxQueued;
            Count -= count;
            if (Count == 0)
            {
                _playing = false; // ran dry: wait for Prebuffer again
            }

            return true;
        }
    }
}
