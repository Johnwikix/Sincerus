#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace AnimatedWin2dControls.Background.Hlsl;

public sealed record ShaderCompileResult(
    bool Success,
    byte[]? Bytecode,
    string? ErrorMessage,
    IReadOnlyList<string> IncludedFiles,
    bool HasRetryableIoError = false);

/// <summary>
/// 使用系统自带 d3dcompiler_47.dll 编译社区 HLSL 为 Win2D PixelShaderEffect 可加载的 ps_4_0 DXBC。
/// 包含基于 UnmanagedCallersOnly 的零反射 ID3DInclude 沙箱，限制仅允许插件目录内的 .hlsli。
/// </summary>
public static unsafe partial class D2DShaderCompiler
{
    public const string WrapperVersion = "sincerus-hlsl-v1";
    public const int MaxIncludeDepth = 4;
    public const int MaxShaderFileBytes = 256 * 1024;
    public const int MaxParameters = 16;
    public const int MaxStaticTextures = 4;

    private const uint D3DCompileOptimizationLevel1 = 1u << 14;
    private const uint D3DIncludeLocal = 0;

    [LibraryImport("d3dcompiler_47.dll")]
    private static partial int D3DCompile(
        byte* pSrcData,
        nuint srcDataSize,
        byte* pSourceName,
        nint pDefines,
        nint pInclude,
        byte* pEntrypoint,
        byte* pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    [StructLayout(LayoutKind.Sequential)]
    private struct ID3DIncludeVtbl
    {
        public delegate* unmanaged[Stdcall]<nint, uint, byte*, nint, nint*, uint*, int> Open;
        public delegate* unmanaged[Stdcall]<nint, nint, int> Close;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ID3DIncludeObject
    {
        public ID3DIncludeVtbl* Vtbl;
        public int ContextId;
    }

    private sealed class IncludeContext
    {
        public required string RootDirectory { get; init; }
        public required string RootPrefix { get; init; }
        public required string EntryDirectory { get; init; }
        public List<string> IncludedFiles { get; } = [];
        public HashSet<string> IncludedSet { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<nint, string> AllocationPaths { get; } = [];
        public int CurrentDepth { get; set; }
        public bool HasRetryableIoError { get; set; }
        public string? Error { get; set; }
    }

    private static readonly object s_includeLock = new();
    private static readonly Dictionary<int, IncludeContext> s_includeContexts = [];
    private static int s_nextContextId = 1;

    private static readonly ID3DIncludeVtbl* s_includeVtbl = AllocateIncludeVtbl();

    private static ID3DIncludeVtbl* AllocateIncludeVtbl()
    {
        var vtbl = (ID3DIncludeVtbl*)NativeMemory.Alloc((nuint)sizeof(ID3DIncludeVtbl));
        vtbl->Open = &IncludeOpen;
        vtbl->Close = &IncludeClose;
        return vtbl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int IncludeOpen(
        nint pThis,
        uint includeType,
        byte* pFileName,
        nint pParentData,
        nint* ppData,
        uint* pBytes)
    {
        *ppData = 0;
        *pBytes = 0;

        IncludeContext? ctx;
        lock (s_includeLock)
        {
            var obj = (ID3DIncludeObject*)pThis;
            if (!s_includeContexts.TryGetValue(obj->ContextId, out ctx))
                return unchecked((int)0x80004005);
        }

        try
        {
            if (includeType != D3DIncludeLocal)
            {
                ctx.Error = "System #include (<...>) is not permitted.";
                return unchecked((int)0x80070005);
            }

            if (ctx.CurrentDepth >= MaxIncludeDepth)
            {
                ctx.Error = $"#include depth exceeds maximum ({MaxIncludeDepth}).";
                return unchecked((int)0x8007000E);
            }

            string? rawName = Marshal.PtrToStringUTF8((nint)pFileName);
            if (string.IsNullOrWhiteSpace(rawName) || Path.IsPathRooted(rawName))
            {
                ctx.Error = $"Invalid #include path: '{rawName}'.";
                return unchecked((int)0x80070005);
            }

            string baseDir = ctx.EntryDirectory;
            if (pParentData != 0 && ctx.AllocationPaths.TryGetValue(pParentData, out string? parentPath))
            {
                string? parentDir = Path.GetDirectoryName(parentPath);
                if (!string.IsNullOrEmpty(parentDir))
                    baseDir = parentDir;
            }

            string candidate = Path.GetFullPath(Path.Combine(baseDir, rawName));
            if (!candidate.StartsWith(ctx.RootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Error = $"#include path escapes plugin directory: '{rawName}'.";
                return unchecked((int)0x80070005);
            }

            if (!string.Equals(Path.GetExtension(candidate), ".hlsli", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Error = $"Only .hlsli files may be included: '{rawName}'.";
                return unchecked((int)0x80070005);
            }

            if (!File.Exists(candidate))
            {
                ctx.Error = $"Included file not found: '{rawName}'.";
                return unchecked((int)0x80070002);
            }

            if (HasReparsePointInPath(ctx.RootDirectory, candidate))
            {
                ctx.Error = $"#include reparse point is not permitted: '{rawName}'.";
                return unchecked((int)0x80070005);
            }

            byte[] bytes = ReadFileUnsharedLocked(candidate, MaxShaderFileBytes);
            ReadOnlySpan<byte> payload = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
                ? bytes.AsSpan(3)
                : bytes.AsSpan();
            void* nativeBuffer = NativeMemory.Alloc((nuint)Math.Max(1, payload.Length));
            if (payload.Length > 0)
                payload.CopyTo(new Span<byte>(nativeBuffer, payload.Length));

            *ppData = (nint)nativeBuffer;
            *pBytes = (uint)payload.Length;

            ctx.CurrentDepth++;
            ctx.AllocationPaths[(nint)nativeBuffer] = candidate;
            if (ctx.IncludedSet.Add(candidate))
                ctx.IncludedFiles.Add(Path.GetRelativePath(ctx.RootDirectory, candidate));
            return 0;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            ctx.HasRetryableIoError = true;
            ctx.Error = ex.Message;
            return unchecked((int)0x80070020);
        }
        catch (Exception ex)
        {
            ctx.Error = ex.Message;
            return unchecked((int)0x80004005);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int IncludeClose(nint pThis, nint pData)
    {
        if (pData == 0)
            return 0;

        IncludeContext? ctx;
        lock (s_includeLock)
        {
            var obj = (ID3DIncludeObject*)pThis;
            s_includeContexts.TryGetValue(obj->ContextId, out ctx);
        }

        if (ctx is not null)
        {
            ctx.AllocationPaths.Remove(pData);
            if (ctx.CurrentDepth > 0)
                ctx.CurrentDepth--;
        }

        NativeMemory.Free((void*)pData);
        return 0;
    }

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

    public static string BuildWrappedSource(
        string userSource,
        string entryFileName,
        BackgroundShaderCapabilities capabilities,
        IReadOnlyList<ShaderTextureBinding> textures,
        IReadOnlyList<ShaderParameterDefinition> parameters)
    {
        var sb = new StringBuilder(userSource.Length + 4096);

        int baseStaticSlot = capabilities.NeedsArtwork ? 2 : 0;
        var activeSlots = new List<int>(baseStaticSlot + textures.Count);
        if (capabilities.NeedsArtwork)
        {
            activeSlots.Add(0);
            activeSlots.Add(1);
        }

        var staticSlotMap = new Dictionary<int, (int EffectSlot, bool Wrap)>(textures.Count);
        for (int i = 0; i < textures.Count && i < MaxStaticTextures; i++)
        {
            int userSlot = textures[i].Slot;
            if ((uint)userSlot >= MaxStaticTextures)
                continue;
            int effectSlot = baseStaticSlot + staticSlotMap.Count;
            staticSlotMap[userSlot] = (effectSlot, textures[i].WrapAddress);
            activeSlots.Add(effectSlot);
        }

        sb.AppendLine("// Auto-generated by Sincerus D2DShaderCompiler (" + WrapperVersion + ")");
        for (int i = 0; i < activeSlots.Count; i++)
        {
            int slot = activeSlots[i];
            sb.Append("Texture2D InputTexture").Append(slot).Append(" : register(t").Append(slot).AppendLine(");");
            sb.Append("SamplerState InputSampler").Append(slot).Append(" : register(s").Append(slot).AppendLine(");");
        }

        sb.AppendLine();
        sb.AppendLine("cbuffer constants : register(b0)");
        sb.AppendLine("{");
        sb.AppendLine("    float4 _uFrame;");
        sb.AppendLine("    float4 _uColor1;");
        sb.AppendLine("    float4 _uColor2;");
        sb.AppendLine("    float4 _uColor3;");
        sb.AppendLine("    float4 _uColor4;");
        sb.AppendLine("    float4 _uHdr;");
        sb.AppendLine("    float4 _uAudio;");
        sb.AppendLine("    float4 _uSeed;");
        sb.AppendLine("    float4 _uParams0;");
        sb.AppendLine("    float4 _uParams1;");
        sb.AppendLine("    float4 _uParams2;");
        sb.AppendLine("    float4 _uParams3;");
        sb.AppendLine("};");
        sb.AppendLine();

        sb.AppendLine("#define uTime _uFrame.x");
        sb.AppendLine("#define uResolution _uFrame.yz");
        sb.AppendLine("#define uIsDark _uFrame.w");
        sb.AppendLine("#define uColor1 _uColor1.xyz");
        sb.AppendLine("#define uColor2 _uColor2.xyz");
        sb.AppendLine("#define uColor3 _uColor3.xyz");
        sb.AppendLine("#define uColor4 _uColor4.xyz");
        sb.AppendLine("#define uHdrWhite _uHdr.x");
        sb.AppendLine("#define uHdrPeak _uHdr.y");
        sb.AppendLine("#define uIsHdr _uHdr.z");
        sb.AppendLine("#define uCoverMix _uHdr.w");
        sb.AppendLine("#define uAudio _uAudio");
        sb.AppendLine("#define uSeed _uSeed");

        for (int i = 0; i < parameters.Count && i < MaxParameters; i++)
        {
            string key = SanitizeIdentifier(parameters[i].Key);
            if (key.Length == 0)
                continue;
            int vec = i / 4;
            char comp = (i % 4) switch { 0 => 'x', 1 => 'y', 2 => 'z', _ => 'w' };
            sb.Append("#define p_").Append(key).Append(" _uParams").Append(vec).Append('.').Append(comp).AppendLine();
        }

        sb.AppendLine();
        sb.AppendLine("float SincerusDither(float2 pos)");
        sb.AppendLine("{");
        sb.AppendLine("    return (frac(52.9829189f * frac(dot(pos, float2(0.06711056f, 0.00583715f)))) - 0.5f) / 255.0f;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("float3 SincerusToLinear(float3 color)");
        sb.AppendLine("{");
        sb.AppendLine("    float3 c = max(color, 0.0f);");
        sb.AppendLine("    return float3(");
        sb.AppendLine("        c.x <= 0.04045f ? c.x / 12.92f : pow((c.x + 0.055f) / 1.055f, 2.4f),");
        sb.AppendLine("        c.y <= 0.04045f ? c.y / 12.92f : pow((c.y + 0.055f) / 1.055f, 2.4f),");
        sb.AppendLine("        c.z <= 0.04045f ? c.z / 12.92f : pow((c.z + 0.055f) / 1.055f, 2.4f));");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("float3 SincerusHdrBackground(float3 srgb, float crest)");
        sb.AppendLine("{");
        sb.AppendLine("    float3 linearColor = SincerusToLinear(srgb);");
        sb.AppendLine("    if (uHdrWhite <= 0.0f) return saturate(srgb);");
        sb.AppendLine("    float signal = max(linearColor.x, max(linearColor.y, linearColor.z));");
        sb.AppendLine("    float headroom = max(uHdrPeak - uHdrWhite, 0.0f) / max(uHdrPeak, 0.0001f);");
        sb.AppendLine("    float feature = saturate(crest);");
        sb.AppendLine("    float exposed = signal * (1.0f + 0.39f * headroom * feature * feature);");
        sb.AppendLine("    float knee = 1.0f;");
        sb.AppendLine("    float range = 0.40f * headroom;");
        sb.AppendLine("    float excess = max(0.0f, exposed - knee);");
        sb.AppendLine("    float rolled = min(exposed, knee) + excess * range / max(0.00001f, range + excess);");
        sb.AppendLine("    return linearColor * (uHdrWhite * rolled / max(0.00001f, signal));");
        sb.AppendLine("}");
        sb.AppendLine();

        if (capabilities.NeedsArtwork)
        {
            sb.AppendLine("float4 SampleCover(float2 uv)");
            sb.AppendLine("{");
            sb.AppendLine("    float4 a = InputTexture0.Sample(InputSampler0, saturate(uv));");
            sb.AppendLine("    float4 b = InputTexture1.Sample(InputSampler1, saturate(uv));");
            sb.AppendLine("    return lerp(a, b, saturate(uCoverMix));");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        for (int userSlot = 0; userSlot < MaxStaticTextures; userSlot++)
        {
            sb.Append("float4 SampleTexture").Append(userSlot).AppendLine("(float2 uv)");
            sb.AppendLine("{");
            if (staticSlotMap.TryGetValue(userSlot, out var mapped))
            {
                string uvExpr = mapped.Wrap ? "frac(uv)" : "saturate(uv)";
                sb.Append("    return InputTexture").Append(mapped.EffectSlot)
                  .Append(".Sample(InputSampler").Append(mapped.EffectSlot).Append(", ").Append(uvExpr).AppendLine(");");
            }
            else
            {
                sb.AppendLine("    return float4(0.0f, 0.0f, 0.0f, 0.0f);");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }

        string safeEntryName = Path.GetFileName(entryFileName).Replace('\\', '/').Replace("\"", string.Empty);
        if (string.IsNullOrEmpty(safeEntryName))
            safeEntryName = "shader.hlsl";

        sb.Append("#line 1 \"").Append(safeEntryName).AppendLine("\"");
        sb.AppendLine(userSource);
        sb.AppendLine();
        sb.AppendLine("// D2D1 PixelShaderEffect entry point");
        sb.Append("float4 main(float4 pos : SV_POSITION, float4 posScene : SCENE_POSITION");
        for (int i = 0; i < activeSlots.Count; i++)
        {
            int slot = activeSlots[i];
            sb.Append(", float4 uv").Append(slot).Append(" : TEXCOORD").Append(slot);
        }
        sb.AppendLine(") : SV_TARGET");
        sb.AppendLine("{");
        sb.AppendLine("    float2 res = max(uResolution, float2(1.0f, 1.0f));");
        sb.AppendLine("    return RenderBackground(posScene.xy, res);");
        sb.AppendLine("}");

        return sb.ToString();
    }

    public static ShaderCompileResult Compile(
        string userSource,
        string pluginRootDirectory,
        string entryFileName,
        BackgroundShaderCapabilities capabilities,
        IReadOnlyList<ShaderTextureBinding> textures,
        IReadOnlyList<ShaderParameterDefinition> parameters)
    {
        ArgumentNullException.ThrowIfNull(userSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginRootDirectory);

        if (userSource.Length > 0 && userSource[0] == '\uFEFF')
            userSource = userSource[1..];
        string wrapped = BuildWrappedSource(userSource, entryFileName, capabilities, textures, parameters);
        byte[] sourceBytes = Encoding.UTF8.GetBytes(wrapped);
        byte[] sourceNameBytes = Encoding.UTF8.GetBytes(Path.GetFileName(entryFileName) + "\0");
        byte[] entryBytes = "main\0"u8.ToArray();
        byte[] targetBytes = "ps_4_0\0"u8.ToArray();

        string rootFull = Path.GetFullPath(pluginRootDirectory);
        string rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        string entryFull = Path.GetFullPath(Path.Combine(rootFull, entryFileName));
        string entryDir = Path.GetDirectoryName(entryFull) ?? rootFull;
        if (!string.Equals(entryDir, rootFull, StringComparison.OrdinalIgnoreCase) &&
            !entryDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            entryDir = rootFull;
        }

        var ctx = new IncludeContext
        {
            RootDirectory = rootFull,
            RootPrefix = rootPrefix,
            EntryDirectory = entryDir
        };

        int contextId;
        lock (s_includeLock)
        {
            contextId = s_nextContextId++;
            s_includeContexts[contextId] = ctx;
        }

        var includeObj = new ID3DIncludeObject
        {
            Vtbl = s_includeVtbl,
            ContextId = contextId
        };

        nint codeBlob = 0;
        nint errorBlob = 0;
        try
        {
            int hr;
            fixed (byte* pSrc = sourceBytes)
            fixed (byte* pName = sourceNameBytes)
            fixed (byte* pEntry = entryBytes)
            fixed (byte* pTarget = targetBytes)
            {
                hr = D3DCompile(
                    pSrc,
                    (nuint)sourceBytes.Length,
                    pName,
                    0,
                    (nint)(&includeObj),
                    pEntry,
                    pTarget,
                    D3DCompileOptimizationLevel1,
                    0,
                    out codeBlob,
                    out errorBlob);
            }

            if (hr < 0 || codeBlob == 0)
            {
                string errorText = ExtractBlobText(errorBlob);
                if (!string.IsNullOrEmpty(ctx.Error) && !errorText.Contains(ctx.Error, StringComparison.OrdinalIgnoreCase))
                    errorText = string.IsNullOrEmpty(errorText) ? ctx.Error : $"{ctx.Error}\r\n{errorText}";
                if (string.IsNullOrWhiteSpace(errorText))
                    errorText = $"D3DCompile failed with HRESULT 0x{hr:X8}.";
                return new ShaderCompileResult(false, null, errorText.Trim(), ctx.IncludedFiles, ctx.HasRetryableIoError);
            }

            byte[] bytecode = ExtractBlobBytes(codeBlob);
            return new ShaderCompileResult(true, bytecode, null, ctx.IncludedFiles);
        }
        finally
        {
            ReleaseBlob(errorBlob);
            ReleaseBlob(codeBlob);
            lock (s_includeLock)
                s_includeContexts.Remove(contextId);
            foreach (nint ptr in ctx.AllocationPaths.Keys)
            {
                if (ptr != 0)
                    NativeMemory.Free((void*)ptr);
            }
            ctx.AllocationPaths.Clear();
        }
    }

    private static byte[] ReadFileUnsharedLocked(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        if (fs.Length > maxBytes)
            throw new InvalidDataException($"Shader file exceeds size limit ({maxBytes} bytes).");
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

    private static bool HasReparsePointInPath(string rootDir, string filePath)
    {
        string current = filePath;
        while (true)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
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

    private static string SanitizeIdentifier(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;
        var sb = new StringBuilder(key.Length);
        foreach (char ch in key)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                (ch >= '0' && ch <= '9') || ch == '_')
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static byte[] ExtractBlobBytes(nint blob)
    {
        if (blob == 0)
            return [];
        void** vtbl = *(void***)blob;
        var getPtr = (delegate* unmanaged[Stdcall]<nint, void*>)vtbl[3];
        var getSize = (delegate* unmanaged[Stdcall]<nint, nuint>)vtbl[4];
        void* ptr = getPtr(blob);
        int size = checked((int)getSize(blob));
        byte[] result = new byte[size];
        new ReadOnlySpan<byte>(ptr, size).CopyTo(result);
        return result;
    }

    private static string ExtractBlobText(nint blob)
    {
        if (blob == 0)
            return string.Empty;
        byte[] bytes = ExtractBlobBytes(blob);
        int end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end >= 0 ? end : bytes.Length);
    }

    private static void ReleaseBlob(nint blob)
    {
        if (blob == 0)
            return;
        void** vtbl = *(void***)blob;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        _ = release(blob);
    }
}
