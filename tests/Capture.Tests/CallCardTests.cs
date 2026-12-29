using Capture.Phone;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>Where the card for a call that rings goes (<see cref="CallCard"/>, R37). What it says and does is in <see cref="PhoneWindowTests"/>.</summary>
public sealed class CallCardTests
{
    [Theory]
    [InlineData(0, 0, 1920, 1040, 1524, 844)]
    [InlineData(-2560, 200, 0, 1600, -396, 1404)] // a screen left of the main one
    [InlineData(0, 0, 300, 150, 0, 0)] // too small a screen: its top left corner, where the caller's name is, is in sight
    public void It_is_at_the_bottom_right_of_the_screen_clear_of_the_taskbar(int left, int top, int right, int bottom, int x, int y)
    {
        var work = new RECT { left = left, top = top, right = right, bottom = bottom };
        Assert.Equal((x, y), CallCard.Place(work, width: 380, height: 180, margin: 16));
    }
}
