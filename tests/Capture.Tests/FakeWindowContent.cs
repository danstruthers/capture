using System.Collections.Concurrent;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// Stand-in for a window's own picture (<see cref="IWindowContent"/>, --window-source window): a
/// test gives each window's pictures, and says which windows cannot be captured and why. It keeps
/// count of what it was asked. A test may change the refusals while the capture thread looks.
/// </summary>
internal sealed unsafe class FakeWindowContent : IWindowContent
{
    private readonly Dictionary<nint, TestPicture> _pictures = [];
    private readonly Dictionary<nint, int> _sent = [];   // the version of each window's picture last taken
    private readonly Dictionary<nint, int> _versions = [];
    private TestPicture? _taken;

    /// <inheritdoc/>
    public string Method => "a stand-in for the window's own picture";

    /// <summary>Why each window cannot be captured, by its handle; a test adds and removes them.</summary>
    public ConcurrentDictionary<nint, string> Refusals { get; } = new();

    /// <summary>The window captured now; 0 for none.</summary>
    public nint Following { get; private set; }

    /// <summary>How many times capturing a window was started.</summary>
    public int Starts { get; private set; }

    /// <summary>How many times capturing was stopped while a window was captured.</summary>
    public int Stops { get; private set; }

    /// <summary>How many pictures were drawn.</summary>
    public int Draws { get; private set; }

    /// <summary>Whether the next draw fails, as when the graphics card was reset.</summary>
    public bool FailDraw { get; set; }

    /// <inheritdoc/>
    public (int Width, int Height)? Size => _taken is { } picture ? (picture.Width, picture.Height) : null;

    /// <summary>A new picture of the window, which it sends from now on (until the next).</summary>
    public void Send(nint window, TestPicture picture)
    {
        _pictures[window] = picture;
        _versions[window] = _versions.GetValueOrDefault(window) + 1;
    }

    /// <summary>The same picture of the window sent again, as Windows 10 does whenever it composes the screen.</summary>
    public void SendAgain(nint window) => _versions[window] = _versions.GetValueOrDefault(window) + 1;

    /// <inheritdoc/>
    public string? Follow(nint window)
    {
        if (Refusals.TryGetValue(window, out string? why))
        {
            Stop();
            return why;
        }

        if (window != Following)
        {
            Stop();
            Following = window;
            Starts++;
        }

        return null;
    }

    /// <inheritdoc/>
    public bool Update()
    {
        if (Following == 0 || !_pictures.TryGetValue(Following, out TestPicture? picture) || _sent.GetValueOrDefault(Following) == _versions[Following])
        {
            return false;
        }

        _sent[Following] = _versions[Following];
        _taken = picture;
        return true;
    }

    /// <inheritdoc/>
    public bool Draw(byte* destination, int destinationStride, DesktopRect to)
    {
        if (FailDraw || _taken is not { } picture)
        {
            return false;
        }

        Draws++;
        fixed (byte* source = picture.Bytes)
        {
            PictureScaler.Scale(source, picture.Width * 4, picture.Width, picture.Height, new DesktopRect(0, 0, picture.Width, picture.Height), destination, destinationStride, to);
        }

        return true;
    }

    /// <inheritdoc/>
    public void Stop()
    {
        if (Following != 0)
        {
            Stops++;
            _sent.Remove(Following); // a capture started again sends the window's picture again
        }

        Following = 0;
        _taken = null;
    }

    public void Dispose() => Stop();
}
