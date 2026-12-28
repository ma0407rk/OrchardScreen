using System.ComponentModel;
using System.Runtime.InteropServices;
using OrchardScreen.Desktop.Display;

namespace OrchardScreen.Windows;

// Keep the native callback independent of XAML. Layout can lag the outer window by a frame during a drag.
internal sealed class WindowSizing : IDisposable
{
    private readonly nint window;
    private readonly SubclassProc proc;
    private readonly Action refresh;

    internal AspectFrame? Frame { get; set; }
    internal bool InSizeMove { get; private set; }

    public WindowSizing(nint window, Action refresh)
    {
        this.window = window;
        this.refresh = refresh;
        proc = WindowProc;
        if (!SetWindowSubclass(window, proc, 1, 0)) throw new Win32Exception();
    }

    public void Dispose() => RemoveWindowSubclass(window, proc, 1);

    private unsafe nint WindowProc(nint hwnd, uint message, nuint wp, nint lp, nuint id, nuint data)
    {
        switch (message)
        {
            case 0x0231: // WM_ENTERSIZEMOVE
                InSizeMove = true;
                break;
            case 0x0214 when wp is >= 1 and <= 8 && lp != 0 && Frame is { } frame: // WM_SIZING
                ref var rect = ref *(SizingRect*)lp;
                rect = frame.Resize(rect, (SizingEdge)wp);
                return 1;
            case 0x0232: // WM_EXITSIZEMOVE
                InSizeMove = false;
                refresh();
                break;
            case 0x02E0: // WM_DPICHANGED: remeasure even if still dragging across monitors.
                refresh();
                break;
        }
        return DefSubclassProc(hwnd, message, wp, lp);
    }

    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wp, nint lp);
}
