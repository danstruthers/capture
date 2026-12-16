using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// How a camera is opened, read, and opened again (<see cref="CameraCapturer"/>), with a stand-in
/// for each opening of it (<see cref="FakeCameraReader"/>): no camera, and no Media Foundation.
/// </summary>
public sealed unsafe class CameraCapturerTests
{
    private static readonly CameraDevice Device = new("camera-id", "Test Camera", 1);
    private static readonly CameraMode Mode = new(Guid.Empty, 160, 120, 30);
    private static readonly CameraTimings Quick = new(Retry: TimeSpan.FromMilliseconds(100), Stall: TimeSpan.FromMilliseconds(300));

    [Fact]
    public void A_camera_is_open_only_while_pictures_are_wanted_and_has_no_picture_until_one_arrives()
    {
        var camera = new FakeCamera();
        using CameraCapturer capturer = New(camera);
        Assert.Empty(camera.Openings); // its modes were known: not even opened to list them

        Thread.Sleep(100);
        Assert.False(capturer.HasPicture);
        capturer.SetActive(true);
        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture");
        Assert.Equal(camera.Level, ((byte*)capturer.Pixels)[0]);
        Assert.Equal((Mode, 160, 120), Assert.Single(camera.Openings).Started);

        capturer.SetActive(false);
        Assert.True(SpinWait.SpinUntil(() => camera.Openings[0].Disposed, TestTimeouts.Patience), "the camera was not closed");
        Assert.False(capturer.HasPicture);

        // Opened afresh: the picture from before does not count as live.
        camera.Level = 0;
        capturer.SetActive(true);
        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture after opening it again");
        Assert.Equal(2, camera.Openings.Count);
        Assert.Equal(0, ((byte*)capturer.Pixels)[0]);
    }

    [Fact]
    public void An_idle_camera_wanted_again_soon_is_not_opened_again_and_what_it_saw_meanwhile_is_not_used()
    {
        var camera = new FakeCamera();
        using CameraCapturer capturer = New(camera, keepOpen: TimeSpan.FromSeconds(30));
        capturer.SetActive(true);
        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture");

        // Nobody wants its pictures for a moment (a viewer moving it to a window of its own): it
        // stays open, but what it sees meanwhile is not taken.
        capturer.SetIdle();
        Assert.False(capturer.HasPicture);
        camera.Level = 0x11;
        Thread.Sleep(200);
        Assert.False(camera.Openings[0].Disposed, "the camera was closed at once");
        Assert.True(capturer.Capture(out _));
        Assert.False(capturer.Changed, "a picture it took while idle was given");
        Assert.False(capturer.HasPicture);

        // Wanted again: the same opening, with what it sees from now on.
        camera.Level = 0x22;
        capturer.SetActive(true);
        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture after being wanted again");
        Assert.Equal(0x22, ((byte*)capturer.Pixels)[0]);
        Assert.Single(camera.Openings);
        Assert.False(camera.Openings[0].Disposed);
    }

    [Fact]
    public void An_idle_camera_nobody_wants_again_is_closed_once_its_time_is_up()
    {
        var camera = new FakeCamera();
        using CameraCapturer capturer = New(camera, keepOpen: TimeSpan.FromMilliseconds(300));
        capturer.SetActive(true);
        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture");

        capturer.SetIdle();
        Thread.Sleep(100);
        Assert.False(camera.Openings[0].Disposed, "the camera was closed before its time was up");
        Assert.True(SpinWait.SpinUntil(() => camera.Openings[0].Disposed, TestTimeouts.Patience), "the camera was not closed");

        capturer.SetActive(true);
        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture after opening it again");
        Assert.Equal(2, camera.Openings.Count);
    }

    [Fact]
    public void A_camera_switched_off_while_idle_is_closed_at_once()
    {
        // A stream paused while nobody watches it: the camera's light goes off now, not later.
        var camera = new FakeCamera();
        using CameraCapturer capturer = New(camera, keepOpen: TimeSpan.FromSeconds(30));
        capturer.SetActive(true);
        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture");

        capturer.SetIdle();
        Thread.Sleep(100);
        Assert.False(camera.Openings[0].Disposed, "the camera was closed at once");
        capturer.SetActive(false);
        Assert.True(SpinWait.SpinUntil(() => camera.Openings[0].Disposed, TestTimeouts.Patience), "the camera was not closed");
    }

    [Fact]
    public void A_closed_camera_is_not_opened_by_going_idle()
    {
        var camera = new FakeCamera();
        using CameraCapturer capturer = New(camera, keepOpen: TimeSpan.FromSeconds(30));
        capturer.SetIdle();
        Thread.Sleep(200);
        Assert.Empty(camera.Openings);
    }

    [Fact]
    public void A_camera_that_cannot_be_opened_says_why_and_is_tried_again()
    {
        var camera = new FakeCamera { FailedOpenings = 2 };
        using CameraCapturer capturer = New(camera);
        capturer.SetActive(true);

        string? problem = null;
        Assert.True(Eventually(capturer, () => capturer.Capture(out problem) is false && problem is not null), "no problem was given");
        Assert.Contains("cannot be opened", problem);

        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture once it could be opened");
        Assert.Equal(3, camera.Attempts);
        Assert.Null(capturer.Problem);
    }

    [Fact]
    public void A_camera_that_stops_delivering_without_saying_so_is_opened_again()
    {
        var camera = new FakeCamera { StalledOpenings = 1 };
        using CameraCapturer capturer = New(camera);
        capturer.SetActive(true);

        string? problem = null;
        Assert.True(Eventually(capturer, () => capturer.Capture(out problem) is false), "the stall was not noticed");
        Assert.Contains("stopped delivering", problem);
        Assert.True(camera.Openings[0].Aborted, "the read it was stuck in was not aborted");

        Assert.True(Eventually(capturer, () => capturer.HasPicture), "no picture once it was opened again");
        Assert.Equal(2, camera.Openings.Count);
    }

    private static CameraCapturer New(FakeCamera camera, TimeSpan keepOpen = default) =>
        new(Device, 30, modes: [Mode], open: camera.Open, timings: Quick with { KeepOpen = keepOpen });

    /// <summary>Calls Capture as the pipeline would, every few milliseconds, until <paramref name="condition"/> holds.</summary>
    private static bool Eventually(CameraCapturer capturer, Func<bool> condition) =>
        SpinWait.SpinUntil(
            () =>
            {
                capturer.Capture(out _);
                Thread.Sleep(5);
                return condition();
            },
            TestTimeouts.Patience);

    /// <summary>A camera that exists only here: how its openings go, and each of them.</summary>
    private sealed class FakeCamera
    {
        private readonly List<FakeCameraReader> _openings = [];
        private int _attempts;

        /// <summary>The value of every byte of its pictures.</summary>
        public byte Level { get; set; } = 0x55; // read by the reader thread, set by the test

        /// <summary>How many times opening it fails before it works.</summary>
        public int FailedOpenings { get; set; }

        /// <summary>How many of its openings deliver nothing, until they are aborted.</summary>
        public int StalledOpenings { get; set; }

        public int Attempts => Volatile.Read(ref _attempts);

        /// <summary>Its openings so far, in order.</summary>
        public IReadOnlyList<FakeCameraReader> Openings
        {
            get
            {
                lock (_openings)
                {
                    return [.. _openings];
                }
            }
        }

        public ICameraReader Open(CameraDevice device)
        {
            if (Interlocked.Increment(ref _attempts) <= FailedOpenings)
            {
                throw new InvalidOperationException("Another program is using it.");
            }

            lock (_openings)
            {
                var reader = new FakeCameraReader(this, stalls: _openings.Count < StalledOpenings);
                _openings.Add(reader);
                return reader;
            }
        }
    }

    /// <summary>One opening of a <see cref="FakeCamera"/>.</summary>
    private sealed class FakeCameraReader(FakeCamera camera, bool stalls) : ICameraReader
    {
        private readonly ManualResetEventSlim _aborted = new(false);
        private volatile bool _disposed;

        public (CameraMode Mode, int Width, int Height) Started { get; private set; }

        public bool Aborted => _aborted.IsSet;

        public bool Disposed => _disposed;

        public IReadOnlyList<CameraMode> ListModes() => [Mode];

        public void Start(CameraMode mode, int width, int height) => Started = (mode, width, height);

        public bool Read(Action<CameraPicture> store)
        {
            if (stalls)
            {
                _aborted.Wait();
                throw new InvalidOperationException("The source was shut down.");
            }

            Thread.Sleep(10);
            (int width, int height) = (Started.Width, Started.Height);
            byte level = camera.Level;
            store(destination => new Span<byte>(destination, width * height * 4).Fill(level));
            return true;
        }

        public void Abort() => _aborted.Set();

        public void Dispose()
        {
            _disposed = true;
            _aborted.Set();
        }
    }
}
