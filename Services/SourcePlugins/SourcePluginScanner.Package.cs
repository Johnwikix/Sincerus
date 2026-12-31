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

    // Reject duplicate keys before binding, including case variants of the same name.
    private static SourcePluginManifest? ParseManifest(byte[] bytes, out ReadOnlyMemory<byte> ui)
    {
        ui = default;
        ReadOnlySpan<byte> json = StripUtf8Bom(bytes);
        var reader = new Utf8JsonReader(json);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string name = reader.GetString()!;
            if (!names.Add(name) || !reader.Read()) throw new JsonException();
            int start = (int)reader.TokenStartIndex;
            reader.Skip();
            if (name.Equals("ui", StringComparison.OrdinalIgnoreCase))
                ui = bytes.AsMemory(bytes.Length - json.Length + start, (int)reader.BytesConsumed - start);
        }
        return JsonSerializer.Deserialize(json, SourcePluginJsonContext.Default.SourcePluginManifest);
    }

    private static bool CheckExports(SourceCatalogMode mode, IReadOnlySet<string> exports,
        ref MusicSourceProviderCapabilities capabilities)
    {
        var caps = capabilities.EffectiveOnDemand;
        if (!exports.Contains("probe") || (caps.UrlResolver && !exports.Contains("resolveByMetadata"))) return false;
        if (capabilities.Download && (!exports.Contains("getDownloadOptions") || !exports.Contains("resolveDownload")))
            return false;
        if (mode == SourceCatalogMode.Resolver) return true;
        if (!exports.Contains("resolveStream")) return false;
        if (mode is SourceCatalogMode.Tree or SourceCatalogMode.Catalog)
            return exports.Contains("authenticate") &&
                exports.Contains(mode == SourceCatalogMode.Tree ? "listDirectory" : "enumerateCatalog");

        bool search = exports.Contains("search");
        if ((caps.Browse && !exports.Contains("browse")) ||
            (caps.Suggest && !exports.Contains("suggest")) ||
            ((caps.HasSearch || !caps.Browse) && !search) ||
            ((caps.SearchArtists || caps.SearchAlbums || caps.SearchPlaylists) && !exports.Contains("getCollection")))
            return false;
        capabilities = capabilities with
        {
            OnDemand = caps with
            {
                SearchRadio = caps.LiveStreams && search,
                HasTrackExport = exports.Contains("getTrack"),
                HasCollectionExport = exports.Contains("getCollection")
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
        bool hasUi)
    {
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var execution = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        execution.AppendData("source-execution-v3\0"u8);
        Append(execution, "plugin", id, []);
        Append(execution, "entry", entry, []);
        byte[] manifest = NormalizeSourceTextBytes(package.Manifest);
        content.AppendData("source-package-v3\0"u8);
        Append(content, "manifest", ManifestName, manifest);
        foreach (var (key, bytes) in package.Scripts)
        {
            Append(execution, "script", key, bytes);
            Append(content, "script", key, bytes);
        }
        if (hasUi)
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
