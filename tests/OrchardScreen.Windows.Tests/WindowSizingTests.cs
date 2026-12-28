using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using OrchardScreen.Desktop.Display;

namespace OrchardScreen.Windows.Tests;

public class WindowSizingTests
{
    [Fact]
    public void OnlyOverlappedWindowsExposeResizeState()
    {
        AppWindowPresenter presenter = OverlappedPresenter.Create();
        var window = NativeWindow.Overlapped(presenter);
        Assert.NotNull(window);
        window.PreferredMinimumWidth = 520;
        Assert.Equal(520, NativeWindow.Overlapped(presenter)?.PreferredMinimumWidth);
        Assert.Null(NativeWindow.Overlapped(FullScreenPresenter.Create()));
    }

    [Fact]
    public unsafe void OnlyConstrainTheProposedRectangleWhileEnabled()
    {
        // A message-only HWND exercises the real subclass without displaying or moving a window.
        nint hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
        Assert.NotEqual(0, hwnd);
        try
        {
            Assert.False(NativeWindow.IsWindowArranged(hwnd));
            Assert.True(NativeWindow.MinimumSize(hwnd) is { Width: > 0, Height: > 0 });
            var proposal = new SizingRect(50, 100, 1346, 900);
            var rect = proposal;
            int settled = 0;
            using (var sizing = new WindowSizing(hwnd, () => settled++))
            {
                SendMessageW(hwnd, 0x0231, 0, 0);
                Assert.True(sizing.InSizeMove);
                SendMessageW(hwnd, 0x0214, 2, (nint)(&rect));
                Assert.Equal(proposal, rect);
                sizing.Frame = new(1920, 1080, 16, 56);
                Assert.Equal(1, SendMessageW(hwnd, 0x0214, 2, (nint)(&rect)));
                Assert.Equal(new SizingRect(50, 100, 1346, 876), rect);
                SendMessageW(hwnd, 0x0232, 0, 0);
                Assert.False(sizing.InSizeMove);
                Assert.Equal(1, settled);
                rect = proposal;
                sizing.Frame = null;
                SendMessageW(hwnd, 0x0214, 2, (nint)(&rect));
                Assert.Equal(proposal, rect);
                sizing.Frame = new(5120, 1440, 16, 56);
                SendMessageW(hwnd, 0x0214, 2, (nint)(&rect));
                Assert.Equal(new SizingRect(50, 100, 1346, 516), rect);
            }
            rect = proposal;
            SendMessageW(hwnd, 0x0214, 2, (nint)(&rect));
            Assert.Equal(proposal, rect);
        }
        finally { DestroyWindow(hwnd); }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] private static extern nint SendMessageW(nint hwnd, uint message, nuint wp, nint lp);
}
