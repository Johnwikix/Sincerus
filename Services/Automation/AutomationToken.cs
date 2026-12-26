using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WinUIMusicPlayer.Services.Automation;

// 同一 Windows 用户的两个执行端通过 DPAPI 交换不透明凭据。游标不直接泄露排序键，
// 计划只封装到期时间，作用域和基线摘要通过附加熵绑定，不在预演时落盘。
internal static class AutomationCursor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        internal int Size;
        internal IntPtr Data;
    }

    [DllImport("crypt32.dll")]
    private static extern int CryptProtectData(ref Blob input, IntPtr description, ref Blob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll")]
    private static extern int CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static unsafe byte[] Transform(Registration grant, string scope, byte[] value, bool encode)
    {
        byte[] key = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"Sincerus.1|{grant.PackageFamily}|{grant.InstanceId}|{grant.PhysicalKey}|{grant.GrantRevision}|{grant.PolicyRevision}|{scope}"));
        fixed (byte* input = value, entropy = key)
        {
            Blob source = new() { Size = value.Length, Data = (IntPtr)input };
            Blob extra = new() { Size = key.Length, Data = (IntPtr)entropy };
            Blob result;
            int ok = encode ? CryptProtectData(ref source, 0, ref extra, 0, 0, 1, out result)
                : CryptUnprotectData(ref source, 0, ref extra, 0, 0, 1, out result);
            if (ok == 0) throw new InvalidDataException(encode ? "storage_error" : "invalid_cursor");
            try { return new ReadOnlySpan<byte>((void*)result.Data, result.Size).ToArray(); }
            finally { LocalFree(result.Data); }
        }
    }

    // 任务续做允许重新授权。凭据代次在认领时单独核验，密文始终绑定物理库、实例、任务和项。
    internal static string WorkData(Registration grant, string scope, string value, bool protect)
    {
        if (value.Length > 2 * 1024 * 1024) throw new InvalidDataException("too_large");
        var stable = grant with { GrantRevision = 0, PolicyRevision = 0 };
        return protect ? Convert.ToBase64String(Transform(stable, "work." + scope, Encoding.UTF8.GetBytes(value), true)) :
            Encoding.UTF8.GetString(Transform(stable, "work." + scope, Convert.FromBase64String(value), false));
    }

    internal static string Encode(Registration grant, string scope, string value) =>
        Convert.ToBase64String(Transform(grant, scope, Encoding.UTF8.GetBytes(value), true));

    internal static string Decode(Registration grant, string scope, string cursor)
    {
        if (cursor.Length is 0 or > 4096) throw new InvalidDataException("invalid_cursor");
        Span<byte> bytes = stackalloc byte[3072];
        if (!Convert.TryFromBase64String(cursor, bytes, out int size) ||
            Convert.ToBase64String(bytes[..size]) != cursor) throw new InvalidDataException("invalid_cursor");
        return Encoding.UTF8.GetString(Transform(grant, scope, bytes[..size].ToArray(), false));
    }
}

internal sealed record PlanProof(string PlanHash, string PlanToken, long ExpiresAt);

internal static class AutomationPlan
{
    private static string Hash(Registration grant, string action, string digest) => Wire.Digest(
        FormattableString.Invariant($"plan.1|{grant.InstanceId}|{grant.GrantRevision}|{grant.PolicyRevision}|{action}|{digest}"));

    internal static PlanProof Create(Registration grant, string action, string digest, long? asOf = null)
    {
        long expires = (asOf ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()) + 900;
        string hash = Hash(grant, action, digest);
        return new(hash, AutomationCursor.Encode(grant, "plan." + hash, expires.ToString(CultureInfo.InvariantCulture)), expires);
    }

    internal static void Check(Registration grant, string action, string digest, string? planHash, string? planToken)
    {
        if (planHash != Hash(grant, action, digest) || planToken == null) throw new InvalidDataException("plan_changed");
        _ = ReferenceTime(grant, planHash!, planToken);
    }

    // 计划时点和截止时间只保存一份。相对时间过滤在提交时重新使用令牌中的原始时点。
    internal static long ReferenceTime(Registration grant, string planHash, string planToken)
    {
        string expires;
        try { expires = AutomationCursor.Decode(grant, "plan." + planHash, planToken); }
        catch (InvalidDataException) { throw new InvalidDataException("plan_changed"); }
        if (!long.TryParse(expires, CultureInfo.InvariantCulture, out long until) || until <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidDataException("plan_expired");
        return until - 900;
    }
}
