using System;
using System.Collections.Generic;
using System.Threading;

namespace WinUIMusicPlayer.Services.Llm;

public sealed record LlmCircuitStatus(
    bool IsBlocked,
    LlmFailureKind Kind,
    string? Reason,
    DateTimeOffset? BackoffUntilUtc,
    int DailyAutoUsed,
    int DailyAutoLimit);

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
    private readonly Func<DateTimeOffset> _clock;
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

    internal LlmCircuitBreaker(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _dailyDate = DateOnly.FromDateTime(_clock().LocalDateTime);
    }

    internal bool CanAutoTranslate(string trackKey, int dailyLimit, out string? blockedReason)
    {
        DateTimeOffset now = _clock();
        lock (_gate)
        {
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
        lock (_gate)
        {
            RollDailyQuotaIfNeeded(now);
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
        }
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
            RollDailyQuotaIfNeeded(now);
            if (_globalFatalKind != LlmFailureKind.None)
                return new(true, _globalFatalKind, _globalFatalReason, null, _dailyAutoUsed, dailyLimit);
            if (_globalBackoffUntil > now)
                return new(true, _globalBackoffKind, _globalBackoffReason, _globalBackoffUntil, _dailyAutoUsed, dailyLimit);
            if (dailyLimit > 0 && _dailyAutoUsed >= dailyLimit)
                return new(true, LlmFailureKind.RateLimited, $"Daily auto-translation limit reached ({_dailyAutoUsed}/{dailyLimit}).", null, _dailyAutoUsed, dailyLimit);
            return new(false, LlmFailureKind.None, null, null, _dailyAutoUsed, dailyLimit);
        }
    }

    private void RollDailyQuotaIfNeeded(DateTimeOffset now)
    {
        DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
        if (today != _dailyDate)
        {
            _dailyDate = today;
            _dailyAutoUsed = 0;
        }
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
