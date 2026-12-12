using System;
using System.Runtime.InteropServices;

namespace WinUIMusicPlayer.Helper;

/// <summary>Keeps the UI frame clock running while the pointer is down but has not started dragging.</summary>
internal sealed class WindowCaptionDrag
{
    internal const uint NonClientLeftButtonDown = 0x00A1;
    private const int Caption = 2; // HTCAPTION
    private const uint MouseMove = 0x0200;
    private const uint LeftButtonUp = 0x0202;
    private const uint CaptureChanged = 0x0215;
    private const uint CancelMode = 0x001F;
    private const uint KeyDown = 0x0100;
    private const int Escape = 0x1B;
    private const int LeftButton = 1;
    private const int DragWidth = 68; // SM_CXDRAG
    private const int DragHeight = 69; // SM_CYDRAG

    private bool _pending;
    private nint _origin;
    private int _width;
    private int _height;

    internal bool TryHandle(nint hwnd, uint message, nint wParam, nint lParam, nint previous, bool hdrActive)
    {
        if (!_pending)
        {
            // DefWindowProc waits synchronously for drag detection before WM_ENTERSIZEMOVE.
            // Only defer mouse caption moves. Leave keyboard moves, resizing and double-clicks alone.
            if (!hdrActive || message != NonClientLeftButtonDown || wParam != Caption ||
                GetKeyState(LeftButton) >= 0 || GetCapture() != 0) return false;

            uint dpi = GetDpiForWindow(hwnd);
            _width = Math.Max(1, GetSystemMetricsForDpi(DragWidth, dpi));
            _height = Math.Max(1, GetSystemMetricsForDpi(DragHeight, dpi));
            _origin = lParam;
            SetCapture(hwnd);
            _pending = GetCapture() == hwnd;
            return _pending;
        }

        if (message == CaptureChanged)
        {
            _pending = false;
            return false;
        }
        if (message == LeftButtonUp || message == CancelMode || (message == KeyDown && wParam == Escape))
        {
            EndCapture(hwnd);
            return message == LeftButtonUp;
        }
        if (message != MouseMove) return false;
        if ((wParam & LeftButton) == 0 || GetCapture() != hwnd)
        {
            EndCapture(hwnd);
            return false;
        }

        // WM_MOUSEMOVE is client-relative. WM_NCLBUTTONDOWN uses signed screen coordinates.
        var point = new WindowHelper.POINT { X = (short)lParam, Y = (short)(lParam >> 16) };
        if (WindowHelper.ClientToScreen(hwnd, ref point) &&
            Math.Abs(point.X - (short)_origin) < _width && Math.Abs(point.Y - (short)(_origin >> 16)) < _height)
            return true;

        nint origin = _origin;
        EndCapture(hwnd);
        // Preserve the original grab point and the system's snap, restore and multi-monitor handling.
        WindowHelper.CallWindowProc(previous, hwnd, NonClientLeftButtonDown, Caption, origin);
        return true;
    }

    private void EndCapture(nint hwnd)
    {
        _pending = false;
        if (GetCapture() == hwnd) ReleaseCapture();
    }

    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
