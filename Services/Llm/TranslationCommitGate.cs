using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.Llm;

// 网络生成不持锁。落盘、译文来源复核和批次提交串行，迟到结果不能覆盖刚接受或撤销的译文。
internal static class TranslationCommitGate
{
    private static readonly SemaphoreSlim Mutex = new(1, 1);
    private static readonly Dictionary<int, long> Versions = new();

    internal static async Task<IDisposable> EnterAsync(CancellationToken token)
    {
        await Mutex.WaitAsync(token).ConfigureAwait(false);
        return new Lease();
    }

    internal static long Version(int id)
    {
        lock (Versions) return Versions.GetValueOrDefault(id);
    }

    internal static void Advance(IEnumerable<int> ids)
    {
        lock (Versions)
            foreach (int id in ids) Versions[id] = Versions.GetValueOrDefault(id) + 1;
    }

    private sealed class Lease : IDisposable
    {
        public void Dispose() => Mutex.Release();
    }
}
