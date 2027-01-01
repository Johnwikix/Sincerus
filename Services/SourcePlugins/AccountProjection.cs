#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.SourcePlugins;

// Compile once per declaration. Trim oversized metadata before passing JSON to Jint.
internal sealed class AccountProjection
{
    private readonly Dictionary<string, AccountProjection> _fields = new(StringComparer.Ordinal);
    private bool _flatten;

    internal static AccountProjection Create(string[] paths, string? flatten)
    {
        var root = new AccountProjection();
        foreach (string path in paths)
        {
            var node = root;
            foreach (string part in path.Split('.'))
            {
                if (!node._fields.TryGetValue(part, out var next))
                    node._fields.Add(part, next = new());
                node = next;
            }
            node._flatten = path == flatten;
        }
        return root;
    }

    internal string Select(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        Write(writer, value);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void Write(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var row in value.EnumerateArray()) Write(writer, row);
            writer.WriteEndArray();
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            if (_fields.Count == 1)
                foreach (var pair in _fields)
                    if (pair.Value._flatten)
                    {
                        if (value.TryGetProperty(pair.Key, out var id) && id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                            id.WriteTo(writer);
                        else writer.WriteNullValue();
                        return;
                    }
            writer.WriteStartObject();
            foreach (var item in value.EnumerateObject())
            {
                string key = item.Name;
                if (!_fields.TryGetValue(key, out var field)) continue;
                writer.WritePropertyName(key);
                field.Write(writer, item.Value);
            }
            writer.WriteEndObject();
        }
        else value.WriteTo(writer);
    }
}
