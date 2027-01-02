using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace WinUIMusicPlayer.Services.Automation;

// A page-file backed marker lives only as long as this process. It contains no paths or credentials.
// Readers verify the process, package, session and start time before trusting a state transition.
internal sealed class ControlSession : IDisposable
{
    internal const string Background = "--automation-background";
    internal const string Foreground = "--automation-start";
    private const int Size = 16;
    private static string Name => AutomationPipe.Name + ".instance";
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;

    internal long Start { get; }

    private ControlSession()
    {
        _map = MemoryMappedFile.CreateNew(Name, Size);
        _view = _map.CreateViewAccessor();
        using var self = Process.GetCurrentProcess();
        Start = self.StartTime.ToUniversalTime().Ticks;
        _view.Write(0, Start);
        _view.Write(8, self.Id);
    }

    internal static ControlSession? Open()
    {
        // Unpackaged development builds have no automation identity.
        try { return new(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException) { return null; }
    }

    internal void RequireInteraction() => _view.Write(12, 1);
    internal void Ready() => _view.Write(12, 2);
    internal void Stopping() => _view.Write(12, 3);

    internal static (int Pid, long Start, string State, bool Interaction)? Read()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(Name, MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, Size, MemoryMappedFileAccess.Read);
            int pid = view.ReadInt32(8);
            long start = view.ReadInt64(0);
            if (pid == 0) return (0, 0, "unknown", false);
            using var process = Process.GetProcessById(pid);
            AutomationPipe.VerifyProcess(pid);
            if (process.StartTime.ToUniversalTime().Ticks != start || process.HasExited)
                return (0, 0, "unknown", false);
            int phase = view.ReadInt32(12);
            return (pid, start, phase switch { 0 or 1 => "starting", 2 => "ready", 3 => "stopping", _ => "unknown" }, phase == 1);
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (0, 0, "unknown", false);
        }
    }

    public void Dispose()
    {
        _view.Dispose();
        _map.Dispose();
    }
}
