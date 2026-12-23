using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>
/// 只为已加载的徽标探测。订阅、队列和发布留在 UI 线程；串行后台工作独占文件和结果缓存。
/// </summary>
internal sealed class MqaBadgeService(Func<string, CancellationToken, bool?> detect, Func<string>? directory = null)
{
    private const int MaxPending = 256;
    private readonly LinkedList<Request> _pending = new();
    private readonly MqaBadgeCache _cache = new(directory);
    private CancellationTokenSource? _idle;
    private CancellationTokenSource? _active;
    private Task _worker = Task.CompletedTask;
    private bool _stopped;
    private event Action? SpaceAvailable;

    private sealed class Request(string path, DateTime updated)
    {
        public readonly string Path = path;
        public readonly DateTime Updated = updated;
        public readonly List<Subscription> Targets = [];
    }

    private sealed class Subscription(MqaBadgeService owner, Music track) : IDisposable
    {
        public Music Track => track;
        public LinkedListNode<Request>? Node;
        public bool Waiting;

        public void Retry()
        {
            Waiting = false;
            owner.Enqueue(this);
        }

        public void Start()
        {
            track.PropertyChanged += Changed;
            owner.Enqueue(this);
        }

        private void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(Music.Path) or nameof(Music.UpdateTime) or nameof(Music.IsMissing)
                or nameof(Music.IsDetached))
            {
                owner.Remove(this);
                if (track.IsMissing || track.IsDetached) track.FileMqa = false;
                owner.Enqueue(this);
            }
        }

        public void Dispose()
        {
            track.PropertyChanged -= Changed;
            owner.Remove(this);
        }
    }

    public IDisposable? Track(Music music)
    {
        if (_stopped || music.IsRemote || music.IsCueTrack || music.IsCueContainer) return null;
        var subscription = new Subscription(this, music);
        subscription.Start();
        return subscription;
    }

    private static bool Eligible(Music music)
    {
        if (music.IsMissing || music.IsDetached || music.IsRemote || music.IsCueTrack || music.IsCueContainer
            || music.SampleRate is not (0 or 44100 or 48000) || music.Channel is not (0 or 2)
            || music.BitDepth is not (0 or 16 or 24) || music.EncodingKind == 2) return false;
        string path = music.Path;
        return Path.IsPathFullyQualified(path) && path.Length >= 3 && path[1] == ':'
            && (path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
    }

    private void Enqueue(Subscription target)
    {
        var music = target.Track;
        if (_stopped || !Eligible(music)) return;
        var node = _pending.First;
        while (node != null && (node.Value.Updated != music.UpdateTime
            || !string.Equals(node.Value.Path, music.Path, StringComparison.OrdinalIgnoreCase)))
            node = node.Next;
        if (node == null)
        {
            if (_pending.Count >= MaxPending)
            {
                target.Waiting = true;
                SpaceAvailable += target.Retry;
                return;
            }
            node = _pending.AddLast(new Request(music.Path, music.UpdateTime));
        }
        node.Value.Targets.Add(target);
        target.Node = node;
        _idle?.Cancel();
        if (_worker.IsCompleted) _worker = ProcessAsync();
    }

    private void Remove(Subscription target)
    {
        if (target.Waiting)
        {
            target.Waiting = false;
            SpaceAvailable -= target.Retry;
        }
        if (target.Node is not { } node) return;
        target.Node = null;
        node.Value.Targets.Remove(target);
        if (node.List == null || node.Value.Targets.Count != 0) return;
        if (node == _pending.First) _active?.Cancel();
        RemoveNode(node);
    }

    private void RemoveNode(LinkedListNode<Request> node)
    {
        _pending.Remove(node);
        if (_pending.Count > MaxPending / 2 || SpaceAvailable == null) return;
        var retry = SpaceAvailable;
        SpaceAvailable = null;
        retry();
    }

    private async Task ProcessAsync()
    {
        // 滚动快速回收的行通常无需打开文件，首批请求也可共享一次读取。
        await Task.Delay(50);
        do
        {
            while (!_stopped && _pending.First is { } node) await ProcessOneAsync(node);
            if (!_cache.Dirty) return;
            // 空闲一段时间后批量替换。新订阅打断等待，停止时仍等最后一次写入。
            if (!_stopped)
            {
                using var delay = new CancellationTokenSource();
                _idle = delay;
                try { await Task.Delay(1000, delay.Token); }
                catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
                finally { _idle = null; }
                if (!_stopped && _pending.Count != 0) continue;
            }
            await Task.Run(_cache.Flush);
        } while (!_stopped && _pending.Count != 0);
    }

    private async Task ProcessOneAsync(LinkedListNode<Request> node)
    {
        var request = node.Value;
        using var cancellation = new CancellationTokenSource();
        _active = cancellation;
        bool? result = null;
        try
        {
            result = await Task.Run(() => Inspect(request.Path, cancellation.Token));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            _active = null;
        }

        if (_stopped || node.List == null) return;
        RemoveNode(node);
        while (request.Targets.Count != 0)
        {
            var target = request.Targets[^1];
            request.Targets.RemoveAt(request.Targets.Count - 1);
            target.Node = null;
            var music = target.Track;
            if (music.Path.Equals(request.Path, StringComparison.OrdinalIgnoreCase)
                && music.UpdateTime == request.Updated && Eligible(music))
                music.FileMqa = result == true;
        }
    }

    private bool? Inspect(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (new DriveInfo(path).DriveType is not (DriveType.Fixed or DriveType.Removable)) return null;
        var file = new FileInfo(path);
        MqaBadgeCache.Stamp ReadStamp() => new(file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks);
        var before = ReadStamp();
        var key = MqaBadgeCache.Key(path.ToUpperInvariant());
        if (_cache.Find(key, before) is bool cached) return cached;
        token.ThrowIfCancellationRequested();

        var detected = detect(path, token);
        token.ThrowIfCancellationRequested();
        file.Refresh();
        if (!detected.HasValue || before != ReadStamp()) return null;
        _cache.Store(key, before, detected.Value);
        return detected;
    }

    internal Task WhenIdle => _worker;

    public Task StopAsync()
    {
        _stopped = true;
        _idle?.Cancel();
        _active?.Cancel();
        SpaceAvailable = null;
        _pending.Clear();
        return _worker;
    }
}
