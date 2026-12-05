using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// One screen's desktop duplication (<see cref="ScreenOutput"/>) with a stand-in for it: when it is
/// tried, given up, lost and got back. Times are given, so nothing waits.
/// </summary>
public sealed class ScreenOutputTests
{
    private static readonly DisplayInfo Screen = new(0, @"\\.\DISPLAY1", 0, 0, 640, 360, true);

    [Fact]
    public void A_duplicated_screen_is_read_when_its_image_is_ready()
    {
        var duplications = new Duplications();
        using var output = new ScreenOutput(Screen, 100, 20, useDuplication: true, duplications.Create);
        output.Start(At(0), required: false);
        Assert.True(output.IsDuplicated);

        duplications.Last!.Status = DuplicationStatus.NotReady;
        Assert.False(output.Update(At(0.1)));
        Assert.False(output.Read(IntPtr.Zero, 4000, At(0.1)));

        duplications.Last.Status = DuplicationStatus.Ready;
        Assert.True(output.Update(At(0.2)));
        Assert.True(output.ImageChanged);
        Assert.True(output.Read(IntPtr.Zero, 4000, At(0.2)));
        Assert.Equal(20 * 4000 + 100 * 4, duplications.Last.ReadAt); // where the screen goes in the bitmap
        Assert.Equal(new DesktopRect(0, 0, 640, 360), duplications.Last.ReadPart); // all of it
    }

    [Fact]
    public void Part_of_a_screen_is_read_into_where_that_part_goes()
    {
        // A region that begins 100 pixels into the screen from the left and 50 from the top.
        var duplications = new Duplications();
        using var output = new ScreenOutput(Screen, -100, -50, useDuplication: true, duplications.Create);
        output.Start(At(0), required: false);
        Assert.True(output.Update(At(0.1)));

        Assert.True(output.Read(IntPtr.Zero, 4000, At(0.1), new DesktopRect(100, 50, 200, 100)));

        Assert.Equal(0, duplications.Last!.ReadAt); // the part's top-left pixel is the region's first
        Assert.Equal(new DesktopRect(100, 50, 200, 100), duplications.Last.ReadPart);
    }

    [Fact]
    public void Duplication_that_cannot_be_set_up_is_tried_again_later_and_more_rarely_each_time()
    {
        var duplications = new Duplications { Failures = 2 };
        using var output = new ScreenOutput(Screen, 0, 0, useDuplication: true, duplications.Create);
        output.Start(At(0), required: false);
        Assert.False(output.IsDuplicated);

        Assert.False(output.Update(At(0.5)));  // not yet: the first retry is after a second
        Assert.Equal(1, duplications.Attempts);
        Assert.False(output.Update(At(1.1)));  // fails again; the next is two seconds later
        Assert.Equal(2, duplications.Attempts);
        Assert.False(output.Update(At(2.5)));
        Assert.Equal(2, duplications.Attempts);
        Assert.True(output.Update(At(3.2)));
        Assert.Equal(3, duplications.Attempts);
    }

    [Fact]
    public void Duplication_that_cannot_work_until_the_screens_are_set_up_again_is_not_tried_again()
    {
        var duplications = new Duplications { Failures = 1, Lasting = true };
        using var output = new ScreenOutput(Screen, 0, 0, useDuplication: true, duplications.Create);
        output.Start(At(0), required: false);

        Assert.False(output.Update(At(120)));
        Assert.Equal(1, duplications.Attempts);
    }

    [Fact]
    public void Duplication_that_is_lost_is_let_go_and_got_back_a_second_later()
    {
        var duplications = new Duplications();
        using var output = new ScreenOutput(Screen, 0, 0, useDuplication: true, duplications.Create);
        output.Start(At(0), required: false);
        StandInDuplication first = duplications.Last!;

        first.Status = DuplicationStatus.Lost;
        Assert.False(output.Update(At(10)));
        Assert.True(first.Disposed);

        Assert.False(output.Update(At(10.5)));
        Assert.Equal(1, duplications.Attempts);
        Assert.True(output.Update(At(11.1)));
        Assert.Equal(2, duplications.Attempts);

        // An image that cannot be read counts as lost too.
        StandInDuplication second = duplications.Last!;
        second.ReadFails = true;
        Assert.True(output.Update(At(12)));
        Assert.False(output.Read(IntPtr.Zero, 4000, At(12)));
        Assert.True(second.Disposed);
        Assert.False(output.Ready);
    }

    [Fact]
    public void With_duplication_required_a_screen_without_it_is_refused_and_with_GDI_it_is_never_tried()
    {
        var duplications = new Duplications { Failures = 1 };
        using (var required = new ScreenOutput(Screen, 0, 0, useDuplication: true, duplications.Create))
        {
            Assert.Contains("not available for screen 1", Assert.Throws<InvalidOperationException>(() => required.Start(At(0), required: true)).Message);
        }

        var none = new Duplications();
        using var gdi = new ScreenOutput(Screen, 0, 0, useDuplication: false, none.Create);
        gdi.Start(At(0), required: false);
        Assert.False(gdi.Update(At(5)));
        Assert.False(gdi.IsDuplicated);
        Assert.Equal(0, none.Attempts);
    }

    [Fact]
    public void A_screen_in_HDR_mode_whose_picture_cannot_be_converted_says_so_until_duplication_is_lost()
    {
        var duplications = new Duplications { HdrProblem = "no Direct3D 11" };
        using var output = new ScreenOutput(Screen, 0, 0, useDuplication: true, duplications.Create);
        output.Start(At(0), required: false);
        Assert.Equal("no Direct3D 11", output.HdrProblem);

        duplications.Last!.Status = DuplicationStatus.Lost;
        output.Update(At(1));
        Assert.Null(output.HdrProblem); // GDI shows the screen as Windows draws it for SDR
    }

    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>Makes stand-in duplications, failing the first <see cref="Failures"/> times.</summary>
    private sealed class Duplications
    {
        public int Failures { get; init; }

        public bool Lasting { get; init; }

        public string? HdrProblem { get; init; }

        public int Attempts { get; private set; }

        public StandInDuplication? Last { get; private set; }

        public IScreenDuplication? Create(DisplayInfo display, out string reason, out bool lasting)
        {
            Attempts++;
            lasting = Lasting;
            if (Attempts <= Failures)
            {
                reason = "the desktop is switching";
                return null;
            }

            reason = string.Empty;
            return Last = new StandInDuplication { HdrProblem = HdrProblem };
        }
    }

    private sealed class StandInDuplication : IScreenDuplication
    {
        public DuplicationStatus Status { get; set; } = DuplicationStatus.Ready;

        public bool ReadFails { get; set; }

        public bool Disposed { get; private set; }

        /// <summary>Where the last read wrote to.</summary>
        public long ReadAt { get; private set; } = -1;

        public bool ImageChanged => true;

        public bool ConvertsHdr => false;

        public string? HdrProblem { get; init; }

        public double SdrWhiteLevel => 80;

        public DuplicationStatus Update() => Status;

        /// <summary>The part of the screen the last read asked for.</summary>
        public DesktopRect ReadPart { get; private set; }

        public bool Read(IntPtr destination, int destinationStride, DesktopRect part)
        {
            ReadAt = destination;
            ReadPart = part;
            return !ReadFails;
        }

        public void Dispose() => Disposed = true;
    }
}
