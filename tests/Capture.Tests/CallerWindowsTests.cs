using System.Collections.Concurrent;
using Capture.Appearance;
using Capture.TalkBack;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>
/// The windows that show callers' cameras at this PC (<see cref="CallerWindows"/>): one for each
/// caller, named for them; closed when the person at the PC closes it (which is told), or when the
/// caller stops; and with Mute in its window menu. The windows here are never shown.
/// </summary>
public sealed unsafe class CallerWindowsTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly BlockingCollection<long> _closed = [];
    private readonly BlockingCollection<(long Caller, bool Muted)> _mutes = [];
    private readonly ConcurrentDictionary<long, bool> _muted = new();
    private readonly CallerWindows _windows;

    public CallerWindowsTests()
    {
        _windows = new CallerWindows(_closed.Add, (caller, muted) => _mutes.Add((caller, muted)), caller => _muted.GetValueOrDefault(caller), visible: false);
    }

    public void Dispose() => _windows.Dispose();

    [Fact]
    public void Each_caller_gets_a_window_named_for_them_shaped_like_their_picture_until_it_is_closed()
    {
        _windows.Show(1, "Ada Admin", Picture(640, 360));
        _windows.Show(2, "Front desk (400001)", Picture(320, 240));
        HWND ada = WaitForWindow(1);
        HWND frontDesk = WaitForWindow(2);
        Assert.NotEqual(ada, frontDesk);
        Assert.Equal("Ada Admin", Title(ada));
        Assert.Equal("Front desk (400001)", Title(frontDesk));

        RECT client;
        GetClientRect(ada, &client);
        Assert.Equal(640.0 / 360, (double)client.right / client.bottom, 1);

        // Left out of every screen capture, this one's included: what callers send is never recorded or sent on.
        uint affinity;
        Assert.True(GetWindowDisplayAffinity(ada, &affinity));
        Assert.Equal((uint)WDA_EXCLUDEFROMCAPTURE, affinity);

        // A new name (the people file changed, say) shows on the window it has.
        _windows.Show(1, "Ada", Picture(640, 360));
        Assert.True(SpinWait.SpinUntil(() => Title(ada) == "Ada", Timeout));

        _windows.Close(1);
        Assert.True(SpinWait.SpinUntil(() => !IsWindow(ada), Timeout));
        Assert.Null(_windows.WindowOf(1));
        Assert.True(IsWindow(frontDesk));
        Assert.Empty(_closed); // closed for it, not by the person at this PC
    }

    [Fact]
    public void A_window_the_person_at_this_pc_closes_is_gone_and_they_are_told()
    {
        _windows.Show(5, "Bob", Picture(64, 48));
        HWND bob = WaitForWindow(5);

        PostMessageW(bob, WM.WM_CLOSE, 0, 0);
        Assert.True(_closed.TryTake(out long closed, Timeout));
        Assert.Equal(5L, closed);
        Assert.True(SpinWait.SpinUntil(() => !IsWindow(bob), Timeout));
        Assert.Null(_windows.WindowOf(5));

        // Their next picture, if it is shown, opens a window again.
        _windows.Show(5, "Bob", Picture(64, 48));
        Assert.NotEqual(bob, WaitForWindow(5));
    }

    [Fact]
    public void The_window_menu_mutes_a_caller_and_unmutes_one_who_is_muted()
    {
        _windows.Show(3, "Ada Admin", Picture(64, 48));
        HWND ada = WaitForWindow(3);

        PostMessageW(ada, WM.WM_SYSCOMMAND, CallerWindows.MuteCommand, 0);
        Assert.True(_mutes.TryTake(out (long, bool) mute, Timeout));
        Assert.Equal((3L, true), mute);

        _muted[3] = true;
        PostMessageW(ada, WM.WM_SYSCOMMAND, CallerWindows.MuteCommand, 0);
        Assert.True(_mutes.TryTake(out mute, Timeout));
        Assert.Equal((3L, false), mute);
    }

    [Fact]
    public void A_notice_that_callers_are_recorded_is_drawn_across_the_bottom_of_their_picture()
    {
        const int width = 320, height = 240;
        uint band = (uint)Look.Light.End.ToArgb() & 0xFFFFFF; // as Decline's: a warning
        DecodedPicture green = Picture(width, height, blue: 0, green: 0xC0, red: 0);

        uint[] plain = Draw(width, height, green, notice: null);
        uint[] noticed = Draw(width, height, green, "Callers' sound is being recorded: Speakers is recorded.");

        Assert.All(plain, pixel => Assert.True(IsGreen(pixel), $"{pixel:X6} is not the picture"));

        // The picture above it is as it was; the band along the bottom is the notice's colour,
        // edged with it, and has the words in white.
        Assert.True(IsGreen(noticed[(10 * width) + 10]));
        Assert.All(noticed[((height - 2) * width)..((height - 1) * width)], pixel => Assert.Equal(band, pixel & 0xFFFFFF));
        int rows = Enumerable.Range(0, height).Reverse().TakeWhile(row => (noticed[(row * width) + 1] & 0xFFFFFF) == band).Count();
        Assert.InRange(rows, 12, height / 2);
        int light = noticed[((height - rows) * width)..].Count(pixel => (pixel & 0xFF) > 0xC0 && ((pixel >> 8) & 0xFF) > 0xC0 && ((pixel >> 16) & 0xFF) > 0xC0);
        Assert.True(light > 50, $"no words in the band ({light} light pixels)");
    }

    /// <summary>What <see cref="CallerWindows.Draw"/> paints in a window of this size, as 0xAARRGGBB pixels, top row first.</summary>
    private static uint[] Draw(int width, int height, DecodedPicture picture, string? notice)
    {
        HDC dc = CreateCompatibleDC(HDC.NULL);
        var info = new BITMAPINFO();
        info.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = width;
        info.bmiHeader.biHeight = -height;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = BI.BI_RGB;
        void* bits = null;
        HBITMAP bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &bits, HANDLE.NULL, 0);
        HGDIOBJ previous = SelectObject(dc, bitmap);
        try
        {
            CallerWindows.Draw(dc, new RECT { right = width, bottom = height }, picture, notice, Look.Light);
            GdiFlush();
            return new ReadOnlySpan<uint>(bits, width * height).ToArray();
        }
        finally
        {
            SelectObject(dc, previous);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    private static bool IsGreen(uint pixel) => ((pixel >> 8) & 0xFF) > 0xA0 && (pixel & 0xFF) < 0x30 && ((pixel >> 16) & 0xFF) < 0x30;

    private HWND WaitForWindow(long caller)
    {
        HWND window = HWND.NULL;
        Assert.True(SpinWait.SpinUntil(() => (window = _windows.WindowOf(caller) ?? HWND.NULL) != HWND.NULL, Timeout), $"no window for caller {caller}");
        return window;
    }

    private static string Title(HWND window)
    {
        char* text = stackalloc char[256];
        int length = GetWindowTextW(window, text, 256);
        return new string(text, 0, length);
    }

    private static DecodedPicture Picture(int width, int height) => new(width, height, new byte[width * height * 4]);

    private static DecodedPicture Picture(int width, int height, byte blue, byte green, byte red)
    {
        byte[] bgra = new byte[width * height * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = (blue, green, red, 255);
        }

        return new DecodedPicture(width, height, bgra);
    }
}
