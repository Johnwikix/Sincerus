#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices.WindowsRuntime;
using AnimatedWin2dControls.Background;
using AnimatedWin2dControls.Background.Hlsl;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace WinUIMusicPlayer.Services.Shaders;

public sealed record ScannedShaderEntry(
    string FolderPath,
    string Fingerprint,
    BackgroundShaderDescriptor Descriptor,
    CompiledShaderPluginPayload? Payload);

public sealed record ShaderDirectoryScanResult(
    IReadOnlyList<BackgroundShaderDescriptor> Descriptors,
    IReadOnlyDictionary<string, CompiledShaderPluginPayload> CompiledPayloads,
    IReadOnlyDictionary<string, ScannedShaderEntry> SnapshotByFolder,
    IReadOnlySet<string> ChangedOrReloadedIds,
    bool HasRetryableIoErrors);

/// <summary>
/// 纯目录扫描与校验器：支持一层防套娃解压识别、零文件锁内存读取、增量指纹复用、
/// 路径穿越/符号链接拦截、资源限额校验与重复 ID 裁决。
/// </summary>
public sealed class ShaderDirectoryScanner
{
    public const int MaxPluginFolders = 128;
    public const int MaxFilesPerPlugin = 32;
    public const long MaxTotalBytesPerPlugin = 16L * 1024 * 1024;
    public const int MaxManifestBytes = 256 * 1024;
    public const int MaxShaderBytes = D2DShaderCompiler.MaxShaderFileBytes;
    public const int MaxBytecodeBytes = 4 * 1024 * 1024;
    public const int MaxTextureBytes = 4 * 1024 * 1024;
    public const int MaxTextureDimension = 2048;

    private readonly Version _hostVersion;
    private readonly ShaderBytecodeCache? _bytecodeCache;
    private readonly ShaderQuarantineStore? _quarantineStore;

    public ShaderDirectoryScanner(
        Version hostVersion,
        ShaderBytecodeCache? bytecodeCache = null,
        ShaderQuarantineStore? quarantineStore = null)
    {
        _hostVersion = hostVersion;
        _bytecodeCache = bytecodeCache;
        _quarantineStore = quarantineStore;
    }

    public ShaderDirectoryScanResult Scan(
        string rootDirectory,
        IReadOnlyDictionary<string, ScannedShaderEntry>? previousSnapshot = null)
    {
        var nextSnapshot = new Dictionary<string, ScannedShaderEntry>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<CandidateEntry>();
        bool hasRetryableIo = false;

        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return new ShaderDirectoryScanResult([], new Dictionary<string, CompiledShaderPluginPayload>(), nextSnapshot, new HashSet<string>(), false);
        }

        string[] topDirs;
        try
        {
            topDirs = Directory.GetDirectories(rootDirectory);
        }
        catch (IOException)
        {
            return new ShaderDirectoryScanResult([], new Dictionary<string, CompiledShaderPluginPayload>(), previousSnapshot is null ? nextSnapshot : new Dictionary<string, ScannedShaderEntry>(previousSnapshot, StringComparer.OrdinalIgnoreCase), new HashSet<string>(), true);
        }
        catch (UnauthorizedAccessException)
        {
            return new ShaderDirectoryScanResult([], new Dictionary<string, CompiledShaderPluginPayload>(), nextSnapshot, new HashSet<string>(), false);
        }

        Array.Sort(topDirs, StringComparer.OrdinalIgnoreCase);
        int scanned = 0;

        foreach (string topDir in topDirs)
        {
            if (scanned >= MaxPluginFolders)
                break;

            string name = Path.GetFileName(topDir);
            if (ShouldIgnoreDirectory(name))
                continue;

            try
            {
                if (IsReparsePoint(topDir))
                {
                    candidates.Add(CreateDiagnosticCandidate(topDir, name, BackgroundShaderStatus.ManifestInvalid, "Symlink/junction plugin folders are not permitted."));
                    scanned++;
                    continue;
                }

                string? resolvedDir = ResolvePluginRoot(topDir, out bool hasLooseHlsl);
                if (resolvedDir is null)
                {
                    if (hasLooseHlsl)
                    {
                        candidates.Add(CreateDiagnosticCandidate(topDir, name, BackgroundShaderStatus.ManifestInvalid, "Missing manifest.json in shader folder."));
                        scanned++;
                    }
                    continue;
                }

                scanned++;
                if (IsReparsePoint(resolvedDir))
                {
                    candidates.Add(CreateDiagnosticCandidate(resolvedDir, Path.GetFileName(resolvedDir), BackgroundShaderStatus.ManifestInvalid, "Symlink/junction plugin folders are not permitted."));
                    continue;
                }

                string fingerprint = ComputeDirectoryFingerprint(resolvedDir, out int fileCount, out long totalBytes, out DateTime newestWriteUtc, out bool fpError);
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
                    candidates.Add(CreateDiagnosticCandidate(resolvedDir, Path.GetFileName(resolvedDir), BackgroundShaderStatus.ManifestInvalid, $"Folder contains too many files ({fileCount}/{MaxFilesPerPlugin})."));
                    continue;
                }

                if (totalBytes > MaxTotalBytesPerPlugin)
                {
                    candidates.Add(CreateDiagnosticCandidate(resolvedDir, Path.GetFileName(resolvedDir), BackgroundShaderStatus.ManifestInvalid, $"Folder exceeds maximum size ({MaxTotalBytesPerPlugin / (1024 * 1024)} MB)."));
                    continue;
                }

                if (previousSnapshot is not null &&
                    previousSnapshot.TryGetValue(resolvedDir, out var cached) &&
                    string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    var effective = ApplyQuarantineCheck(cached);
                    bool statusChanged = effective.Descriptor.Status != cached.Descriptor.Status;
                    candidates.Add(new CandidateEntry(effective, newestWriteUtc, statusChanged));
                    nextSnapshot[resolvedDir] = effective;
                    continue;
                }

                var scannedEntry = LoadAndCompilePlugin(resolvedDir, fingerprint, out bool ioRetry);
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

                bool wasPreviouslyReady = previousSnapshot is not null &&
                    previousSnapshot.TryGetValue(resolvedDir, out var oldEntry) &&
                    oldEntry.Descriptor.Status == BackgroundShaderStatus.Ready;
                bool changed = previousSnapshot is null ||
                    !previousSnapshot.TryGetValue(resolvedDir, out var prevEntry) ||
                    !string.Equals(prevEntry.Fingerprint, scannedEntry.Fingerprint, StringComparison.Ordinal) ||
                    prevEntry.Descriptor.Status != scannedEntry.Descriptor.Status ||
                    (!wasPreviouslyReady && scannedEntry.Descriptor.Status == BackgroundShaderStatus.Ready);

                candidates.Add(new CandidateEntry(scannedEntry, newestWriteUtc, changed));
                nextSnapshot[resolvedDir] = scannedEntry;
            }
            catch (IOException)
            {
                hasRetryableIo = true;
            }
            catch (UnauthorizedAccessException)
            {
                candidates.Add(CreateDiagnosticCandidate(topDir, name, BackgroundShaderStatus.ManifestInvalid, "Access denied while reading plugin folder."));
            }
        }

        return ResolveConflictsAndBuildResult(candidates, nextSnapshot, previousSnapshot, hasRetryableIo);
    }

    private ShaderDirectoryScanResult ResolveConflictsAndBuildResult(
        List<CandidateEntry> candidates,
        Dictionary<string, ScannedShaderEntry> nextSnapshot,
        IReadOnlyDictionary<string, ScannedShaderEntry>? previousSnapshot,
        bool hasRetryableIo)
    {
        var finalDescriptors = new List<BackgroundShaderDescriptor>(candidates.Count);
        var payloads = new Dictionary<string, CompiledShaderPluginPayload>(StringComparer.OrdinalIgnoreCase);
        var changedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var groups = candidates.GroupBy(c => c.Entry.Descriptor.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var list = group.ToList();
            if (list.Count == 1)
            {
                var item = list[0].Entry;
                finalDescriptors.Add(item.Descriptor);
                if (item.Descriptor.Status == BackgroundShaderStatus.Ready && item.Payload is not null)
                    payloads[item.Descriptor.Id] = item.Payload;
                if (list[0].Changed)
                    changedIds.Add(item.Descriptor.Id);
                continue;
            }

            // Duplicate id裁决：文件夹名精确匹配优先，其次最新修改时间优先。
            var ordered = list
                .OrderByDescending(c => string.Equals(Path.GetFileName(c.Entry.FolderPath), c.Entry.Descriptor.Id, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c.Entry.Descriptor.Status == BackgroundShaderStatus.Ready)
                .ThenByDescending(c => c.NewestWriteUtc)
                .ThenBy(c => c.Entry.FolderPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var winner = ordered[0];
            finalDescriptors.Add(winner.Entry.Descriptor);
            if (winner.Entry.Descriptor.Status == BackgroundShaderStatus.Ready && winner.Entry.Payload is not null)
                payloads[winner.Entry.Descriptor.Id] = winner.Entry.Payload;
            if (winner.Changed)
                changedIds.Add(winner.Entry.Descriptor.Id);

            for (int i = 1; i < ordered.Count; i++)
            {
                var loser = ordered[i].Entry;
                var dupDesc = loser.Descriptor with
                {
                    Status = BackgroundShaderStatus.DuplicateId,
                    ErrorMessage = $"Duplicate plugin id '{loser.Descriptor.Id}'. Using folder '{Path.GetFileName(winner.Entry.FolderPath)}'."
                };
                finalDescriptors.Add(dupDesc);
                nextSnapshot[loser.FolderPath] = loser with { Descriptor = dupDesc, Payload = null };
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

        return new ShaderDirectoryScanResult(finalDescriptors, payloads, nextSnapshot, changedIds, hasRetryableIo);
    }

    private ScannedShaderEntry ApplyQuarantineCheck(ScannedShaderEntry entry)
    {
        if (entry.Descriptor.Status != BackgroundShaderStatus.Ready || _quarantineStore is null)
            return entry;

        if (_quarantineStore.IsQuarantined(entry.Descriptor.Id, entry.Descriptor.ContentHash ?? string.Empty, out string? reason))
        {
            return entry with
            {
                Descriptor = entry.Descriptor with
                {
                    Status = BackgroundShaderStatus.Quarantined,
                    ErrorMessage = reason ?? "Shader was quarantined after a previous failure."
                },
                Payload = null
            };
        }

        return entry;
    }

    private ScannedShaderEntry LoadAndCompilePlugin(string pluginDir, string fingerprint, out bool ioRetry)
    {
        ioRetry = false;
        string folderName = Path.GetFileName(pluginDir);
        string fallbackId = $"invalid.{SanitizeFallbackId(folderName)}";
        string manifestPath = Path.Combine(pluginDir, "manifest.json");
        string rootFull = Path.GetFullPath(pluginDir);
        string rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;

        if (HasReparsePointInPath(rootFull, manifestPath))
            return BuildInvalidEntry(pluginDir, fingerprint, fallbackId, folderName, BackgroundShaderStatus.ManifestInvalid, "manifest.json must not be a symlink.");

        byte[] manifestBytes;
        try
        {
            manifestBytes = ReadAllBytesNoLock(manifestPath, MaxManifestBytes);
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            ioRetry = true;
            return BuildInvalidEntry(pluginDir, fingerprint, fallbackId, folderName, BackgroundShaderStatus.ManifestInvalid, ex.Message);
        }
        catch (Exception ex)
        {
            return BuildInvalidEntry(pluginDir, fingerprint, fallbackId, folderName, BackgroundShaderStatus.ManifestInvalid, $"Failed to read manifest.json: {ex.Message}");
        }

        ShaderPluginManifest? manifest;
        try
        {
            ReadOnlySpan<byte> jsonSpan = StripUtf8Bom(manifestBytes);
            manifest = JsonSerializer.Deserialize(jsonSpan, ShaderPluginManifestJsonContext.Default.ShaderPluginManifest);
            if (manifest is null)
                return BuildInvalidEntry(pluginDir, fingerprint, fallbackId, folderName, BackgroundShaderStatus.ManifestInvalid, "manifest.json is empty.");
        }
        catch (JsonException ex)
        {
            return BuildInvalidEntry(pluginDir, fingerprint, fallbackId, folderName, BackgroundShaderStatus.ManifestInvalid, $"Invalid JSON in manifest.json: {ex.Message}");
        }

        if (!ShaderPluginManifestValidator.TryValidate(
                manifest,
                _hostVersion,
                out var failStatus,
                out string? validationError,
                out var capabilities,
                out var renderConfig,
                out var parameters))
        {
            string idForDisplay = string.IsNullOrWhiteSpace(manifest.Id) ? fallbackId : manifest.Id.Trim();
            var names = manifest.Name is { Count: > 0 }
                ? new Dictionary<string, string>(manifest.Name, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = folderName };
            var descs = manifest.Description is { Count: > 0 }
                ? new Dictionary<string, string>(manifest.Description, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var desc = new BackgroundShaderDescriptor(
                Id: idForDisplay,
                IsBuiltIn: false,
                Status: failStatus,
                Version: manifest.Version ?? "0.0.0",
                Author: manifest.Author ?? string.Empty,
                LocalizedNames: names,
                LocalizedDescriptions: descs,
                Capabilities: capabilities,
                Render: renderConfig,
                Parameters: parameters,
                PluginDirectory: pluginDir,
                ContentHash: null,
                ErrorMessage: validationError);
            return new ScannedShaderEntry(pluginDir, fingerprint, desc, null);
        }

        string pluginId = manifest.Id!.Trim();
        var localizedNames = new Dictionary<string, string>(manifest.Name!, StringComparer.OrdinalIgnoreCase);
        var localizedDescs = manifest.Description is { Count: > 0 }
            ? new Dictionary<string, string>(manifest.Description, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string entryRel = manifest.Entry!.Trim();
        bool entryIsBytecode = string.Equals(Path.GetExtension(entryRel), ".cso", StringComparison.OrdinalIgnoreCase);
        if (!TryResolveContainedFile(rootFull, rootPrefix, entryRel, out string entryPath, out string? pathError))
        {
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                capabilities, renderConfig, parameters, BackgroundShaderStatus.ManifestInvalid, null, pathError);
        }

        byte[] entryBytes;
        try
        {
            entryBytes = ReadAllBytesNoLock(entryPath, entryIsBytecode ? MaxBytecodeBytes : MaxShaderBytes);
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            ioRetry = true;
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                capabilities, renderConfig, parameters, BackgroundShaderStatus.CompileFailed, null, ex.Message);
        }
        catch (Exception ex)
        {
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                capabilities, renderConfig, parameters, BackgroundShaderStatus.ManifestInvalid, null, $"Failed to read '{entryRel}': {ex.Message}");
        }

        // Load, validate, and decode static textures to RGBA8 on the background scanner thread (zero UI-thread blocking/locks).
        var textureBindings = new List<ShaderTextureBinding>();
        if (manifest.Textures is { Count: > 0 } texManifests)
        {
            foreach (var tex in texManifests.OrderBy(t => t.Slot))
            {
                string texRel = tex.File!.Trim();
                if (!TryResolveContainedFile(rootFull, rootPrefix, texRel, out string texPath, out string? texPathError))
                {
                    return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                        capabilities, renderConfig, parameters, BackgroundShaderStatus.ManifestInvalid, null, texPathError);
                }

                byte[] texBytes;
                try
                {
                    texBytes = ReadAllBytesNoLock(texPath, MaxTextureBytes);
                }
                catch (IOException ex) when (IsSharingViolation(ex))
                {
                    ioRetry = true;
                    return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                        capabilities, renderConfig, parameters, BackgroundShaderStatus.ManifestInvalid, null, ex.Message);
                }
                catch (Exception ex)
                {
                    return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                        capabilities, renderConfig, parameters, BackgroundShaderStatus.ManifestInvalid, null, $"Failed to read texture '{texRel}': {ex.Message}");
                }

                if (!ValidateImageDimensions(texBytes, Path.GetExtension(texPath), out string? dimError))
                {
                    return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                        capabilities, renderConfig, parameters, BackgroundShaderStatus.ManifestInvalid, null, $"Texture '{texRel}': {dimError}");
                }

                int decodedW = 0, decodedH = 0;
                byte[]? rgbaPixels = null;
                if (!TryDecodeTextureRgba8(texBytes, out decodedW, out decodedH, out rgbaPixels, out string? decodeError))
                {
                    return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                        capabilities, renderConfig, parameters, BackgroundShaderStatus.ManifestInvalid, null, $"Texture '{texRel}': {decodeError}");
                }

                bool linear = !string.Equals(tex.Filter, "nearest", StringComparison.OrdinalIgnoreCase) &&
                              !string.Equals(tex.Filter, "point", StringComparison.OrdinalIgnoreCase);
                bool wrap = string.Equals(tex.Address, "wrap", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(tex.Address, "repeat", StringComparison.OrdinalIgnoreCase);

                textureBindings.Add(new ShaderTextureBinding(tex.Slot, texRel, linear, wrap, texBytes, decodedW, decodedH, rgbaPixels));
            }
        }

        // Compute sourceCompileHash (excludes manifest.json so precompiledHash can live inside manifest.json without circularity).
        string compileSig = D2DShaderCompiler.BuildCompileSignature(capabilities, renderConfig, textureBindings, parameters);
        byte[] extraSourceBytes = ComputeExtraSourceBytes(rootFull, textureBindings);
        string sourceCompileHash = ShaderBytecodeCache.ComputeHashKey(compileSig, entryBytes, extraSourceBytes);

        // Full contentHash includes manifestBytes (for quarantine & disk cache invalidation when render/capability config changes).
        string contentHash = ShaderBytecodeCache.ComputeHashKey(compileSig, entryBytes, ComputeManifestAndExtraHash(manifestBytes, extraSourceBytes));

        // Quarantine check before compiling / activating.
        if (_quarantineStore is not null && _quarantineStore.IsQuarantined(pluginId, contentHash, out string? qReason))
        {
            return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                capabilities, renderConfig, parameters, BackgroundShaderStatus.Quarantined, contentHash,
                qReason ?? "Shader was quarantined after a previous failure.");
        }

        byte[]? bytecode;
        if (entryIsBytecode)
        {
            bytecode = entryBytes;
        }
        else
        {
            bytecode = TryLoadMatchingPrecompiledBytecode(rootFull, rootPrefix, manifest, sourceCompileHash);
            bytecode ??= _bytecodeCache?.TryLoad(contentHash);
            if (bytecode is null)
            {
                string sourceText = Encoding.UTF8.GetString(StripUtf8Bom(entryBytes));
                var compileResult = D2DShaderCompiler.Compile(
                    sourceText,
                    rootFull,
                    entryRel,
                    capabilities,
                    textureBindings,
                    parameters);
                if (!compileResult.Success || compileResult.Bytecode is null)
                {
                    return BuildEntryWithMeta(pluginDir, fingerprint, pluginId, manifest, localizedNames, localizedDescs,
                        capabilities, renderConfig, parameters, BackgroundShaderStatus.CompileFailed, contentHash,
                        compileResult.ErrorMessage ?? "Shader compilation failed.");
                }
                bytecode = compileResult.Bytecode;
                _bytecodeCache?.Save(contentHash, bytecode);
            }
        }

        var descriptor = new BackgroundShaderDescriptor(
            Id: pluginId,
            IsBuiltIn: false,
            Status: BackgroundShaderStatus.Ready,
            Version: manifest.Version ?? "1.0.0",
            Author: manifest.Author ?? string.Empty,
            LocalizedNames: localizedNames,
            LocalizedDescriptions: localizedDescs,
            Capabilities: capabilities,
            Render: renderConfig,
            Parameters: parameters,
            PluginDirectory: pluginDir,
            ContentHash: contentHash,
            ErrorMessage: null);

        var payload = new CompiledShaderPluginPayload(bytecode, textureBindings, descriptor);
        return new ScannedShaderEntry(pluginDir, fingerprint, descriptor, payload);
    }

    private static ScannedShaderEntry BuildEntryWithMeta(
        string pluginDir,
        string fingerprint,
        string pluginId,
        ShaderPluginManifest manifest,
        Dictionary<string, string> names,
        Dictionary<string, string> descs,
        BackgroundShaderCapabilities capabilities,
        BackgroundShaderRenderConfig renderConfig,
        List<ShaderParameterDefinition> parameters,
        BackgroundShaderStatus status,
        string? contentHash,
        string? error)
    {
        var desc = new BackgroundShaderDescriptor(
            Id: pluginId,
            IsBuiltIn: false,
            Status: status,
            Version: manifest.Version ?? "0.0.0",
            Author: manifest.Author ?? string.Empty,
            LocalizedNames: names,
            LocalizedDescriptions: descs,
            Capabilities: capabilities,
            Render: renderConfig,
            Parameters: parameters,
            PluginDirectory: pluginDir,
            ContentHash: contentHash,
            ErrorMessage: error);
        return new ScannedShaderEntry(pluginDir, fingerprint, desc, null);
    }

    private static ScannedShaderEntry BuildInvalidEntry(
        string pluginDir,
        string fingerprint,
        string id,
        string displayName,
        BackgroundShaderStatus status,
        string error)
    {
        var desc = new BackgroundShaderDescriptor(
            Id: id,
            IsBuiltIn: false,
            Status: status,
            Version: "0.0.0",
            Author: string.Empty,
            LocalizedNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = displayName },
            LocalizedDescriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Capabilities: BackgroundShaderCapabilities.None,
            Render: BackgroundShaderRenderConfig.Default,
            Parameters: [],
            PluginDirectory: pluginDir,
            ContentHash: null,
            ErrorMessage: error);
        return new ScannedShaderEntry(pluginDir, fingerprint, desc, null);
    }

    private static CandidateEntry CreateDiagnosticCandidate(string folderPath, string folderName, BackgroundShaderStatus status, string error)
    {
        string id = $"invalid.{SanitizeFallbackId(folderName)}";
        return new CandidateEntry(BuildInvalidEntry(folderPath, string.Empty, id, folderName, status, error), DateTime.MinValue, true);
    }

    private static string? ResolvePluginRoot(string topDir, out bool hasLooseHlsl)
    {
        hasLooseHlsl = false;
        if (File.Exists(Path.Combine(topDir, "manifest.json")))
            return topDir;

        try
        {
            var children = Directory.GetDirectories(topDir)
                .Where(d => !ShouldIgnoreDirectory(Path.GetFileName(d)))
                .ToArray();

            if (children.Length == 1 && File.Exists(Path.Combine(children[0], "manifest.json")))
                return children[0];

            hasLooseHlsl = Directory.EnumerateFiles(topDir, "*.hlsl", SearchOption.TopDirectoryOnly).Any();
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static string ComputeDirectoryFingerprint(
        string pluginDir,
        out int fileCount,
        out long totalBytes,
        out DateTime newestWriteUtc,
        out bool error)
    {
        fileCount = 0;
        totalBytes = 0;
        newestWriteUtc = DateTime.MinValue;
        error = false;

        try
        {
            var sb = new StringBuilder(512);
            var files = Directory.EnumerateFiles(pluginDir, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

            foreach (string path in files)
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;
                fileCount++;
                totalBytes += info.Length;
                if (info.LastWriteTimeUtc > newestWriteUtc)
                    newestWriteUtc = info.LastWriteTimeUtc;
                string rel = Path.GetRelativePath(pluginDir, path);
                sb.Append(rel).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }

            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }
        catch (IOException)
        {
            error = true;
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            error = true;
            return string.Empty;
        }
    }

    private static byte[]? TryLoadMatchingPrecompiledBytecode(
        string rootFull,
        string rootPrefix,
        ShaderPluginManifest manifest,
        string sourceCompileHash)
    {
        if (string.IsNullOrWhiteSpace(manifest.Precompiled) || string.IsNullOrWhiteSpace(manifest.PrecompiledHash))
            return null;
        if (!string.Equals(manifest.PrecompiledHash.Trim(), sourceCompileHash, StringComparison.OrdinalIgnoreCase))
            return null;
        if (!TryResolveContainedFile(rootFull, rootPrefix, manifest.Precompiled.Trim(), out string csoPath, out _))
            return null;
        try
        {
            byte[] cso = ReadAllBytesNoLock(csoPath, MaxBytecodeBytes);
            return cso.Length > 0 ? cso : null;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ComputeManifestAndExtraHash(byte[] manifestBytes, byte[] extraSourceBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(manifestBytes);
        hash.AppendData(extraSourceBytes);
        return hash.GetHashAndReset();
    }

    public static byte[] ComputeExtraSourceBytes(string rootDir, IReadOnlyList<ShaderTextureBinding> textures)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        // Include every .hlsli under the plugin directory so editing an included helper invalidates cache and precompiled hash.
        try
        {
            foreach (string hlsli in Directory.EnumerateFiles(rootDir, "*.hlsli", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (HasReparsePointInPath(rootDir, hlsli))
                    continue;
                byte[] bytes = ReadAllBytesNoLock(hlsli, MaxShaderBytes);
                hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(rootDir, hlsli)));
                hash.AppendData(bytes);
            }
        }
        catch
        {
        }

        foreach (var tex in textures)
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{tex.Slot}:{tex.RelativePath}"));
            if (tex.ImageBytes is { Length: > 0 } img)
                hash.AppendData(img);
        }

        return hash.GetHashAndReset();
    }

    private static bool TryDecodeTextureRgba8(byte[] imageBytes, out int width, out int height, out byte[]? pixels, out string? error)
    {
        width = 0;
        height = 0;
        pixels = null;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            stream.WriteAsync(imageBytes.AsBuffer()).AsTask().GetAwaiter().GetResult();
            stream.Seek(0);
            var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
            width = (int)decoder.PixelWidth;
            height = (int)decoder.PixelHeight;
            if (width <= 0 || height <= 0 || width > MaxTextureDimension || height > MaxTextureDimension)
            {
                error = $"Dimensions {width}x{height} exceed limit ({MaxTextureDimension}x{MaxTextureDimension}).";
                return false;
            }
            var data = decoder.GetPixelDataAsync(
                BitmapPixelFormat.Rgba8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
            pixels = data.DetachPixelData();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to decode image: {ex.Message}";
            return false;
        }
    }

    private static bool TryResolveContainedFile(
        string rootFull,
        string rootPrefix,
        string relativePath,
        out string fullPath,
        out string? error)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            error = $"Path must be relative: '{relativePath}'.";
            return false;
        }

        fullPath = Path.GetFullPath(Path.Combine(rootFull, relativePath));
        if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Path escapes plugin directory: '{relativePath}'.";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            error = $"File not found: '{relativePath}'.";
            return false;
        }

        if (HasReparsePointInPath(rootFull, fullPath))
        {
            error = $"Symlinks/reparse points are not permitted: '{relativePath}'.";
            return false;
        }

        error = null;
        return true;
    }

    private static byte[] ReadAllBytesNoLock(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        if (fs.Length > maxBytes)
            throw new InvalidDataException($"File exceeds maximum allowed size ({maxBytes} bytes).");
        int length = (int)fs.Length;
        byte[] buffer = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = fs.Read(buffer, offset, length - offset);
            if (read == 0)
                break;
            offset += read;
        }
        return offset == length ? buffer : buffer[..offset];
    }

    private static bool ShouldIgnoreDirectory(string name)
        => string.IsNullOrEmpty(name) ||
           name.StartsWith('.') ||
           string.Equals(name, "__MACOSX", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool HasReparsePointInPath(string rootDir, string filePath)
    {
        string current = filePath;
        while (true)
        {
            if (IsReparsePoint(current))
                return true;
            if (string.Equals(current, rootDir, StringComparison.OrdinalIgnoreCase))
                break;
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
        return false;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes)
        => bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    private static bool IsSharingViolation(IOException ex)
    {
        int hr = ex.HResult & 0xFFFF;
        return hr is 32 or 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
    }

    private static string SanitizeFallbackId(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '.' or '_' or '-')
                sb.Append(ch);
            else
                sb.Append('-');
        }
        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    private static bool ValidateImageDimensions(byte[] data, string ext, out string? error)
    {
        int width = 0, height = 0;
        bool parsed = ext.ToLowerInvariant() switch
        {
            ".png" => TryReadPngSize(data, out width, out height),
            ".jpg" or ".jpeg" => TryReadJpegSize(data, out width, out height),
            ".webp" => TryReadWebpSize(data, out width, out height),
            _ => false
        };

        if (!parsed)
        {
            error = "Unable to parse image header dimensions.";
            return false;
        }

        if (width <= 0 || height <= 0 || width > MaxTextureDimension || height > MaxTextureDimension)
        {
            error = $"Dimensions {width}x{height} exceed limit ({MaxTextureDimension}x{MaxTextureDimension}).";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryReadPngSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 24)
            return false;
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!data[..8].SequenceEqual(sig))
            return false;
        width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        return true;
    }

    private static bool TryReadJpegSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return false;

        int i = 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }
            while (i < data.Length && data[i] == 0xFF)
                i++;
            if (i >= data.Length)
                break;
            byte marker = data[i++];
            if (marker is 0xD9 or 0xDA)
                break;
            if (marker is 0x01 or >= 0xD0 and <= 0xD7)
                continue;
            if (i + 1 >= data.Length)
                break;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
            if (segLen < 2 || i + segLen > data.Length)
                break;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (segLen < 7)
                    return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 5, 2));
                return true;
            }
            i += segLen;
        }
        return false;
    }

    private static bool TryReadWebpSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 30 || !data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WEBP"u8))
            return false;

        var chunk = data.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8) && data.Length >= 30)
        {
            width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return true;
        }
        if (chunk.SequenceEqual("VP8 "u8) && data.Length >= 30 && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
            return true;
        }
        if (chunk.SequenceEqual("VP8L"u8) && data.Length >= 25 && data[20] == 0x2F)
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
            width = (int)(bits & 0x3FFF) + 1;
            height = (int)((bits >> 14) & 0x3FFF) + 1;
            return true;
        }
        return false;
    }

    private readonly record struct CandidateEntry(ScannedShaderEntry Entry, DateTime NewestWriteUtc, bool Changed);
}
