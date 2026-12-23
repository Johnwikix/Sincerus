using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Llm;

public sealed record LlmCircuitStatus(
    bool IsBlocked,
    LlmFailureKind Kind,
    string? Reason,
    DateTimeOffset? BackoffUntilUtc,
    int DailyAutoUsed,
    int DailyAutoLimit,
    LlmErrorCode ReasonCode = LlmErrorCode.None,
    string[]? ReasonArgs = null);

internal sealed class LlmCircuitBreaker
{
    private static readonly TimeSpan[] RateLimitBackoffs =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(300)
    ];

    private static readonly TimeSpan TransientGlobalBackoff = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TransientTrackCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ContentTrackCooldown = TimeSpan.FromMinutes(30);
    private const int MaxTrackEntries = 512;

    private readonly Lock _gate = new();
    private readonly Lock _quotaIoGate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string>? _quotaPathProvider;
    private readonly Dictionary<string, DateTimeOffset> _trackCooldowns = new(StringComparer.Ordinal);

    private LlmFailureKind _globalFatalKind = LlmFailureKind.None;
    private string? _globalFatalReason;
    private DateTimeOffset _globalBackoffUntil = DateTimeOffset.MinValue;
    private string? _globalBackoffReason;
    private LlmFailureKind _globalBackoffKind = LlmFailureKind.None;
    private int _rateLimitStep;
    private int _consecutiveTransients;
    private DateOnly _dailyDate;
    private int _dailyAutoUsed;
    private bool _quotaLoaded;
    private long _quotaWriteVersion;
    private long _writtenQuotaVersion;

    internal LlmCircuitBreaker(Func<DateTimeOffset>? clock = null, Func<string>? quotaPathProvider = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _quotaPathProvider = quotaPathProvider;
        _dailyDate = DateOnly.FromDateTime(_clock().LocalDateTime);
    }

    internal void EnsureQuotaLoaded()
    {
        DateTimeOffset now = _clock();
        lock (_gate)
        {
            EnsureQuotaLoadedLocked(now);
        }
    }

    internal bool CanAutoTranslate(string trackKey, int dailyLimit, out string? blockedReason)
    {
        DateTimeOffset now = _clock();
        lock (_gate)
        {
            EnsureQuotaLoadedLocked(now);
            RollDailyQuotaIfNeeded(now);

            if (_globalFatalKind != LlmFailureKind.None)
            {
                blockedReason = _globalFatalReason;
                return false;
            }
            if (_globalBackoffUntil > now)
            {
                blockedReason = _globalBackoffReason;
                return false;
            }
            if (dailyLimit > 0 && _dailyAutoUsed >= dailyLimit)
            {
                blockedReason = $"Daily auto-translation limit reached ({_dailyAutoUsed}/{dailyLimit}).";
                return false;
            }
            if (!string.IsNullOrEmpty(trackKey) &&
                _trackCooldowns.TryGetValue(trackKey, out DateTimeOffset until) &&
                until > now)
            {
                blockedReason = null;
                return false;
            }

            blockedReason = null;
            return true;
        }
    }

    internal bool HasTrackCooldown(string trackKey)
    {
        if (string.IsNullOrEmpty(trackKey)) return false;
        DateTimeOffset now = _clock();
        lock (_gate)
        {
            return _trackCooldowns.TryGetValue(trackKey, out DateTimeOffset until) && until > now;
        }
    }

    internal void RecordSuccess(string trackKey, bool countTowardDailyQuota)
    {
        DateTimeOffset now = _clock();
        string? persistDate = null;
        int persistUsed = 0;
        long writeVersion = 0;
        lock (_gate)
        {
            EnsureQuotaLoadedLocked(now);
            bool dateRolled = RollDailyQuotaIfNeeded(now);
            _globalFatalKind = LlmFailureKind.None;
            _globalFatalReason = null;
            _globalBackoffUntil = DateTimeOffset.MinValue;
            _globalBackoffReason = null;
            _globalBackoffKind = LlmFailureKind.None;
            _rateLimitStep = 0;
            _consecutiveTransients = 0;
            if (!string.IsNullOrEmpty(trackKey))
                _trackCooldowns.Remove(trackKey);
            if (countTowardDailyQuota)
                _dailyAutoUsed++;
            if ((countTowardDailyQuota || dateRolled) && _quotaPathProvider is not null)
            {
                persistDate = _dailyDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                persistUsed = _dailyAutoUsed;
                writeVersion = ++_quotaWriteVersion;
            }
        }
        if (persistDate is not null)
            PersistQuotaBestEffort(persistDate, persistUsed, writeVersion);
    }

    internal void RecordFailure(string trackKey, LlmTranslationException error, bool isAuto)
    {
        DateTimeOffset now = _clock();
        lock (_gate)
        {
            switch (error.Kind)
            {
                case LlmFailureKind.AuthOrAccountFatal:
                case LlmFailureKind.ConfigurationFatal:
                    _globalFatalKind = error.Kind;
                    _globalFatalReason = error.Message;
                    break;

                case LlmFailureKind.RateLimited:
                    TimeSpan delay;
                    if (error.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
                    {
                        delay = retryAfter < TimeSpan.FromSeconds(5)
                            ? TimeSpan.FromSeconds(5)
                            : retryAfter > TimeSpan.FromSeconds(600)
                                ? TimeSpan.FromSeconds(600)
                                : retryAfter;
                    }
                    else
                    {
                        int step = Math.Min(_rateLimitStep, RateLimitBackoffs.Length - 1);
                        delay = RateLimitBackoffs[step];
                        if (_rateLimitStep < RateLimitBackoffs.Length - 1)
                            _rateLimitStep++;
                    }
                    _globalBackoffKind = LlmFailureKind.RateLimited;
                    _globalBackoffReason = error.Message;
                    _globalBackoffUntil = now.Add(delay);
                    break;

                case LlmFailureKind.Transient:
                    _consecutiveTransients++;
                    if (_consecutiveTransients >= 3)
                    {
                        _globalBackoffKind = LlmFailureKind.Transient;
                        _globalBackoffReason = error.Message;
                        _globalBackoffUntil = now.Add(TransientGlobalBackoff);
                    }
                    if (isAuto && !string.IsNullOrEmpty(trackKey))
                        SetTrackCooldownLocked(trackKey, now.Add(TransientTrackCooldown), now);
                    break;

                case LlmFailureKind.ContentOrFormatFailure:
                case LlmFailureKind.UnsupportedParameter:
                    if (isAuto && !string.IsNullOrEmpty(trackKey))
                        SetTrackCooldownLocked(trackKey, now.Add(ContentTrackCooldown), now);
                    break;
            }
        }
    }

    internal void ResetGlobal()
    {
        lock (_gate)
        {
            _globalFatalKind = LlmFailureKind.None;
            _globalFatalReason = null;
            _globalBackoffUntil = DateTimeOffset.MinValue;
            _globalBackoffReason = null;
            _globalBackoffKind = LlmFailureKind.None;
            _rateLimitStep = 0;
            _consecutiveTransients = 0;
        }
    }

    internal void ClearTrackCooldowns()
    {
        lock (_gate) _trackCooldowns.Clear();
    }

    internal LlmCircuitStatus GetStatus(int dailyLimit)
    {
        DateTimeOffset now = _clock();
        lock (_gate)
        {
            EnsureQuotaLoadedLocked(now);
            RollDailyQuotaIfNeeded(now);
            if (_globalFatalKind != LlmFailureKind.None)
                return new(true, _globalFatalKind, _globalFatalReason, null, _dailyAutoUsed, dailyLimit);
            if (_globalBackoffUntil > now)
                return new(true, _globalBackoffKind, _globalBackoffReason, _globalBackoffUntil, _dailyAutoUsed, dailyLimit);
            if (dailyLimit > 0 && _dailyAutoUsed >= dailyLimit)
            {
                return new(
                    true,
                    LlmFailureKind.RateLimited,
                    $"Daily auto-translation limit reached ({_dailyAutoUsed}/{dailyLimit}).",
                    null,
                    _dailyAutoUsed,
                    dailyLimit,
                    LlmErrorCode.DailyAutoLimitReached,
                    [_dailyAutoUsed.ToString(CultureInfo.InvariantCulture), dailyLimit.ToString(CultureInfo.InvariantCulture)]);
            }
            return new(false, LlmFailureKind.None, null, null, _dailyAutoUsed, dailyLimit);
        }
    }

    private void EnsureQuotaLoadedLocked(DateTimeOffset now)
    {
        if (_quotaLoaded) return;
        _quotaLoaded = true;
        if (_quotaPathProvider is null) return;
        try
        {
            string path = _quotaPathProvider();
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > 4096) return;
            string json = File.ReadAllText(path, Encoding.UTF8);
            var state = JsonSerializer.Deserialize(json, LlmSettingsJsonContext.Default.LlmDailyQuotaState);
            if (state is null || state.AutoUsed < 0) return;
            if (DateOnly.TryParseExact(state.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly savedDate) &&
                savedDate == DateOnly.FromDateTime(now.LocalDateTime))
            {
                _dailyDate = savedDate;
                _dailyAutoUsed = state.AutoUsed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
    }

    private void PersistQuotaBestEffort(string localDate, int autoUsed, long writeVersion)
    {
        if (_quotaPathProvider is null) return;
        lock (_quotaIoGate)
        {
            if (writeVersion < _writtenQuotaVersion) return;
            _writtenQuotaVersion = writeVersion;
            string? temporary = null;
            try
            {
                string path = _quotaPathProvider();
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var payload = new LlmDailyQuotaState { LocalDate = localDate, AutoUsed = autoUsed };
                string json = JsonSerializer.Serialize(payload, LlmSettingsJsonContext.Default.LlmDailyQuotaState);
                File.WriteAllText(temporary, json, new UTF8Encoding(false));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                try { if (temporary is not null && File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
            }
            finally
            {
                try { if (temporary is not null && File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
            }
        }
    }

    private bool RollDailyQuotaIfNeeded(DateTimeOffset now)
    {
        DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
        if (today != _dailyDate)
        {
            _dailyDate = today;
            _dailyAutoUsed = 0;
            return true;
        }
        return false;
    }

    private void SetTrackCooldownLocked(string trackKey, DateTimeOffset until, DateTimeOffset now)
    {
        _trackCooldowns[trackKey] = until;
        if (_trackCooldowns.Count <= MaxTrackEntries) return;

        var expired = new List<string>();
        foreach (var pair in _trackCooldowns)
        {
            if (pair.Value <= now) expired.Add(pair.Key);
        }
        foreach (string key in expired) _trackCooldowns.Remove(key);
        if (_trackCooldowns.Count <= MaxTrackEntries) return;

        foreach (var key in new List<string>(_trackCooldowns.Keys))
        {
            _trackCooldowns.Remove(key);
            if (_trackCooldowns.Count <= MaxTrackEntries / 2) break;
        }
    }
}
