#nullable enable
using System;
using System.IO;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace AnimatedWin2dControls.Background.Hlsl;

/// <summary>按编译签名与源码内容哈希缓存 DXBC .cso 字节码，避免冷启动重复调用 d3dcompiler_47。</summary>
public sealed class ShaderBytecodeCache(string cacheDirectory)
{
    public const string WrapperVersion = "sincerus-hlsl-v1";
    public const int MaxShaderFileBytes = 256 * 1024;

    public static string BuildCompileSignature(
        BackgroundShaderCapabilities capabilities,
        BackgroundShaderRenderConfig render,
        IReadOnlyList<ShaderTextureBinding> textures,
        IReadOnlyList<ShaderParameterDefinition> parameters)
    {
        var sb = new StringBuilder(256);
        sb.Append(WrapperVersion)
          .Append("|art=").Append(capabilities.NeedsArtwork ? '1' : '0')
          .Append("|aud=").Append(capabilities.NeedsAudio ? '1' : '0')
          .Append("|hdr=").Append(render.HdrMode == BackgroundShaderHdrMode.Native ? 'n' : 's')
          .Append("|tex=");
        for (int i = 0; i < textures.Count; i++)
        {
            var tex = textures[i];
            sb.Append(tex.Slot).Append(':').Append(tex.LinearFilter ? 'L' : 'N').Append(tex.WrapAddress ? 'W' : 'C').Append(',');
        }
        sb.Append("|params=");
        for (int i = 0; i < parameters.Count; i++)
        {
            sb.Append(parameters[i].Key).Append(':').Append((int)parameters[i].Type).Append(',');
        }
        return sb.ToString();
    }

    public string CacheDirectory { get; } = cacheDirectory;

    public static string ComputeHashKey(string compileSignature, ReadOnlySpan<byte> entryBytes, ReadOnlySpan<byte> extraBytes = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(compileSignature));
        hash.AppendData("|"u8);
        hash.AppendData(entryBytes);
        if (!extraBytes.IsEmpty)
        {
            hash.AppendData("|"u8);
            hash.AppendData(extraBytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public byte[]? TryLoad(string hashKey)
    {
        if (string.IsNullOrWhiteSpace(hashKey))
            return null;

        try
        {
            string path = Path.Combine(CacheDirectory, hashKey + ".cso");
            if (!File.Exists(path))
                return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            if (fs.Length is <= 0 or > 4 * 1024 * 1024)
                return null;
            byte[] data = new byte[(int)fs.Length];
            int offset = 0;
            while (offset < data.Length)
            {
                int read = fs.Read(data, offset, data.Length - offset);
                if (read == 0)
                    break;
                offset += read;
            }
            return offset == data.Length ? data : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(string hashKey, byte[] bytecode)
    {
        if (string.IsNullOrWhiteSpace(hashKey) || bytecode.Length == 0)
            return;

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            string targetPath = Path.Combine(CacheDirectory, hashKey + ".cso");
            tempPath = Path.Combine(CacheDirectory, $"{hashKey}.{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytecode, 0, bytecode.Length);
                fs.Flush();
            }
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        finally
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); }
                catch { }
            }
        }
    }
}
