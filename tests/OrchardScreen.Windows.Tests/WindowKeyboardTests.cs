using System.Runtime.InteropServices;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Windows.Input;

namespace OrchardScreen.Windows.Tests;

public class WindowKeyboardTests
{
    [Fact]
    public void ClickReclaimsKeyboardIfFocusReturnedBeforeTheWindowWasForeground()
    {
        // A message-only window can never install a foreground keyboard hook.
        nint hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
        Assert.NotEqual(0, hwnd);
        try
        {
            using var keyboard = new WindowKeyboard(hwnd, (_, _) => Assert.Fail("Unexpected input"), _ => { }, () => { });
            Assert.False(keyboard.IsForeground);
            keyboard.Focus(true);

            // The next pointer press sees the foreground window, but XAML focus hasn't changed again.
            var pointer = new PointerState();
            var action = pointer.Route(PointerChange.Pressed, 1, PointerButtons.Left, inside: true, foreground: true,
                inControl: keyboard.InControl(viewFocused: true, released: false));
            Assert.Equal(PointerAction.Focus, action);
        }
        finally { DestroyWindow(hwnd); }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
}
