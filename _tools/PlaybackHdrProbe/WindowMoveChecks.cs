using System.Diagnostics;
using System.Runtime.InteropServices;
using AnimatedWin2dControls.Controls;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinUIMusicPlayer.Helper;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMoveMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")] private static extern bool GetKeyboardState([Out] byte[] keys);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();

    private static async Task CheckWindowMoveAsync(Window window)
    {
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var appWindow = window.AppWindow;
        appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        ((OverlappedPresenter)appWindow.Presenter).SetBorderAndTitleBar(true, false);
        appWindow.MoveAndResize(new(-10000, -10000, 900, 600));
        using var scene = new NowPlayingCanvas
        {
            BackgroundShaderIndex = 1, IsDark = true,
            SpectrumSource = new MemoryProbeSpectrumSource(),
            SpectrumOptions = new() { Enabled = true, Glow = true }
        };
        window.Content = scene;
        appWindow.Show(false);
        await WaitUntilAsync(() => scene.IsLoaded && scene.ActualWidth > 0, "playback host");
        appWindow.TitleBar.SetDragRectangles([new(0, 0, 900, 40)]);
        int frames = 0, moveCommands = 0;
        scene.HdrFramePresented += () => frames++;
        scene.SetHdrPresentation(310, 1500, true, displayId: 0, frameReady: true);
        await WaitUntilAsync(() => frames > 15, "HDR scene");

        var drag = new WindowCaptionDrag();
        nint previous = WindowHelper.GetWindowLongPtr(hwnd, WindowHelper.GWLP_WNDPROC);
        WindowHelper.WndProcDelegate hook = (handle, msg, w, l) =>
        {
            // Verify the system command without starting an interactive move in the test process.
            if (msg == 0x0112 && (w & 0xFFF0) == 0xF010)
            {
                moveCommands++;
                return 0;
            }
            if (drag.TryHandle(handle, msg, w, l, previous, scene.IsHdrFramePresented)) return 0;
            return WindowHelper.CallWindowProc(previous, handle, msg, w, l);
        };
        WindowHelper.SetWindowLongPtr(hwnd, WindowHelper.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(hook));
        try
        {
            // Set only this test thread's logical left-button state during synchronous dispatch.
            // No global mouse input or cursor repositioning.
            static nint Pack(int x, int y) => (ushort)x | (y << 16);
            var screen = new WindowHelper.POINT { X = 100, Y = 20 };
            WindowHelper.ClientToScreen(hwnd, ref screen);
            nint origin = Pack(screen.X, screen.Y);
            var saved = new byte[256];
            var held = new byte[256];
            void Press()
            {
                // Synchronize this thread's pending input state before overriding the test key.
                _ = GetKeyState(1);
                if (!GetKeyboardState(saved)) throw new InvalidOperationException("GetKeyboardState failed.");
                saved.CopyTo(held, 0);
                held[1] |= 128;
                if (!SetKeyboardState(held)) throw new InvalidOperationException("SetKeyboardState failed.");
                try
                {
                    if (GetKeyState(1) >= 0) throw new InvalidOperationException("Synthetic press unavailable.");
                    SendMoveMessage(hwnd, 0xA1, 2, origin);
                }
                finally { SetKeyboardState(saved); }
                if (GetCapture() != hwnd) throw new InvalidOperationException("No caption capture.");
            }

            foreach (uint end in new uint[] { 0x202, 0x1F, 0x100 })
            {
                var start = Stopwatch.GetTimestamp();
                int before = frames;
                Press();
                SendMoveMessage(hwnd, 0x200, 1, Pack(101, 20));
                await Task.Delay(240);
                SendMoveMessage(hwnd, end, end == 0x100 ? 27 : 0, 0);
                Console.WriteLine($"hold {end:X} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {frames - before} HDR frames");
                if (GetCapture() == hwnd || moveCommands != 0 || frames - before < 3 ||
                    Stopwatch.GetElapsedTime(start) > TimeSpan.FromMilliseconds(600))
                    throw new InvalidOperationException("Caption hold blocked composition, moved prematurely or kept capture.");
            }
            Press();
            ReleaseCapture();
            SendMoveMessage(hwnd, 0x200, 1, Pack(150, 30));
            if (moveCommands != 0) throw new InvalidOperationException("Lost capture still initiated a move.");

            Press();
            SendMoveMessage(hwnd, 0x200, 1, Pack(150, 30));
            if (GetCapture() == hwnd || moveCommands != 1)
                throw new InvalidOperationException("Drag did not hand off exactly once to the system.");
            Console.WriteLine("PASS HDR caption hold, release, cancellation, Escape, capture loss and native move command");
        }
        finally
        {
            SendMoveMessage(hwnd, 0x1F, 0, 0);
            WindowHelper.SetWindowLongPtr(hwnd, WindowHelper.GWLP_WNDPROC, previous);
            GC.KeepAlive(hook);
        }
    }
}
