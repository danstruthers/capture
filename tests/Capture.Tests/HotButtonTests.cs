using Capture.Appearance;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

public sealed class HotButtonTests
{
    [Fact]
    public void A_button_the_program_draws_is_hot_while_the_mouse_is_on_it()
    {
        HWND window = Create("STATIC", 0, HWND.NULL);
        try
        {
            HWND first = Create("BUTTON", BS.BS_OWNERDRAW | WS.WS_CHILD, window);
            HWND second = Create("BUTTON", BS.BS_OWNERDRAW | WS.WS_CHILD, window);
            HWND field = Create("EDIT", BS.BS_OWNERDRAW | WS.WS_CHILD, window); // an edit box's 0xB means something else
            var hot = new HotButton();
            Assert.False(hot.Is(HWND.NULL));

            hot.See(new MSG { hwnd = first, message = WM.WM_MOUSEMOVE });
            Assert.True(hot.Is(first));
            Assert.False(hot.Is(second));

            // Straight to the next one: the first's own "the mouse left" comes after, and changes nothing.
            hot.See(new MSG { hwnd = second, message = WM.WM_MOUSEMOVE });
            hot.See(new MSG { hwnd = first, message = WM.WM_MOUSELEAVE });
            Assert.False(hot.Is(first));
            Assert.True(hot.Is(second));
            hot.See(new MSG { hwnd = second, message = WM.WM_MOUSELEAVE });
            Assert.False(hot.Is(second));

            foreach (HWND other in new[] { window, field })
            {
                hot.See(new MSG { hwnd = first, message = WM.WM_MOUSEMOVE });
                hot.See(new MSG { hwnd = other, message = WM.WM_MOUSEMOVE });
                Assert.False(hot.Is(first));
                Assert.False(hot.Is(other));
            }
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    private static unsafe HWND Create(string kind, int style, HWND parent)
    {
        fixed (char* name = kind)
        {
            HWND window = CreateWindowExW(0, name, null, (uint)style, 0, 0, 40, 20, parent, HMENU.NULL, HINSTANCE.NULL, null);
            Assert.NotEqual(HWND.NULL, window);
            return window;
        }
    }
}
