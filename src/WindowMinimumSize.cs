using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Sheet_Music_App
{
    /// <summary>
    /// Keeps a window from being made smaller than <see cref="Width"/> by <see cref="Height"/>, in effective pixels (as
    /// XAML measures them), so it's the same size on any display scale. Windows asks a window how small it may go
    /// (WM_GETMINMAXINFO) whenever it's resized, by dragging or otherwise; this answers, for the display it's on.
    /// (OverlappedPresenter.PreferredMinimumWidth doesn't say whether it scales with the display, so this doesn't rely on it.)
    /// </summary>
    internal static class WindowMinimumSize
    {
        /// <summary>The smallest any of the app's windows can be made: the whole window, title bar included.</summary>
        public const int Width = 600, Height = 300;

        private const uint WM_GETMINMAXINFO = 0x0024;
        private const uint WM_NCDESTROY = 0x0082;
        private static readonly nuint SubclassId = 1;

        // Kept, so it isn't collected while Windows can still call it.
        private static readonly SubclassProc Proc = WindowProc;

        public static void Apply(Window window) =>
            SetWindowSubclass(WindowNative.GetWindowHandle(window), Proc, SubclassId, 0);

        private static nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
        {
            if (message == WM_GETMINMAXINFO)
            {
                // WinUI's own answer first, then raise its minimum to ours, in the display's pixels.
                var result = DefSubclassProc(hwnd, message, wParam, lParam);
                var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                double scale = GetDpiForWindow(hwnd) / 96.0;
                info.ptMinTrackSize.X = Math.Max(info.ptMinTrackSize.X, (int)Math.Ceiling(Width * scale));
                info.ptMinTrackSize.Y = Math.Max(info.ptMinTrackSize.Y, (int)Math.Ceiling(Height * scale));
                Marshal.StructureToPtr(info, lParam, false);
                return result;
            }
            if (message == WM_NCDESTROY)
            {
                RemoveWindowSubclass(hwnd, Proc, SubclassId);
            }
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
        }

        private delegate nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data);

        [DllImport("comctl32.dll")]
        private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);

        [DllImport("comctl32.dll")]
        private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);

        [DllImport("comctl32.dll")]
        private static extern nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(nint hwnd);
    }
}
