#nullable enable
using System;
using System.Security.Cryptography;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal static class OnlineCoverIdentity
{
    private const string Prefix = "od2_";

    // Stable within an account/configuration and executable revision. Frame variable strings so
    // opaque identifiers (including separators) cannot shift the key boundaries. No vault access.
    internal static string Capture(WebDavSource source, MusicSourceProviderDescriptor? descriptor, string? coverId)
    {
        if (source.Id <= 0 || !source.Enabled || source.Kind != RemoteSourceKind.Plugin ||
            string.IsNullOrWhiteSpace(coverId) || descriptor is not { Status: MusicSourceProviderStatus.Ready } ||
            !descriptor.AcceptsApproval(source.ApprovedPermissionsHash) ||
            !descriptor.Id.Equals(source.EffectiveProviderId, StringComparison.OrdinalIgnoreCase)) return "";

        return Prefix + Digest(source, descriptor.Id, descriptor.ExecutionHash ?? descriptor.ContentHash, coverId.Trim());
    }

    // Bind saved queue occurrences to the persisted source revision. Never include a secret,
    // a process-random HashCode, an activation number, or the current layout in a checkpoint.
    internal static string CaptureSource(WebDavSource source) =>
        "oq1_" + Digest(source, source.EffectiveProviderId, "queue-v1", "");

    private static string Digest(WebDavSource source, string providerId, string? execution, string coverId)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AddNumber(source.Id);
        AddNumber(source.ConfigurationRevision);
        Add(providerId);
        Add(execution);
        Add(source.ApprovedPermissionsHash);
        Add(source.UserName);
        Add(source.CredentialKey);
        Add(source.ProviderConfigJson);
        Add(source.BaseUri);
        Add(source.Roots);
        Add(coverId);
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void AddNumber(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }

        void Add(string? value)
        {
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan());
            AddNumber(bytes.Length);
            hash.AppendData(bytes);
        }
    }

    // Legacy queue entries and pinned stations have no captured account. They may only use
    // the *current* account's newly computed cache key, never the old provider-only file.
    internal static bool Matches(string captured, string current) =>
        current.Length != 0 && (!captured.StartsWith(Prefix, StringComparison.Ordinal) || captured == current);
}
