#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.SourcePlugins;

internal sealed record SourceUiDeclaration(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("entry")] string? Entry);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(SourceUiDeclaration))]
internal partial class SourceUiJsonContext : JsonSerializerContext;

internal sealed partial class SourcePluginScanner
{
    private const string ManifestName = "manifest.json";
    private const string UiName = "ui.json";

    private sealed class Package
    {
        internal byte[] Manifest = [];
        internal readonly List<(string Key, byte[] Bytes)> Scripts = [];
        internal byte[]? Layout;
        internal bool LayoutTooLarge;
    }

    // Hold read shares together only while capturing the bounded input, never while parsing or rendering.
    private static Package Capture(string root, string fingerprint, string[] files, CancellationToken token)
    {
        var package = new Package();
        var opened = new List<FileStream>(files.Length);
        long total = 0;
        try
        {
            foreach (string relative in files)
            {
                token.ThrowIfCancellationRequested();
                bool manifest = relative.Equals(ManifestName, StringComparison.OrdinalIgnoreCase);
                bool ui = relative.Equals(UiName, StringComparison.OrdinalIgnoreCase);
                if (!manifest && !ui && !relative.EndsWith(".js", StringComparison.OrdinalIgnoreCase) &&
                    !relative.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)) continue;

                string path = Path.Combine(root, relative);
                if (HasReparsePointInPath(root, path)) throw new InvalidDataException();
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                opened.Add(stream);
                long length = stream.Length;
                total += length;
                if (total > MaxTotalBytesPerPlugin) throw new InvalidDataException();
                if (ui && length > DiscoverLayoutCompiler.MaxBytes)
                {
                    package.LayoutTooLarge = true;
                    continue;
                }
                if (length > (manifest ? MaxManifestBytes : MaxScriptBytes)) throw new InvalidDataException();
                byte[] bytes = new byte[(int)length];
                stream.ReadExactly(bytes);
                if (manifest) package.Manifest = bytes;
                else if (ui) package.Layout = bytes;
                else package.Scripts.Add(("/" + relative.Replace('\\', '/'), NormalizeSourceTextBytes(bytes)));
            }

            if (fingerprint != ComputeDirectoryFingerprint(root, out _, out _, out _, out _, out _, out _))
                throw new IOException("Package changed during capture.");
            return package;
        }
        finally
        {
            foreach (var stream in opened) stream.Dispose();
        }
    }

    // Inspect the envelope before case-insensitive legacy binding, including schemaVersion downgrade collisions.
    private static SourcePluginManifest? ParseManifest(byte[] bytes, out ReadOnlyMemory<byte> ui)
    {
        ui = default;
        ReadOnlySpan<byte> json = StripUtf8Bom(bytes);
        var reader = new Utf8JsonReader(json);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool duplicate = false, version3 = false;
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string name = reader.GetString()!;
            duplicate |= !names.Add(name);
            if (!reader.Read()) throw new JsonException();
            if (name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase) &&
                reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int version) && version == 3)
                version3 = true;
            int start = (int)reader.TokenStartIndex;
            reader.Skip();
            if (name.Equals("ui", StringComparison.OrdinalIgnoreCase))
                ui = bytes.AsMemory(bytes.Length - json.Length + start, (int)reader.BytesConsumed - start);
        }
        if (version3 && duplicate) throw new JsonException();
        return JsonSerializer.Deserialize(json, SourcePluginJsonContext.Default.SourcePluginManifest);
    }

    private static bool CheckExports(IReadOnlySet<string> exports, ref MusicSourceProviderCapabilities capabilities)
    {
        var caps = capabilities.EffectiveOnDemand;
        bool search = exports.Contains("search");
        if (!exports.Contains("probe") || !exports.Contains("resolveStream") ||
            (caps.Browse && !exports.Contains("browse")) ||
            (caps.HasSearch && !search) ||
            ((caps.SearchArtists || caps.SearchAlbums || caps.SearchPlaylists) && !exports.Contains("getCollection")) ||
            (!caps.Browse && !search)) return false;
        capabilities = capabilities with
        {
            OnDemand = caps with
            {
                SearchRadio = caps.LiveStreams && search,
                HasCollectionExport = exports.Contains("getCollection"),
                HasPlaylistPickerExport = exports.Contains("openPlaylistPicker"),
                HasNativePlaylistPickerExport = exports.Contains("nativePlaylistPicker")
            }
        };
        return true;
    }

    private static DiscoverLayout? CompileUi(ReadOnlyMemory<byte> declaration, Package package,
        OnDemandCapabilities caps, IReadOnlySet<string> exports)
    {
        if (declaration.IsEmpty) return null;
        SourceUiDeclaration? ui;
        try { ui = JsonSerializer.Deserialize(declaration.Span, SourceUiJsonContext.Default.SourceUiDeclaration); }
        catch (JsonException) { return DiscoverLayout.Invalid("UiDeclarationInvalid"); }
        if (ui?.Entry is null) return DiscoverLayout.Invalid("UiDeclarationInvalid");
        if (ui.Entry != UiName) throw new InvalidDataException();
        if (ui.Version != 1) return DiscoverLayout.Invalid("UiVersionUnsupported");
        if (package.LayoutTooLarge) return DiscoverLayout.Invalid("UiTooLarge");
        if (package.Layout is null) return DiscoverLayout.Invalid("UiMissing");
        return DiscoverLayoutCompiler.Compile(package.Layout, caps, exports);
    }

    private static (string Content, string Execution) ComputeHashes(Package package, string id, string entry,
        bool schema3, bool hasUi)
    {
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var execution = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        execution.AppendData("source-execution-v3\0"u8);
        Append(execution, "plugin", id, []);
        Append(execution, "entry", entry, []);
        byte[] manifest = NormalizeSourceTextBytes(package.Manifest);
        if (schema3)
        {
            content.AppendData("source-package-v3\0"u8);
            Append(content, "manifest", ManifestName, manifest);
        }
        else content.AppendData(manifest);
        foreach (var (key, bytes) in package.Scripts)
        {
            Append(execution, "script", key, bytes);
            if (schema3) Append(content, "script", key, bytes);
            else
            {
                // Preserve the v1/v2 byte stream, including the leading slash and newline separator.
                content.AppendData(Encoding.UTF8.GetBytes(key + "\n"));
                content.AppendData(bytes);
            }
        }
        if (schema3 && hasUi)
        {
            if (package.Layout is { } layout) Append(content, "ui", UiName, NormalizeSourceTextBytes(layout));
            else Append(content, package.LayoutTooLarge ? "oversize" : "missing", UiName, []);
        }
        return (Convert.ToHexStringLower(content.GetHashAndReset()), "v3:" + Convert.ToHexStringLower(execution.GetHashAndReset()));

        static void Append(IncrementalHash hash, string kind, string path, ReadOnlySpan<byte> bytes)
        {
            Field(hash, Encoding.UTF8.GetBytes(kind));
            Field(hash, Encoding.UTF8.GetBytes(path));
            Field(hash, bytes);
        }

        static void Field(IncrementalHash hash, ReadOnlySpan<byte> bytes)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }
    }
}
