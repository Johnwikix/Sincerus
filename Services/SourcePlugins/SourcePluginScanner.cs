#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Acornima.Ast;
using Jint;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.SourcePlugins;

internal sealed record CompiledSourcePluginPayload(
    MusicSourceProviderDescriptor Descriptor,
    string EntryModuleKey,
    IReadOnlyDictionary<string, string> ModuleSources,
    IReadOnlyDictionary<string, Prepared<Module>> PreparedModules,
    IReadOnlySet<string>? ExportedNames = null)
{
    private IReadOnlySet<string>? _cachedExportedNames;
    private readonly CancellationTokenSource _retired = new();

    internal CancellationToken Retirement => _retired.Token;

    internal void Retire()
    {
        try { _retired.Cancel(); }
        catch (AggregateException) { /* A cancellation callback cannot keep a retired package active. */ }
    }

    internal void ThrowIfRetired()
    {
        if (_retired.IsCancellationRequested) throw new WebDavException("ResourceChanged");
    }

    public IReadOnlySet<string> EffectiveExportedNames =>
        ExportedNames ?? (_cachedExportedNames ??= SourcePluginScanner.CollectModuleExports(EntryModuleKey, PreparedModules));
}

internal sealed record ScannedSourcePluginEntry(
    string FolderPath,
    string Fingerprint,
    MusicSourceProviderDescriptor Descriptor,
    CompiledSourcePluginPayload? Payload,
    bool WasDuplicateLoser = false,
    bool IsDiagnostic = false,
    DateTime NewestWriteUtc = default,
    string? LegacyExecutionHash = null);

internal sealed record SourcePluginScanResult(
    IReadOnlyList<MusicSourceProviderDescriptor> Descriptors,
    IReadOnlyDictionary<string, CompiledSourcePluginPayload> Payloads,
    IReadOnlyDictionary<string, ScannedSourcePluginEntry> SnapshotByFolder,
    IReadOnlySet<string> ChangedOrReloadedIds,
    bool HasRetryableIoErrors);

/// <summary>
/// 社区 JS 音乐来源插件目录扫描与预解析器（对齐 ShaderDirectoryScanner）：
/// 支持一层防套娃解压、无文件锁读取、符号链接/路径穿越阻断、资源限额与重复 ID 裁决，
/// 并在扫描阶段提前将所有 .js/.mjs 模块解析为 Prepared&lt;Module&gt;。
/// </summary>
internal sealed partial class SourcePluginScanner(
    Version hostVersion,
    SourcePluginQuarantineStore? quarantineStore = null,
    Func<string, string[]>? enumerateRoot = null)
{
    public const int MaxPluginFolders = 64;
    public const int MaxFilesPerPlugin = 32;
    public const int MaxDirsPerPlugin = 16;
    public const long MaxTotalBytesPerPlugin = 4L * 1024 * 1024;
    public const int MaxManifestBytes = 128 * 1024;
    public const int MaxScriptBytes = 512 * 1024;

    public SourcePluginScanResult Scan(
        string rootDirectory,
        IReadOnlyDictionary<string, ScannedSourcePluginEntry>? previousSnapshot = null,
        bool bypassCache = false,
        CancellationToken token = default,
        IReadOnlySet<string>? dirtyFolders = null)
    {
        var nextSnapshot = new Dictionary<string, ScannedSourcePluginEntry>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<CandidateEntry>();
        bool hasRetryableIo = false;

        if (quarantineStore is not null && previousSnapshot is not null)
            foreach (var previous in previousSnapshot.Values)
                if (previous.LegacyExecutionHash is not null && previous.Descriptor.ContentHash is { } legacy)
                    quarantineStore.RecognizeLegacy(previous.Descriptor.Id, legacy, previous.LegacyExecutionHash);

        SourcePluginScanResult RevokeAll()
        {
            var removedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (previousSnapshot is not null)
                foreach (var prev in previousSnapshot.Values) removedIds.Add(prev.Descriptor.Id);
            return new SourcePluginScanResult([], new Dictionary<string, CompiledSourcePluginPayload>(), nextSnapshot, removedIds, false);
        }

        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory) || IsReparsePoint(rootDirectory))
            return RevokeAll();

        string[] topDirs;
        try
        {
            topDirs = (enumerateRoot ?? Directory.GetDirectories)(rootDirectory);
        }
        catch (IOException)
        {
            if (previousSnapshot is { Count: > 0 })
            {
                foreach (var prev in previousSnapshot.Values)
                {
                    candidates.Add(new CandidateEntry(prev, prev.NewestWriteUtc, false));
                    nextSnapshot[prev.FolderPath] = prev;
                }
                return ResolveConflictsAndBuildResult(candidates, nextSnapshot, previousSnapshot, hasRetryableIo: true);
            }
            return new SourcePluginScanResult([], new Dictionary<string, CompiledSourcePluginPayload>(), nextSnapshot, new HashSet<string>(), true);
        }
        catch (UnauthorizedAccessException)
        {
            // Losing list access retires every active package just like removing the directory.
            return RevokeAll();
        }

        Array.Sort(topDirs, StringComparer.OrdinalIgnoreCase);
        int scanned = 0;

        foreach (string topDir in topDirs)
        {
            token.ThrowIfCancellationRequested();
            if (scanned >= MaxPluginFolders) break;

            string name = Path.GetFileName(topDir);
            if (ShouldIgnoreDirectory(name)) continue;

            try
            {
                if (IsReparsePoint(topDir))
                {
                    AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, topDir, name,
                        MusicSourceProviderStatus.ManifestInvalid, "Symlink/junction plugin folders are not permitted.");
                    scanned++;
                    continue;
                }

                string? resolvedDir = ResolvePluginRoot(topDir, out bool hasLooseJs);
                if (resolvedDir is null)
                {
                    if (hasLooseJs)
                    {
                        AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, topDir, name,
                            MusicSourceProviderStatus.ManifestInvalid, "Missing manifest.json in source plugin folder.");
                        scanned++;
                    }
                    continue;
                }

                scanned++;
                if (IsReparsePoint(resolvedDir))
                {
                    AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, resolvedDir, Path.GetFileName(resolvedDir),
                        MusicSourceProviderStatus.ManifestInvalid, "Symlink/junction plugin folders are not permitted.");
                    continue;
                }

                string fingerprint = ComputeDirectoryFingerprint(resolvedDir, out int fileCount, out long totalBytes,
                    out DateTime newestWriteUtc, out bool hasReparsePoint, out bool fpError, out var files);
                if (hasReparsePoint)
                {
                    AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, resolvedDir, Path.GetFileName(resolvedDir),
                        MusicSourceProviderStatus.ManifestInvalid, "Symlinks/junctions inside plugin folders are not permitted.");
                    continue;
                }
                if (fpError)
                {
                    hasRetryableIo = true;
                    if (previousSnapshot is not null && previousSnapshot.TryGetValue(resolvedDir, out var prevRetry))
                    {
                        candidates.Add(new CandidateEntry(prevRetry, newestWriteUtc, false));
                        nextSnapshot[resolvedDir] = prevRetry;
                    }
                    continue;
                }
                if (fileCount > MaxFilesPerPlugin)
                {
                    AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, resolvedDir, Path.GetFileName(resolvedDir),
                        MusicSourceProviderStatus.ManifestInvalid, $"Folder contains too many files (>{MaxFilesPerPlugin}).");
                    continue;
                }
                if (totalBytes > MaxTotalBytesPerPlugin)
                {
                    AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, resolvedDir, Path.GetFileName(resolvedDir),
                        MusicSourceProviderStatus.ManifestInvalid, $"Folder exceeds maximum size ({MaxTotalBytesPerPlugin / (1024 * 1024)} MB).");
                    continue;
                }

                if (!bypassCache && dirtyFolders is not null && !dirtyFolders.Contains(topDir) &&
                    previousSnapshot is not null &&
                    previousSnapshot.TryGetValue(resolvedDir, out var cached) &&
                    !cached.IsDiagnostic && cached.Descriptor.Status != MusicSourceProviderStatus.Quarantined &&
                    string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    var effective = ApplyQuarantineCheck(cached);
                    bool statusChanged = effective.Descriptor.Status != cached.Descriptor.Status;
                    candidates.Add(new CandidateEntry(effective, newestWriteUtc, statusChanged));
                    nextSnapshot[resolvedDir] = effective with { NewestWriteUtc = newestWriteUtc };
                    continue;
                }

                var scannedEntry = LoadAndPreparePlugin(resolvedDir, fingerprint, files, token, out bool ioRetry);
                scannedEntry = scannedEntry with { NewestWriteUtc = newestWriteUtc };
                if (ioRetry)
                {
                    hasRetryableIo = true;
                    if (previousSnapshot is not null && previousSnapshot.TryGetValue(resolvedDir, out var prev))
                    {
                        candidates.Add(new CandidateEntry(prev, newestWriteUtc, false));
                        nextSnapshot[resolvedDir] = prev;
                    }
                    continue;
                }

                ScannedSourcePluginEntry? prevEntry = null;
                bool hasPrev = previousSnapshot is not null && previousSnapshot.TryGetValue(resolvedDir, out prevEntry);
                bool wasPreviouslyReady = hasPrev && !prevEntry!.WasDuplicateLoser && prevEntry.Descriptor.Status == MusicSourceProviderStatus.Ready;
                bool changed = !hasPrev ||
                    prevEntry!.IsDiagnostic ||
                    prevEntry.Descriptor.Id != scannedEntry.Descriptor.Id ||
                    prevEntry.Descriptor.ContentHash != scannedEntry.Descriptor.ContentHash ||
                    prevEntry.Descriptor.ErrorMessage != scannedEntry.Descriptor.ErrorMessage ||
                    LayoutChanged(prevEntry.Descriptor, scannedEntry.Descriptor) ||
                    prevEntry.Descriptor.SchemaVersion != scannedEntry.Descriptor.SchemaVersion ||
                    prevEntry.Descriptor.Status != scannedEntry.Descriptor.Status ||
                    (prevEntry.WasDuplicateLoser && scannedEntry.Descriptor.Status == MusicSourceProviderStatus.Ready) ||
                    (!wasPreviouslyReady && scannedEntry.Descriptor.Status == MusicSourceProviderStatus.Ready);

                candidates.Add(new CandidateEntry(scannedEntry, newestWriteUtc, changed));
                nextSnapshot[resolvedDir] = scannedEntry;
            }
            catch (IOException)
            {
                hasRetryableIo = true;
                if (previousSnapshot is not null && previousSnapshot.TryGetValue(topDir, out var prevIo))
                {
                    candidates.Add(new CandidateEntry(prevIo, prevIo.NewestWriteUtc, false));
                    nextSnapshot[topDir] = prevIo;
                }
            }
            catch (UnauthorizedAccessException)
            {
                AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, topDir, name,
                    MusicSourceProviderStatus.ManifestInvalid, "Access denied while reading plugin folder.");
            }
            catch (InvalidDataException)
            {
                AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, topDir, name,
                    MusicSourceProviderStatus.ManifestInvalid, "Invalid package file or path.");
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                AddDiagnosticCandidate(candidates, nextSnapshot, previousSnapshot, topDir, name,
                    MusicSourceProviderStatus.ManifestInvalid, "Unexpected package read failure.");
            }
        }

        return ResolveConflictsAndBuildResult(candidates, nextSnapshot, previousSnapshot, hasRetryableIo);
    }

    private SourcePluginScanResult ResolveConflictsAndBuildResult(
        List<CandidateEntry> candidates,
        Dictionary<string, ScannedSourcePluginEntry> nextSnapshot,
        IReadOnlyDictionary<string, ScannedSourcePluginEntry>? previousSnapshot,
        bool hasRetryableIo)
    {
        // A transient package read may retain an old snapshot, but never bypass a new quarantine.
        if (hasRetryableIo)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var prior = candidates[i];
                var effective = ApplyQuarantineCheck(prior.Entry);
                if (ReferenceEquals(effective, prior.Entry)) continue;
                candidates[i] = new(effective, prior.NewestWriteUtc, true);
                nextSnapshot[effective.FolderPath] = effective;
            }
        }

        var finalDescriptors = new List<MusicSourceProviderDescriptor>(candidates.Count);
        var payloads = new Dictionary<string, CompiledSourcePluginPayload>(StringComparer.OrdinalIgnoreCase);
        var changedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in candidates.GroupBy(c => c.Entry.Descriptor.Id, StringComparer.OrdinalIgnoreCase))
        {
            var list = group.ToList();
            if (list.Count == 1)
            {
                var item = list[0].Entry;
                bool promoted = item.WasDuplicateLoser;
                if (promoted) nextSnapshot[item.FolderPath] = item with { WasDuplicateLoser = false };
                finalDescriptors.Add(item.Descriptor);
                if (item.Descriptor.Status == MusicSourceProviderStatus.Ready && item.Payload is not null)
                    payloads[item.Descriptor.Id] = item.Payload;
                if (list[0].Changed || promoted) changedIds.Add(item.Descriptor.Id);
                continue;
            }

            var ordered = list
                .OrderByDescending(c => string.Equals(Path.GetFileName(c.Entry.FolderPath), c.Entry.Descriptor.Id, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c.Entry.Descriptor.Status == MusicSourceProviderStatus.Ready)
                .ThenByDescending(c => c.NewestWriteUtc)
                .ThenBy(c => c.Entry.FolderPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var winner = ordered[0];
            bool winnerPromoted = winner.Entry.WasDuplicateLoser;
            if (winnerPromoted) nextSnapshot[winner.Entry.FolderPath] = winner.Entry with { WasDuplicateLoser = false };
            finalDescriptors.Add(winner.Entry.Descriptor);
            if (winner.Entry.Descriptor.Status == MusicSourceProviderStatus.Ready && winner.Entry.Payload is not null)
                payloads[winner.Entry.Descriptor.Id] = winner.Entry.Payload;
            if (winner.Changed || winnerPromoted) changedIds.Add(winner.Entry.Descriptor.Id);

            for (int i = 1; i < ordered.Count; i++)
            {
                var loser = ordered[i].Entry;
                var dupDesc = loser.Descriptor with
                {
                    Status = MusicSourceProviderStatus.DuplicateId,
                    ErrorMessage = $"Duplicate plugin id '{loser.Descriptor.Id}'. Using folder '{Path.GetFileName(winner.Entry.FolderPath)}'."
                };
                finalDescriptors.Add(dupDesc);
                nextSnapshot[loser.FolderPath] = loser with { WasDuplicateLoser = true };
            }
        }

        if (previousSnapshot is not null)
        {
            var presentIds = new HashSet<string>(finalDescriptors.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var prev in previousSnapshot.Values)
            {
                if (!presentIds.Contains(prev.Descriptor.Id))
                    changedIds.Add(prev.Descriptor.Id);
            }
        }

        finalDescriptors.Sort((a, b) =>
        {
            int cmp = string.Compare(a.ResolveLocalizedName("en"), b.ResolveLocalizedName("en"), StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
        });

        return new SourcePluginScanResult(finalDescriptors, payloads, nextSnapshot, changedIds, hasRetryableIo);
    }

    private static bool LayoutChanged(MusicSourceProviderDescriptor previous, MusicSourceProviderDescriptor current)
    {
        if (previous.Layout is DiscoverLayout before && current.Layout is DiscoverLayout after)
            return !before.Diagnostics.SequenceEqual(after.Diagnostics);
        return (previous.Layout is null) != (current.Layout is null);
    }

    private ScannedSourcePluginEntry ApplyQuarantineCheck(ScannedSourcePluginEntry entry)
    {
        if (entry.Descriptor.Status != MusicSourceProviderStatus.Ready || quarantineStore is null)
            return entry;
        if (quarantineStore.IsQuarantined(entry.Descriptor.Id, entry.Descriptor.ExecutionHash ?? entry.Descriptor.ContentHash ?? string.Empty, out string? reason))
        {
            return entry with
            {
                Descriptor = entry.Descriptor with
                {
                    Status = MusicSourceProviderStatus.Quarantined,
                    ErrorMessage = reason ?? "Source plugin was quarantined after a previous failure."
                },
                Payload = null
            };
        }
        return entry;
    }

    private ScannedSourcePluginEntry LoadAndPreparePlugin(string pluginDir, string fingerprint,
        string[] files, CancellationToken token, out bool ioRetry)
    {
        ioRetry = false;
        string folderName = Path.GetFileName(pluginDir);
        string fallbackId = $"invalid.{SanitizeFallbackId(folderName)}";
        string rootFull = Path.GetFullPath(pluginDir);
        string rootPrefix = Path.EndsInDirectorySeparator(rootFull) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        Package package;
        try { package = Capture(pluginDir, fingerprint, files, token); }
        catch (IOException)
        {
            ioRetry = true;
            return BuildInvalidEntry(pluginDir, fingerprint, fallbackId, folderName, MusicSourceProviderStatus.ManifestInvalid, "Package busy.");
        }

        ReadOnlyMemory<byte> ui;
        SourcePluginManifest? manifest;
        try
        {
            manifest = ParseManifest(package.Manifest, out ui);
            if (manifest is null) throw new JsonException();
        }
        catch (JsonException)
        {
            return BuildInvalidEntry(pluginDir, fingerprint, fallbackId, folderName, MusicSourceProviderStatus.ManifestInvalid, "Invalid manifest.json.");
        }

        if (!SourcePluginManifestValidator.TryValidate(
                manifest,
                hostVersion,
                out var failStatus,
                out string? validationError,
                out var catalogMode,
                out string iconGlyph,
                out var permissions,
                out var capabilities,
                out var configFields))
        {
            string idForDisplay = string.IsNullOrWhiteSpace(manifest.Id) ? fallbackId : manifest.Id.Trim();
            var names = manifest.Name is { Count: > 0 }
                ? new Dictionary<string, string>(manifest.Name, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = folderName };
            var descs = manifest.Description is { Count: > 0 }
                ? new Dictionary<string, string>(manifest.Description, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var desc = new MusicSourceProviderDescriptor(
                Id: idForDisplay,
                IsBuiltIn: false,
                Status: failStatus,
                Version: manifest.Version ?? "0.0.0",
                Author: manifest.Author ?? string.Empty,
                IconGlyph: iconGlyph,
                CatalogMode: catalogMode,
                LocalizedNames: names,
                LocalizedDescriptions: descs,
                Permissions: permissions,
                Capabilities: capabilities,
                ConfigFields: configFields,
                PluginDirectory: pluginDir,
                ContentHash: null,
                ErrorMessage: manifest.SchemaVersion == 3 ? failStatus.ToString() : validationError) { SchemaVersion = manifest.SchemaVersion };
            return new ScannedSourcePluginEntry(pluginDir, fingerprint, desc, null);
        }

        string pluginId = manifest.Id!.Trim();
        var localizedNames = new Dictionary<string, string>(manifest.Name!, StringComparer.OrdinalIgnoreCase);
        var localizedDescs = manifest.Description is { Count: > 0 }
            ? new Dictionary<string, string>(manifest.Description, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string entryRel = manifest.Entry!.Trim();
        if (!TryResolveContainedFile(rootFull, rootPrefix, entryRel, out string entryPath, out string? pathError))
        {
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, iconGlyph, catalogMode,
                localizedNames, localizedDescs, permissions, capabilities, configFields,
                MusicSourceProviderStatus.ManifestInvalid, null, manifest.SchemaVersion == 3 ? "InvalidEntry" : pathError);
        }

        // Load all .js/.mjs files inside the plugin folder into memory and pre-parse them as ES Modules.
        var moduleSources = new Dictionary<string, string>(StringComparer.Ordinal);
        var preparedModules = new Dictionary<string, Prepared<Module>>(StringComparer.Ordinal);
        foreach (var (relKey, normalizedBytes) in package.Scripts)
        {
            token.ThrowIfCancellationRequested();
            string sourceText = Encoding.UTF8.GetString(normalizedBytes);
            moduleSources[relKey] = sourceText;
            try
            {
                preparedModules[relKey] = Engine.PrepareModule(sourceText, relKey);
            }
            catch (Exception ex)
            {
                return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, iconGlyph, catalogMode,
                    localizedNames, localizedDescs, permissions, capabilities, configFields,
                    MusicSourceProviderStatus.ManifestInvalid, null, manifest.SchemaVersion == 3 ? "InvalidScript" : $"Syntax error in '{relKey}': {ex.Message}");
            }
        }

        string entryKey = "/" + Path.GetRelativePath(rootFull, entryPath).Replace('\\', '/');
        if (!preparedModules.ContainsKey(entryKey))
        {
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, iconGlyph, catalogMode,
                localizedNames, localizedDescs, permissions, capabilities, configFields,
                MusicSourceProviderStatus.ManifestInvalid, null, $"Entry script '{entryRel}' was not found.");
        }

        bool schema3 = manifest.SchemaVersion == 3;
        var (contentHash, executionHash) = ComputeHashes(package, pluginId, entryKey, schema3, !ui.IsEmpty);
        var exportedNames = CollectModuleExports(entryKey, preparedModules);
        if ((capabilities.EffectiveOnDemand.Suggest && !exportedNames.Contains("suggest")) ||
            (schema3 && (!CheckExports(exportedNames, ref capabilities) || !ReferencesExist(preparedModules))))
        {
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, iconGlyph, catalogMode,
                localizedNames, localizedDescs, permissions, capabilities, configFields,
                MusicSourceProviderStatus.ManifestInvalid, contentHash, "Missing required export.");
        }
        DiscoverLayout? layout;
        try { layout = schema3 ? CompileUi(ui, package, capabilities.EffectiveOnDemand, exportedNames) : null; }
        catch (InvalidDataException)
        {
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, iconGlyph, catalogMode,
                localizedNames, localizedDescs, permissions, capabilities, configFields,
                MusicSourceProviderStatus.ManifestInvalid, contentHash, "InvalidLayoutPath");
        }
        var descriptor = new MusicSourceProviderDescriptor(
            Id: pluginId,
            IsBuiltIn: false,
            Status: MusicSourceProviderStatus.Ready,
            Version: manifest.Version ?? "1.0.0",
            Author: manifest.Author ?? string.Empty,
            IconGlyph: iconGlyph,
            CatalogMode: catalogMode,
            LocalizedNames: localizedNames.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            LocalizedDescriptions: localizedDescs.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            Permissions: permissions with
            {
                Hosts = Array.AsReadOnly(permissions.Hosts.ToArray()),
                AllowedMediaHeaders = Array.AsReadOnly(permissions.AllowedMediaHeaders.ToArray())
            },
            Capabilities: capabilities,
            ConfigFields: configFields.AsReadOnly(),
            PluginDirectory: pluginDir,
            ContentHash: contentHash,
            ErrorMessage: null)
        {
            SchemaVersion = manifest.SchemaVersion,
            ExecutionHash = schema3 ? executionHash : null,
            Layout = layout
        };

        if (!schema3) quarantineStore?.RecognizeLegacy(pluginId, contentHash, executionHash);
        var payload = new CompiledSourcePluginPayload(descriptor, entryKey, moduleSources.ToFrozenDictionary(),
            preparedModules.ToFrozenDictionary(), exportedNames.ToFrozenSet());
        return ApplyQuarantineCheck(new ScannedSourcePluginEntry(pluginDir, fingerprint, descriptor, payload,
            LegacyExecutionHash: schema3 ? null : executionHash));
    }

    // Resolve static imports and re-exports against exactly the modules captured in this scan.
    private static bool ReferencesExist(IReadOnlyDictionary<string, Prepared<Module>> modules)
    {
        foreach (var (key, prepared) in modules)
        {
            foreach (var statement in prepared.Program!.Body)
            {
                var relative = statement switch
                {
                    ImportDeclaration import => import.Source.Value,
                    ExportNamedDeclaration named => named.Source?.Value,
                    ExportAllDeclaration all => all.Source.Value,
                    _ => null
                };
                if (relative is not null && !InMemoryPluginModuleLoader.TryResolveModuleKey(modules, key, relative, out _))
                    return false;
            }
        }
        return true;
    }

    internal static HashSet<string> CollectModuleExports(
        string entryKey,
        IReadOnlyDictionary<string, Prepared<Module>> preparedModules)
    {
        var exports = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        CollectRecursive(entryKey, includeDefault: true);
        return exports;

        void CollectRecursive(string moduleKey, bool includeDefault)
        {
            if (!visited.Add(moduleKey)) return;
            if (!preparedModules.TryGetValue(moduleKey, out var prepared) || prepared.Program is not { } module)
                return;

            foreach (var stmt in module.Body)
            {
                switch (stmt)
                {
                    case ExportDefaultDeclaration when includeDefault:
                        exports.Add("default");
                        break;
                    case ExportNamedDeclaration named:
                        if (named.Declaration is FunctionDeclaration { Id.Name: { Length: > 0 } fnName })
                            exports.Add(fnName);
                        else if (named.Declaration is ClassDeclaration { Id.Name: { Length: > 0 } clsName })
                            exports.Add(clsName);
                        else if (named.Declaration is VariableDeclaration varDecl)
                        {
                            foreach (var decl in varDecl.Declarations)
                                CollectBindingIdentifiers(decl.Id, exports);
                        }
                        foreach (var spec in named.Specifiers)
                        {
                            string? exportedName = TryReadExportName(spec.Exported);
                            if (!string.IsNullOrEmpty(exportedName) && (includeDefault || exportedName != "default"))
                                exports.Add(exportedName);
                        }
                        break;
                    case ExportAllDeclaration star:
                        string? nsName = TryReadExportName(star.Exported);
                        if (!string.IsNullOrEmpty(nsName))
                        {
                            if (includeDefault || nsName != "default") exports.Add(nsName);
                        }
                        else if (star.Source is { Value: { Length: > 0 } targetSpec } &&
                            InMemoryPluginModuleLoader.TryResolveModuleKey(preparedModules, moduleKey, targetSpec, out string targetKey))
                        {
                            CollectRecursive(targetKey, includeDefault: false);
                        }
                        break;
                }
            }
        }

        static string? TryReadExportName(Expression? expr) => expr switch
        {
            Identifier id => id.Name,
            StringLiteral str => str.Value,
            _ => null
        };

        static void CollectBindingIdentifiers(Node? pattern, HashSet<string> target)
        {
            switch (pattern)
            {
                case Identifier id when !string.IsNullOrEmpty(id.Name):
                    target.Add(id.Name);
                    break;
                case AssignmentPattern assign:
                    CollectBindingIdentifiers(assign.Left, target);
                    break;
                case RestElement rest:
                    CollectBindingIdentifiers(rest.Argument, target);
                    break;
                case ArrayPattern arr:
                    foreach (var el in arr.Elements)
                        CollectBindingIdentifiers(el, target);
                    break;
                case ObjectPattern obj:
                    foreach (var prop in obj.Properties)
                    {
                        if (prop is Property p) CollectBindingIdentifiers(p.Value, target);
                        else if (prop is RestElement r) CollectBindingIdentifiers(r.Argument, target);
                    }
                    break;
            }
        }
    }

    private static ScannedSourcePluginEntry BuildEntryWithMeta(
        string pluginDir,
        string fingerprint,
        string pluginId,
        SourcePluginManifest manifest,
        string iconGlyph,
        SourceCatalogMode catalogMode,
        Dictionary<string, string> names,
        Dictionary<string, string> descs,
        MusicSourcePermissions permissions,
        MusicSourceProviderCapabilities capabilities,
        List<SourceConfigFieldDefinition> configFields,
        MusicSourceProviderStatus status,
        string? contentHash,
        string? error)
    {
        var desc = new MusicSourceProviderDescriptor(
            Id: pluginId,
            IsBuiltIn: false,
            Status: status,
            Version: manifest.Version ?? "0.0.0",
            Author: manifest.Author ?? string.Empty,
            IconGlyph: iconGlyph,
            CatalogMode: catalogMode,
            LocalizedNames: names,
            LocalizedDescriptions: descs,
            Permissions: permissions,
            Capabilities: capabilities,
            ConfigFields: configFields,
            PluginDirectory: pluginDir,
            ContentHash: contentHash,
            ErrorMessage: error) { SchemaVersion = manifest.SchemaVersion };
        return new ScannedSourcePluginEntry(pluginDir, fingerprint, desc, null);
    }

    private static ScannedSourcePluginEntry BuildInvalidEntry(
        string pluginDir,
        string fingerprint,
        string id,
        string displayName,
        MusicSourceProviderStatus status,
        string error)
    {
        var desc = new MusicSourceProviderDescriptor(
            Id: id,
            IsBuiltIn: false,
            Status: status,
            Version: "0.0.0",
            Author: string.Empty,
            IconGlyph: SourcePluginManifestValidator.DefaultIconGlyph,
            CatalogMode: SourceCatalogMode.Catalog,
            LocalizedNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = displayName },
            LocalizedDescriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Permissions: MusicSourcePermissions.UserServerDefault,
            Capabilities: new MusicSourceProviderCapabilities(),
            ConfigFields: [],
            PluginDirectory: pluginDir,
            ContentHash: null,
            ErrorMessage: error);
        return new ScannedSourcePluginEntry(pluginDir, fingerprint, desc, null);
    }

    private static void AddDiagnosticCandidate(
        List<CandidateEntry> candidates,
        Dictionary<string, ScannedSourcePluginEntry> nextSnapshot,
        IReadOnlyDictionary<string, ScannedSourcePluginEntry>? previousSnapshot,
        string folderPath,
        string folderName,
        MusicSourceProviderStatus status,
        string error)
    {
        string id = $"invalid.{SanitizeFallbackId(folderName)}";
        string fp = $"{(int)status}:{error}";
        var entry = BuildInvalidEntry(folderPath, fp, id, folderName, status, error) with { IsDiagnostic = true };
        bool changed = previousSnapshot is null ||
            !previousSnapshot.TryGetValue(folderPath, out var prev) ||
            !prev.IsDiagnostic ||
            !string.Equals(prev.Fingerprint, fp, StringComparison.Ordinal);
        candidates.Add(new CandidateEntry(entry, DateTime.MinValue, changed));
        nextSnapshot[folderPath] = entry;
    }

    private static string? ResolvePluginRoot(string topDir, out bool hasLooseJs)
    {
        hasLooseJs = false;
        if (File.Exists(Path.Combine(topDir, "manifest.json"))) return topDir;
        try
        {
            var children = Directory.GetDirectories(topDir)
                .Where(d => !ShouldIgnoreDirectory(Path.GetFileName(d)))
                .ToArray();
            if (children.Length == 1 && !IsReparsePoint(children[0]) && File.Exists(Path.Combine(children[0], "manifest.json")))
                return children[0];
            hasLooseJs = Directory.EnumerateFiles(topDir, "*.js", SearchOption.TopDirectoryOnly).Any() ||
                         Directory.EnumerateFiles(topDir, "*.mjs", SearchOption.TopDirectoryOnly).Any();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static string ComputeDirectoryFingerprint(
        string pluginDir,
        out int fileCount,
        out long totalBytes,
        out DateTime newestWriteUtc,
        out bool hasReparsePoint,
        out bool error,
        out string[] files)
    {
        files = [];
        fileCount = 0;
        totalBytes = 0;
        newestWriteUtc = DateTime.MinValue;
        hasReparsePoint = false;
        error = false;
        try
        {
            var records = new List<(string Rel, long Length, long Ticks)>(MaxFilesPerPlugin);
            var dirs = new Stack<string>();
            int dirCount = 0;
            dirs.Push(pluginDir);
            while (dirs.Count > 0)
            {
                string currentDir = dirs.Pop();
                if (IsReparsePoint(currentDir))
                {
                    hasReparsePoint = true;
                    return string.Empty;
                }
                foreach (string path in Directory.EnumerateFiles(currentDir, "*", SearchOption.TopDirectoryOnly))
                {
                    if (IsReparsePoint(path)) { hasReparsePoint = true; return string.Empty; }
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    fileCount++;
                    totalBytes += info.Length;
                    if (fileCount > MaxFilesPerPlugin || totalBytes > MaxTotalBytesPerPlugin) return string.Empty;
                    if (info.LastWriteTimeUtc > newestWriteUtc) newestWriteUtc = info.LastWriteTimeUtc;
                    records.Add((Path.GetRelativePath(pluginDir, path), info.Length, info.LastWriteTimeUtc.Ticks));
                }
                foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", SearchOption.TopDirectoryOnly))
                {
                    if (IsReparsePoint(subDir)) { hasReparsePoint = true; return string.Empty; }
                    dirCount++;
                    if (dirCount > MaxDirsPerPlugin) { fileCount = MaxFilesPerPlugin + 1; return string.Empty; }
                    dirs.Push(subDir);
                }
            }
            records.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Rel, b.Rel));
            files = records.Select(static file => file.Rel).ToArray();
            var sb = new StringBuilder(512);
            foreach (var rec in records)
                sb.Append(rec.Rel).Append('|').Append(rec.Length).Append('|').Append(rec.Ticks).Append('\n');
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }
        catch (IOException) { error = true; return string.Empty; }
        catch (UnauthorizedAccessException) { error = true; return string.Empty; }
    }

    private static bool TryResolveContainedFile(string rootFull, string rootPrefix, string relativePath, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            error = $"Path '{relativePath}' must be relative to the plugin folder.";
            return false;
        }
        try
        {
            string combined = Path.GetFullPath(Path.Combine(rootFull, relativePath));
            if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Path '{relativePath}' escapes the plugin folder.";
                return false;
            }
            fullPath = combined;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid path '{relativePath}': {ex.Message}";
            return false;
        }
    }

    private static bool ShouldIgnoreDirectory(string name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.StartsWith('.') ||
        string.Equals(name, "__MACOSX", StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static bool HasReparsePointInPath(string rootFull, string targetFull)
    {
        string? current = targetFull;
        while (!string.IsNullOrEmpty(current))
        {
            if (IsReparsePoint(current)) return true;
            if (string.Equals(current, rootFull, StringComparison.OrdinalIgnoreCase)) break;
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    private static byte[] NormalizeSourceTextBytes(byte[] raw)
    {
        string text = Encoding.UTF8.GetString(StripUtf8Bom(raw));
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return Encoding.UTF8.GetBytes(text);
    }

    private static string SanitizeFallbackId(string folderName)
    {
        var sb = new StringBuilder(folderName.Length);
        foreach (char c in folderName.ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    private sealed record CandidateEntry(ScannedSourcePluginEntry Entry, DateTime NewestWriteUtc, bool Changed);
}
