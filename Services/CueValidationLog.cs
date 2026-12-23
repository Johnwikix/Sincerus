using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace WinUIMusicPlayer.Services;

/// <summary>Only suppress repeated diagnostics. Every scan still checks the sheet and its sources.</summary>
internal sealed class CueValidationLog(string? cachePath)
{
    private const int MaxEntries = 512;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private DateOnly? _day;
    private bool _append;

    internal void Report(ILogger logger, string path, string? fingerprint, Exception error)
    {
        if (!logger.IsEnabled(LogLevel.Warning)) return;
        string reason = error switch
        {
            FileNotFoundException { FileName: { } file } => $"文件不存在 {file}",
            _ => error.Message
        };
        if (ShouldReport(path, fingerprint, reason, DateOnly.FromDateTime(DateTime.Now)))
            logger.LogWarning("无法验证 CUE 清单 {Path}，原因 {Reason}", path, reason);
    }

    internal bool ShouldReport(string path, string? fingerprint, string reason, DateOnly day)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}\0{fingerprint}\0{reason}")));
        lock (_gate)
        {
            if (_day != day)
            {
                _day = day;
                _seen.Clear();
                _append = Load(day);
            }
            if (_seen.Contains(key)) return false;
            if (_seen.Count >= MaxEntries) return true;
            _seen.Add(key);
            if (cachePath is null) return true;

            try
            {
                // The daily index stores digests only, never file names or raw exceptions.
                using var writer = new StreamWriter(cachePath, _append);
                if (!_append) writer.WriteLine(day.DayNumber.ToString(CultureInfo.InvariantCulture));
                writer.WriteLine(key);
                _append = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return true;
        }
    }

    private bool Load(DateOnly day)
    {
        if (cachePath is null) return false;
        try
        {
            var file = new FileInfo(cachePath);
            if (!file.Exists || file.Length > 32 + MaxEntries * 66) return false;
            using var reader = file.OpenText();
            if (reader.ReadLine() != day.DayNumber.ToString(CultureInfo.InvariantCulture)) return false;
            while (_seen.Count < MaxEntries && reader.ReadLine() is { } key)
                if (key.Length == 64) _seen.Add(key);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
