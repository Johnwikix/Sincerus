using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace WinUIMusicPlayer.Services.Automation;

// Use a fixed package executable and never inherit the CLI's stdio handles, even for background jobs.
internal static class AutomationProcess
{
    internal static SafeProcessHandle? StartPlayer(bool background) =>
        Start("Sincerus.exe", background ? ControlSession.Background : ControlSession.Foreground);

    internal static SafeProcessHandle? StartTask(string id, bool worker)
    {
        if (!JobCommand.ValidId(id)) throw new InvalidDataException("invalid_arguments");
        return worker ? Start("Sincerus.Cli.exe", "--run-library-job " + id) : Start("Sincerus.exe", "--automation-task " + id);
    }

    private static unsafe SafeProcessHandle? Start(string executable, string option)
    {
        const uint CreateNoWindow = 0x08000000;
        const uint UseStdHandles = 0x100;
        var startup = new StartupInfo { Size = (uint)sizeof(StartupInfo), Flags = UseStdHandles };
        string exe = Path.Combine(AppContext.BaseDirectory, executable);
        var command = $"\"{exe}\" {option}\0".ToCharArray();
        fixed (char* buffer = command)
        {
            if (!CreateProcessW(exe, buffer, 0, 0, 0, CreateNoWindow, 0, AppContext.BaseDirectory,
                    ref startup, out var process)) return null;
            CloseHandle(process.Thread);
            return new SafeProcessHandle(process.Process, ownsHandle: true);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, ConsoleWidth, ConsoleHeight, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public uint Pid, Tid;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern unsafe bool CreateProcessW(string application, char* command, nint processAttributes,
        nint threadAttributes, int inheritHandles, uint flags, nint environment, string directory,
        ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
