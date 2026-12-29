#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Online;

/// <summary>UI-thread layout preferences. No startup I/O or source configuration writes.</summary>
public sealed class DiscoverLayoutSettings
{
    private const string Prefix = "Discovery.Layout.v1.";
    private const string EnabledKey = Prefix + "Enabled";
    private const string EpochKey = Prefix + "Epoch";
    private readonly IDictionary<string, object> _values;
    private static readonly Lazy<DiscoverLayoutSettings> Shared = new(OpenLocal);

    public static DiscoverLayoutSettings Default => Shared.Value;

    // Unpackaged previews and isolated UI hosts must not write a user's preferences.
    public DiscoverLayoutSettings() : this(new Dictionary<string, object>()) { }
    internal DiscoverLayoutSettings(IDictionary<string, object> values) => _values = values;

    private static DiscoverLayoutSettings OpenLocal()
    {
        try { return new(Windows.Storage.ApplicationData.Current.LocalSettings.Values); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Layout preferences unavailable ({0}).", ex.GetType().Name);
            return new DiscoverLayoutSettings();
        }
    }

    public event Action? Changed;
    public bool Enabled => _values.TryGetValue(EnabledKey, out var value) && value is true;
    private int Epoch => _values.TryGetValue(EpochKey, out var value) && value is int n ? n : 0;

    public bool IsEnabled(WebDavSource source) =>
        Enabled && Key(source) is { } key && IsSelected(key);

    public void SetEnabled(WebDavSource source, bool enabled)
    {
        if (Key(source) is not { } key || IsSelected(key) == enabled) return;
        if (enabled) _values[key] = Epoch;
        else _values.Remove(key);
        Changed?.Invoke();
    }

    public void SetGlobal(bool enabled)
    {
        if (Enabled == enabled) return;
        // Re-enabling a single instance after a global rollback must not silently revive others.
        if (!enabled) _values[EpochKey] = checked(Epoch + 1);
        _values[EnabledKey] = enabled;
        Changed?.Invoke();
    }

    private bool IsSelected(string key) =>
        _values.TryGetValue(key, out var value) && value is int n && n == Epoch;

    private static string? Key(WebDavSource source)
    {
        if (source.Id <= 0 || string.IsNullOrWhiteSpace(source.CredentialKey)) return null;
        var key = FormattableString.Invariant($"{source.Id}:{source.EffectiveProviderId}:{source.CredentialKey}");
        return Prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }
}
