using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using static WinUIMusicPlayer.Services.Automation.SettingsJson;

namespace WinUIMusicPlayer.Services.Automation;

// 只读取已保存的配置。播放器启动时的修复、迁移和写回逻辑不能用于自动化查询。
internal static class SavedSettings
{
    private static readonly JsonElement Null = JsonElement.Parse("null");
    private const int Limit = 8 * 1024 * 1024;
    private const string General = "Settings.json";
    private const string Audio = "AudioSettings.json";
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 64 };

    internal static string DirectoryFor(string local)
    {
        string? library = LibraryLocation.ForUser(local).Documents;
        if (library == null) return local;
        string path = Path.Combine(Path.GetDirectoryName(library)!, "Settings");
        LibraryLocation.IsLocalFile(path, local);
        if (!Directory.Exists(path) && LibraryLocation.IsLocalFile(Path.Combine(local, General), local)) return local;
        return path;
    }

    internal static JsonDocument? Read(string local, string name)
    {
        if (name is not (General or Audio or "AudioCorrections.json" or "ConvolutionCurves.json"))
            throw new InvalidDataException("invalid_arguments");
        return Load(Path.Combine(DirectoryFor(local), name), local, out _, out _);
    }

    private static JsonDocument? Load(string path, string local, out string? stamp, out string? hash)
    {
        stamp = hash = null;
        if (!LibraryLocation.IsLocalFile(path, local)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        stamp = AutomationIdentity.Stamp(file, path);
        if (file.Length > Limit) throw new InvalidDataException("too_large");
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
        file.ReadExactly(bytes);
        hash = Convert.ToHexString(SHA256.HashData(bytes));
        try
        {
            int offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            var document = JsonDocument.Parse(bytes.AsMemory(offset), Options);
            var expected = Path.GetFileName(path) == "ConvolutionCurves.json" ? JsonValueKind.Array : JsonValueKind.Object;
            if (document.RootElement.ValueKind == expected) return document;
            document.Dispose();
        }
        catch (JsonException) { }
        throw new InvalidDataException("invalid_data");
    }

    private static JsonDocument? TryLoad(string local, string name, out string? reason)
    {
        try
        {
            var file = Read(local, name);
            reason = file == null ? "not_saved" : null;
            return file;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            reason = ex is InvalidDataException ? "invalid_data" : "unreadable";
            return null;
        }
    }

    internal static Reply Execute(SettingsCommand command, string local, Action? verify, CancellationToken token)
    {
        SettingDefinition[] specs = command.Values != null ? command.Values.Keys.Select(SettingsSchema.Lookup).ToArray() :
            command.Keys != null ? command.Keys.Select(SettingsSchema.Lookup).ToArray() :
            SettingsSchema.All.Where(s => command.Category == null || s.Category == command.Category).ToArray();
        token.ThrowIfCancellationRequested();
        if (command.Writes)
        {
            var blocked = specs.Where(s => !s.Writable).Select(s => s.Key).ToArray();
            if (blocked.Length > 0) return new("online_required", Settings: new(command.Action, BlockingKeys: blocked));
            return Change(command, specs, local, verify ?? throw new UnauthorizedAccessException(), token);
        }

        bool needsAudio = specs.Any(s => s.Category is "audio" or "dsp");
        string? audioError = null;
        using var audio = needsAudio ? TryLoad(local, Audio, out audioError) : null;
        using var general = TryLoad(local, General, out string? generalError);
        JsonElement preferences = default;
        if (audio != null)
        {
            var data = audio.RootElement;
            if (!data.TryGetProperty("SchemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out int version) || version != 1) audioError = "unsupported_version";
            else if (!data.TryGetProperty("Revision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt64(out long n) || n < 1 ||
                !data.TryGetProperty("Preferences", out preferences) || preferences.ValueKind != JsonValueKind.Object)
                audioError = "invalid_data";
        }
        // 旧版未拆分音频设置时仅显示真实存在的旧字段，不套用新版本默认值。
        bool legacy = audioError == "not_saved" && general != null;
        List<SettingItem> items = new(specs.Length);
        foreach (var spec in specs)
        {
            token.ThrowIfCancellationRequested();
            bool separate = spec.Category is "audio" or "dsp" && !legacy;
            string? reason = spec.Property == "" ? "live_only" : separate ? audioError : generalError;
            JsonElement value = Null;
            if (reason == null)
            {
                JsonElement root = separate ? preferences : general!.RootElement;
                if (!TryValue(spec, root, out value, out reason)) value = Null;
            }
            items.Add(spec.Describe(value, null, true, reason));
        }
        return new("ok", Settings: new(command.Action, Items: items, View: "saved"));
    }

    private static bool TryValue(SettingDefinition spec, JsonElement root, out JsonElement value, out string? reason)
    {
        value = default;
        reason = "not_saved";
        JsonElement settings = root;
        foreach (string key in spec.Property.Split('.'))
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var property)) return false;
            root = property;
        }
        if (root.ValueKind == JsonValueKind.Null && spec.Property is "IsAutoArtistImageEnabled" or
            "AutoHideDesktopLyricsFloatingOnPlayingDetail" or "AutoHideDesktopLyricsTaskbarOnPlayingDetail") return false;
        reason = "invalid_data";
        var kind = root.ValueKind;
        if (spec.Type == "enum")
        {
            var list = spec.AllowedValues!;
            string? text = null;
            if (kind == JsonValueKind.Number && root.TryGetInt32(out int index))
            {
                if (spec.Key == "appearance.backgroundShader") index = index switch { 4 or 6 => 0, 5 => 4, _ => index };
                if ((uint)index < (uint)list.Length) text = list[index];
            }
            if (kind == JsonValueKind.String) text = root.GetString();
            if (spec.Key == "general.defaultPlayList" && text == "folder") text = "song";
            if (spec.Key == "general.defaultEntry" && text == "MusicBrowse" &&
                settings.TryGetProperty("DefualtPlayList", out var legacy) && legacy.ValueKind == JsonValueKind.String &&
                legacy.GetString() == "folder") text = "Folders";
            if (text == null || !list.Contains(text)) return false;
            value = ToElement(text);
        }
        else if (spec.Type == "color")
        {
            if (kind != JsonValueKind.Number || !root.TryGetUInt32(out uint color)) return false;
            value = ToElement(spec.Property.EndsWith("Rgb", StringComparison.Ordinal) ? $"#{color & 0xffffff:X6}" : $"#{color:X8}");
        }
        else
        {
            bool valid = spec.Type switch
            {
                "bool" => kind is JsonValueKind.True or JsonValueKind.False,
                "int" => kind == JsonValueKind.Number && root.TryGetInt32(out _),
                "number" => kind == JsonValueKind.Number && root.TryGetDouble(out double n) && double.IsFinite(n),
                "string" or "font" => kind == JsonValueKind.String && root.GetString() is { Length: <= 256 } text && !text.Any(char.IsControl),
                _ => false
            };
            if (!valid) return false;
            value = root.Clone();
        }
        reason = null;
        return true;
    }

    private static Reply Change(SettingsCommand command, SettingDefinition[] specs, string local, Action verify, CancellationToken token)
    {
        string path = Path.Combine(DirectoryFor(local), General);
        using var document = Load(path, local, out var stamp, out var hash);
        var root = document?.RootElement ?? JsonElement.Parse("{}");
        var updates = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var changes = new List<SettingChange>(specs.Length);
        if (root.TryGetProperty("SchemaVersion", out _)) throw new InvalidDataException("unsupported_version");
        foreach (var spec in SettingsSchema.All)
        {
            if (spec.Category is "dsp" or "audio" || spec.Property.Length == 0) continue;
            if (!TryValue(spec, root, out _, out var reason) && reason == "invalid_data")
                throw new InvalidDataException("invalid_data");
        }
        foreach (var spec in specs)
        {
            var original = TryValue(spec, root, out var saved, out _) ? saved :
                document != null && spec.Key == "general.defaultEntry" ? ToElement("AddFolder") : spec.DefaultValue;
            var candidate = command.Values == null ? spec.DefaultValue : command.Values[spec.Key];
            if (candidate.ValueKind != JsonValueKind.String) throw new InvalidDataException("invalid_arguments");
            string? canonical = Array.Find(spec.AllowedValues!, v => string.Equals(v, candidate.GetString(), StringComparison.OrdinalIgnoreCase));
            if (canonical == null) throw new InvalidDataException("invalid_arguments");
            var next = ToElement(canonical);
            bool changed = !ElementsEqual(next, original);
            changes.Add(new(spec.Key, original, next, changed, true));
            if (changed) updates.Add(spec.Property, next);
        }
        if (!command.Mutates || updates.Count == 0)
            return new("ok", Settings: new(command.Action, command.DryRun == true, Changes: changes, Persisted: false,
                View: "saved", EffectiveAt: "next_start"), Revision: hash);
        if (root.TryGetProperty("DefualtPlayList", out var oldList) && oldList.GetString() == "folder")
        {
            // 两个旧值共同表示文件夹入口。只改一个键时仍要保留另一个键的启动语义。
            updates.TryAdd("DefualtPlayList", ToElement("song"));
            if (root.TryGetProperty("DefualtEntry", out var oldEntry) && oldEntry.GetString() == "MusicBrowse")
                updates.TryAdd("DefualtEntry", ToElement("Folders"));
        }
        if (document == null) updates.TryAdd("DefualtEntry", ToElement("Home"));
        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var field in root.EnumerateObject())
                if (!updates.ContainsKey(field.Name)) field.WriteTo(writer);
            foreach (var pair in updates)
            {
                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        if (memory.Length > Limit) throw new InvalidDataException("too_large");
        var bytes = memory.GetBuffer().AsSpan(0, (int)memory.Length);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        verify();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            LibraryLocation.IsLocalFile(temp, local);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            using var check = Load(temp, local, out var tempStamp, out var tempHash);
            if (check == null || tempHash != digest || tempStamp == null) throw new InvalidDataException("storage_error");
            verify();
            using var current = Load(path, local, out var currentStamp, out var currentHash);
            if (currentHash != hash || currentStamp != stamp) throw new InvalidDataException("file_changed");
            // ReplaceFileW requires write access to the replacement, so finish reading before publication.
            using (var prepared = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (AutomationIdentity.Stamp(prepared, temp) != tempStamp ||
                    !Convert.ToHexString(SHA256.HashData(prepared)).Equals(digest, StringComparison.Ordinal))
                    throw new InvalidDataException("file_changed");
            }
            token.ThrowIfCancellationRequested();
            if (current == null) File.Move(temp, path);
            else File.Replace(temp, path, null);
            created = false;
            return new("ok", Revision: digest, Settings: new(command.Action, false, Changes: changes,
                Persisted: true, View: "saved", EffectiveAt: "next_start"));
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
