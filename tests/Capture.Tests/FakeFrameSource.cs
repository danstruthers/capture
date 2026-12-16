using System.Runtime.InteropServices;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// A frame source with no screen or camera behind it: a grey picture whose first pixel counts the
/// captures, so every frame differs. A test decides whether it has a picture and whether it can be
/// captured right now, and can see how the pipeline drives it.
/// </summary>
internal unsafe class FakeFrameSource : IFrameSource
{
    private readonly object _lock = new();
    private readonly List<string> _activeChanges = [];
    private byte* _pixels;
    private int _captures;
    private volatile bool _available = true;
    private volatile bool _hasPicture = true;

    public FakeFrameSource(string id = "screen1", int width = TestFrames.Width, int height = TestFrames.Height, int number = 1, SourceKind kind = SourceKind.Screen)
    {
        Id = id;
        Number = number;
        Kind = kind;
        Width = width;
        Height = height;
        _pixels = (byte*)NativeMemory.Alloc((nuint)SizeInBytes);
        new Span<byte>(_pixels, SizeInBytes).Fill(0x80);
    }

    public string Id { get; }

    public int Number { get; }

    public SourceKind Kind { get; }

    public string Name => $"Fake {Id}";

    public int Width { get; }

    public int Height { get; }

    public IntPtr Pixels => (IntPtr)_pixels;

    public int SizeInBytes => Width * Height * 4;

    public string Method => "fake";

    public bool HasPicture
    {
        get => _hasPicture;
        set => _hasPicture = value;
    }

    /// <summary>A lasting problem, as a screen in HDR mode has.</summary>
    public string? Problem { get; set; }

    /// <summary>When false, <see cref="Capture"/> fails with "unavailable", as on the lock screen.</summary>
    public bool Available
    {
        get => _available;
        set => _available = value;
    }

    public int Captures => Volatile.Read(ref _captures);

    /// <summary>Every <see cref="SetActive"/> and <see cref="SetIdle"/> call, in order: "on", "off" or "idle".</summary>
    public IReadOnlyList<string> ActiveChanges
    {
        get
        {
            lock (_lock)
            {
                return [.. _activeChanges];
            }
        }
    }

    public bool IsDisposed { get; private set; }

    /// <summary>When set, <see cref="Capture"/> throws it, as a source that broke for good.</summary>
    public Exception? FailWith { get; set; }

    /// <summary>How long <see cref="Dispose"/> takes, as a stream whose encoder has pictures to finish on a busy PC takes to stop.</summary>
    public TimeSpan DisposeDelay { get; set; }

    /// <summary>When true the picture stands still: captures leave it as it is and say so, as a still screen's do.</summary>
    public bool Still { get; set; }

    /// <inheritdoc/>
    public bool Changed { get; private set; } = true;

    public bool Capture(out string? problem)
    {
        int count = Interlocked.Increment(ref _captures);
        if (FailWith is { } failure)
        {
            throw failure;
        }

        if (!_available)
        {
            problem = "unavailable";
            return false;
        }

        Changed = !Still;
        if (!Still)
        {
            *(int*)_pixels = count;
        }

        problem = null;
        return true;
    }

    public void SetActive(bool active)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        lock (_lock)
        {
            _activeChanges.Add(active ? "on" : "off");
        }
    }

    public void SetIdle()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        lock (_lock)
        {
            _activeChanges.Add("idle");
        }
    }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        Thread.Sleep(DisposeDelay);
        NativeMemory.Free(_pixels);
        _pixels = null;
    }
}
