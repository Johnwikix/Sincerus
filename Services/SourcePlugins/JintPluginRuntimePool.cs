#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Jint;
using Jint.Native;
using Jint.Native.Json;
using Jint.Native.Object;
using Jint.Native.Promise;
using Jint.Runtime;
using Jint.Runtime.Interop;
using Jint.Runtime.Descriptors;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.SourcePlugins;

internal enum PluginExecutionLane
{
    Background = 0,
    Interactive = 1
}

/// <summary>
/// 进程内 Jint 4 沙箱池：按 (pluginId, lane) 隔离并发，避免后台曲库扫描饿死前台在线搜索/直链解析；
/// 禁用 AllowClr / eval / 文件系统，通过 JSON 字符串边界零反射交互，
/// 并使用 RegisterPromise + ProcessTasks 泵实现无阻塞异步 HTTP I/O。
/// </summary>
internal sealed class JintPluginRuntimePool : IDisposable
{
    public const int MaxEnginesPerPlugin = 2;
    public const int FatalFailuresBeforeQuarantine = 3;
    private static readonly TimeSpan IdleEngineLifetime = TimeSpan.FromSeconds(60);

    private readonly HostHttpProxy _httpProxy;
    private readonly ILogger _logger;
    private readonly Action<string, string>? _beginProbe;
    private readonly Action<string, string>? _markProbeHealthy;
    private readonly Action<string, string, string>? _onFatalFailure;
    private readonly ConcurrentDictionary<string, PluginPoolBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _consecutiveFatals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _probedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _idleSweepTimer;
    private volatile bool _disposed;

    public JintPluginRuntimePool(
        HostHttpProxy httpProxy,
        ILogger logger,
        Action<string, string>? beginProbe = null,
        Action<string, string>? markProbeHealthy = null,
        Action<string, string, string>? onFatalFailure = null)
    {
        _httpProxy = httpProxy;
        _logger = logger;
        _beginProbe = beginProbe;
        _markProbeHealthy = markProbeHealthy;
        _onFatalFailure = onFatalFailure;
        _idleSweepTimer = new Timer(SweepIdleEngines, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public async Task<TResult?> InvokeAsync<TResult>(
        CompiledSourcePluginPayload payload,
        string exportName,
        PluginInvocationEnvelope envelope,
        SourceConnectionContext connectionContext,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken token,
        int maxStatements = 500_000,
        TimeSpan? maxCpuTime = null,
        long maxAllocatedBytes = 32L * 1024 * 1024,
        PluginExecutionLane lane = PluginExecutionLane.Background)
    {
        string? json = await InvokeRawJsonAsync(payload, exportName, envelope, connectionContext, token,
            maxStatements, maxCpuTime, maxAllocatedBytes, lane).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json) || json == "null")
            return default;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(json, resultTypeInfo);
        }
        catch (JsonException)
        {
            throw new WebDavException("InvalidDirectoryResponse");
        }
    }

    public async Task<string?> InvokeRawJsonAsync(
        CompiledSourcePluginPayload payload,
        string exportName,
        PluginInvocationEnvelope envelope,
        SourceConnectionContext connectionContext,
        CancellationToken token,
        int maxStatements = 500_000,
        TimeSpan? maxCpuTime = null,
        long maxAllocatedBytes = 32L * 1024 * 1024,
        PluginExecutionLane lane = PluginExecutionLane.Background)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string pluginId = payload.Descriptor.Id;
        string contentHash = payload.Descriptor.ContentHash ?? string.Empty;
        string probeKey = $"{pluginId}|{contentHash}";
        string bucketKey = lane == PluginExecutionLane.Interactive ? pluginId + "#interactive" : pluginId + "#background";

        token.ThrowIfCancellationRequested();
        // Reject a stale provider during the service's asynchronous quarantine/rescan.
        if (_consecutiveFatals.TryGetValue(probeKey, out int failures) && failures >= FatalFailuresBeforeQuarantine)
            throw new WebDavException("PluginQuarantined");
        var bucket = _buckets.GetOrAdd(bucketKey, static _ => new PluginPoolBucket());
        bool startedProbe = _probedKeys.TryAdd(probeKey, 0);
        EngineSlot? slot = null;
        bool discardSlot = false;
        try
        {
            if (startedProbe) _beginProbe?.Invoke(pluginId, contentHash);
            // Import executes top-level JS. Count failures and honor cancellation just like an export.
            slot = await bucket.AcquireAsync(payload, maxStatements, maxCpuTime, maxAllocatedBytes, token).ConfigureAwait(false);
            string? result = await ExecuteOnSlotAsync(
                slot, payload, exportName, envelope, connectionContext,
                maxStatements, maxCpuTime, maxAllocatedBytes, token).ConfigureAwait(false);
            if (_consecutiveFatals.TryGetValue(probeKey, out int previous) && previous < FatalFailuresBeforeQuarantine)
                _consecutiveFatals.TryRemove(new KeyValuePair<string, int>(probeKey, previous));
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            discardSlot = true;
            throw;
        }
        catch (PluginTimeoutException ex)
        {
            discardSlot = true;
            RecordFatal(pluginId, contentHash, probeKey, $"Timeout/statement limit: {ex.Message}", immediate: false);
            throw new WebDavException("PluginTimeout");
        }
        catch (PluginMemoryLimitException ex)
        {
            discardSlot = true;
            RecordFatal(pluginId, contentHash, probeKey, $"Memory allocation limit: {ex.Message}", immediate: false);
            throw new WebDavException("PluginMemoryLimit");
        }
        catch (RecursionDepthOverflowException)
        {
            discardSlot = true;
            RecordFatal(pluginId, contentHash, probeKey, "Maximum call stack recursion depth exceeded.", immediate: false);
            throw new WebDavException("PluginInvalid");
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            discardSlot = true;
            RecordFatal(pluginId, contentHash, probeKey, "Regular expression execution timed out.", immediate: false);
            throw new WebDavException("PluginTimeout");
        }
        catch (WebDavException ex)
        {
            if (slot is null && ex.Code == "PluginInvalid")
                RecordFatal(pluginId, contentHash, probeKey, "Invalid module.", immediate: false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            discardSlot = true;
            _logger.LogWarning("Source plugin {PluginId} export {Export} failed ({ExceptionType})", pluginId, exportName, ex.GetType().Name);
            RecordFatal(pluginId, contentHash, probeKey, $"Runtime error: {ex.GetType().Name}", immediate: false);
            throw new WebDavException(slot is null ? "PluginInvalid" : "ConnectionFailed");
        }
        finally
        {
            if (slot is not null) bucket.Release(slot, discardSlot);
            // Every handled outcome clears its own crash marker, including failed imports.
            if (startedProbe) _markProbeHealthy?.Invoke(pluginId, contentHash);
        }
    }

    public bool HasExport(CompiledSourcePluginPayload payload, string exportName)
    {
        if (_disposed || string.IsNullOrWhiteSpace(exportName)) return false;
        return payload.EffectiveExportedNames.Contains(exportName);
    }

    private async Task<string?> ExecuteOnSlotAsync(
        EngineSlot slot,
        CompiledSourcePluginPayload payload,
        string exportName,
        PluginInvocationEnvelope envelope,
        SourceConnectionContext connectionContext,
        int maxStatements,
        TimeSpan? maxCpuTime,
        long maxAllocatedBytes,
        CancellationToken token)
    {
        var engine = slot.Engine;
        var constraint = slot.Constraint;
        var pendingOps = new List<PendingHostOp>(4);
        int subRequestCount = 0;
        using var invocationCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        constraint.BeginInvocation(token, maxStatements, maxCpuTime, maxAllocatedBytes);
        try
        {
            constraint.BeginJsSlice();
            JsValue callResult;
            try
            {
                if (!slot.Exports.TryGetValue(exportName, out var exportValue) || exportValue.IsUndefined() || exportValue.IsNull())
                    throw new WebDavException("SourceUnavailable");

                var ctxObj = BuildContextObject(engine, payload, connectionContext, pendingOps, () => Interlocked.Increment(ref subRequestCount), invocationCts.Token);
                string inputJson = System.Text.Json.JsonSerializer.Serialize(envelope, SourcePluginJsonContext.Default.PluginInvocationEnvelope);
                JsValue inputJs = new JsonParser(engine).Parse(inputJson);

                callResult = engine.Call(exportValue, JsValue.Undefined, [ctxObj, inputJs]);
                engine.Advanced.ProcessTasks();
            }
            catch (JavaScriptException jsEx)
            {
                throw MapJavaScriptException(jsEx);
            }
            finally
            {
                constraint.EndJsSlice();
            }

            // Observe Promise or direct return value via standard ECMAScript thenable protocol.
            bool settled = false;
            bool rejected = false;
            JsValue settledValue = JsValue.Undefined;
            JsValue rejectedReason = JsValue.Undefined;

            if (callResult is ObjectInstance promiseObj &&
                promiseObj.Get("then") is { } thenProp &&
                !thenProp.IsUndefined() && !thenProp.IsNull())
            {
                constraint.BeginJsSlice();
                try
                {
                    var onFulfilled = new ClrFunction(engine, "onFulfilled", (_, args) =>
                    {
                        settled = true;
                        settledValue = args.Length > 0 ? args[0] : JsValue.Undefined;
                        return JsValue.Undefined;
                    });
                    var onRejected = new ClrFunction(engine, "onRejected", (_, args) =>
                    {
                        settled = true;
                        rejected = true;
                        rejectedReason = args.Length > 0 ? args[0] : JsValue.Undefined;
                        return JsValue.Undefined;
                    });
                    engine.Call(thenProp, promiseObj, [onFulfilled, onRejected]);
                    engine.Advanced.ProcessTasks();
                }
                catch (JavaScriptException jsEx)
                {
                    throw MapJavaScriptException(jsEx);
                }
                finally
                {
                    constraint.EndJsSlice();
                }
            }
            else
            {
                settled = true;
                settledValue = callResult;
            }

            while (!settled)
            {
                token.ThrowIfCancellationRequested();
                if (pendingOps.Count == 0)
                    throw new WebDavException("InvalidDirectoryResponse");

                if (pendingOps.Count == 1)
                {
                    // Preserve fault translation in SettleHostOp, including certificate prompts.
                    await pendingOps[0].Task.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                else
                {
                    Task[] tasks = new Task[pendingOps.Count];
                    for (int i = 0; i < pendingOps.Count; i++) tasks[i] = pendingOps[i].Task;
                    await Task.WhenAny(tasks).WaitAsync(token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();

                constraint.BeginJsSlice();
                try
                {
                    for (int i = pendingOps.Count - 1; i >= 0; i--)
                    {
                        var op = pendingOps[i];
                        if (!op.Task.IsCompleted) continue;
                        pendingOps.RemoveAt(i);
                        SettleHostOp(engine, op);
                    }
                    engine.Advanced.ProcessTasks();
                }
                catch (JavaScriptException jsEx)
                {
                    throw MapJavaScriptException(jsEx);
                }
                finally
                {
                    constraint.EndJsSlice();
                }
            }

            if (rejected)
                throw MapRejectedReason(rejectedReason);

            if (settledValue.IsUndefined() || settledValue.IsNull())
                return null;

            constraint.BeginJsSlice();
            try
            {
                var serializer = new Jint.Native.Json.JsonSerializer(engine);
                var jsonVal = serializer.Serialize(settledValue);
                return jsonVal.IsUndefined() || jsonVal.IsNull() ? null : jsonVal.AsString();
            }
            catch (JavaScriptException jsEx)
            {
                throw MapJavaScriptException(jsEx);
            }
            finally
            {
                constraint.EndJsSlice();
            }
        }
        finally
        {
            constraint.EndInvocation();
            try { invocationCts.Cancel(); } catch { }
            for (int i = 0; i < pendingOps.Count; i++)
            {
                var task = pendingOps[i].Task;
                if (task.IsFaulted)
                {
                    _ = task.Exception;
                }
                else if (!task.IsCompleted)
                {
                    _ = task.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
            pendingOps.Clear();
        }
    }

    private JsObject BuildContextObject(
        Engine engine,
        CompiledSourcePluginPayload payload,
        SourceConnectionContext connectionContext,
        List<PendingHostOp> pendingOps,
        Func<int> nextSubRequest,
        CancellationToken token)
    {
        var ctx = new JsObject(engine);

        string configJson = SourceConfigJson.SerializeStringMap(connectionContext.Config);
        ctx.FastSetDataProperty("config", new JsonParser(engine).Parse(configJson));
        ctx.FastSetDataProperty("baseUri", new JsString(connectionContext.Source.BaseUri ?? string.Empty));
        ctx.FastSetDataProperty("deviceId", new JsString(connectionContext.DeviceId));
        ctx.FastSetDataProperty("locale", new JsString(connectionContext.Locale));
        ctx.FastSetDataProperty("hasSecret", new ClrFunction(engine, "hasSecret", (_, args) =>
        {
            string key = args.Length > 0 && args[0].IsString() ? args[0].AsString() : string.Empty;
            bool exists = !string.IsNullOrEmpty(key) &&
                          connectionContext.Secrets.TryGetValue(key, out var val) &&
                          !string.IsNullOrEmpty(val);
            return exists ? JsBoolean.True : JsBoolean.False;
        }));

        // ctx.http
        var httpObj = new JsObject(engine);
        httpObj.FastSetDataProperty("request", new ClrFunction(engine, "request", (_, args) =>
        {
            var manual = engine.Advanced.RegisterPromise();
            if (nextSubRequest() > HostHttpProxy.MaxSubRequestsPerCall)
            {
                manual.Reject(CreateCodedError(engine, "PluginHostBlocked", "Sub-request limit exceeded."));
                return manual.Promise;
            }
            if (args.Length == 0 || !args[0].IsObject())
            {
                manual.Reject(CreateCodedError(engine, "InvalidAddress", "HTTP request options object is required."));
                return manual.Promise;
            }
            PluginHttpRequestDto? dto;
            try
            {
                var serializer = new Jint.Native.Json.JsonSerializer(engine);
                var serialized = serializer.Serialize(args[0]);
                dto = serialized.IsString()
                    ? System.Text.Json.JsonSerializer.Deserialize(serialized.AsString(), SourcePluginJsonContext.Default.PluginHttpRequestDto)
                    : null;
            }
            catch
            {
                dto = null;
            }
            if (dto is null)
            {
                manual.Reject(CreateCodedError(engine, "InvalidAddress", "Invalid HTTP request options."));
                return manual.Promise;
            }

            var task = _httpProxy.SendPluginApiRequestAsync(
                dto,
                payload.Descriptor.Permissions,
                connectionContext,
                payload.Descriptor.Capabilities.CertificatePinning,
                token);
            pendingOps.Add(new PendingHostOp(task, manual));
            return manual.Promise;
        }));
        ctx.FastSetDataProperty("http", httpObj);

        // LX adapters use bounded delays for request timeouts. Drain callbacks only
        // on the owning engine's promise pump and cancel all timers when the call ends.
        int delayCount = 0;
        long delayStart = 0;
        ctx.FastSetDataProperty("delay", new ClrFunction(engine, "delay", (_, args) =>
        {
            if (args.Length != 1 || !args[0].IsNumber() || !double.IsFinite(args[0].AsNumber()) || ++delayCount > 32)
                throw new JavaScriptException(CreateCodedError(engine, "PluginTimeout", "Invalid or excessive delay."));
            if (delayCount == 1) delayStart = Stopwatch.GetTimestamp();
            double remaining = 10000 - Stopwatch.GetElapsedTime(delayStart).TotalMilliseconds;
            if (remaining <= 0)
                throw new JavaScriptException(CreateCodedError(engine, "PluginTimeout", "Delay budget exceeded."));
            int milliseconds = (int)Math.Clamp(args[0].AsNumber(), 0, remaining);
            var manual = engine.Advanced.RegisterPromise();
            pendingOps.Add(new PendingHostOp(Task.Delay(milliseconds, token), manual));
            return manual.Promise;
        }));

        // Only construct ten crypto functions for calls that use them. Never cache a
        // connection's secrets on the engine, which can be reused by another account.
        JsObject? crypto = null;
        var cryptoGetter = new ClrFunction(engine, "get crypto", (_, _) => crypto ??= CreateCrypto(engine, connectionContext));
        ctx.DefineOwnProperty("crypto", new GetSetPropertyDescriptor(cryptoGetter, JsValue.Undefined, true, true));

        // ctx.log (secret-scrubbed, rate-limited)
        int logCount = 0;
        var logObj = new JsObject(engine);
        logObj.FastSetDataProperty("info", new ClrFunction(engine, "info", (_, args) =>
        {
            if (Interlocked.Increment(ref logCount) <= 16)
                _logger.LogInformation("SourcePlugin[{PluginId}]: {Message}", payload.Descriptor.Id, ScrubLog(ArgText(args, 0), connectionContext.Secrets));
            return JsValue.Undefined;
        }));
        logObj.FastSetDataProperty("warn", new ClrFunction(engine, "warn", (_, args) =>
        {
            if (Interlocked.Increment(ref logCount) <= 16)
                _logger.LogWarning("SourcePlugin[{PluginId}]: {Message}", payload.Descriptor.Id, ScrubLog(ArgText(args, 0), connectionContext.Secrets));
            return JsValue.Undefined;
        }));
        ctx.FastSetDataProperty("log", logObj);

        // ctx.fail(code)
        ctx.FastSetDataProperty("fail", new ClrFunction(engine, "fail", (_, args) =>
        {
            string code = ArgText(args, 0);
            throw new JavaScriptException(CreateCodedError(engine, string.IsNullOrWhiteSpace(code) ? "ConnectionFailed" : code, code));
        }));

        return ctx;
    }

    private static JsObject CreateCrypto(Engine engine, SourceConnectionContext connectionContext)
    {
        var cryptoObj = new JsObject(engine);
        cryptoObj.FastSetDataProperty("md5", new ClrFunction(engine, "md5", (_, args) =>
            new JsString(HostCryptoHost.Md5Hex(ArgText(args, 0)))));
        cryptoObj.FastSetDataProperty("sha256", new ClrFunction(engine, "sha256", (_, args) =>
            new JsString(HostCryptoHost.Sha256Hex(ArgText(args, 0)))));
        cryptoObj.FastSetDataProperty("hmacSha256", new ClrFunction(engine, "hmacSha256", (_, args) =>
            new JsString(HostCryptoHost.HmacSha256Hex(ArgText(args, 0), ArgText(args, 1)))));
        cryptoObj.FastSetDataProperty("md5Secret", new ClrFunction(engine, "md5Secret", (_, args) =>
            new JsString(HostCryptoHost.Md5Hex(ArgText(args, 0), connectionContext.Secrets))));
        cryptoObj.FastSetDataProperty("sha256Secret", new ClrFunction(engine, "sha256Secret", (_, args) =>
            new JsString(HostCryptoHost.Sha256Hex(ArgText(args, 0), connectionContext.Secrets))));
        cryptoObj.FastSetDataProperty("hmacSha256Secret", new ClrFunction(engine, "hmacSha256Secret", (_, args) =>
            new JsString(HostCryptoHost.HmacSha256Hex(ArgText(args, 0), ArgText(args, 1), connectionContext.Secrets))));
        cryptoObj.FastSetDataProperty("randomHex", new ClrFunction(engine, "randomHex", (_, args) =>
            new JsString(HostCryptoHost.RandomHex(args.Length > 0 && args[0].IsNumber() ? (int)args[0].AsNumber() : 16))));
        cryptoObj.FastSetDataProperty("base64Encode", new ClrFunction(engine, "base64Encode", (_, args) =>
            new JsString(HostCryptoHost.Base64Encode(ArgText(args, 0)))));
        cryptoObj.FastSetDataProperty("base64EncodeSecret", new ClrFunction(engine, "base64EncodeSecret", (_, args) =>
            new JsString(HostCryptoHost.Base64Encode(ArgText(args, 0), connectionContext.Secrets))));
        cryptoObj.FastSetDataProperty("base64Decode", new ClrFunction(engine, "base64Decode", (_, args) =>
            new JsString(HostCryptoHost.Base64Decode(ArgText(args, 0)))));
        return cryptoObj;
    }

    private static void SettleHostOp(Engine engine, PendingHostOp op)
    {
        if (op.Task.IsFaulted)
        {
            Exception? inner = op.Task.Exception?.GetBaseException();
            if (inner is WebDavCertificateException certEx)
            {
                // Preserve TLS certificate trust prompt exception by propagating it out of the invocation.
                throw certEx;
            }
            string code = inner is WebDavException dav ? dav.Code : "ConnectionFailed";
            op.Manual.Reject(CreateCodedError(engine, code, code));
            return;
        }
        if (op.Task.IsCanceled)
        {
            op.Manual.Reject(CreateCodedError(engine, "Cancelled", "Cancelled"));
            return;
        }
        if (op.Task is not Task<PluginHttpResponseDto> response)
        {
            op.Manual.Resolve(JsValue.Undefined);
            return;
        }
        string responseJson = System.Text.Json.JsonSerializer.Serialize(response.Result, SourcePluginJsonContext.Default.PluginHttpResponseDto);
        op.Manual.Resolve(new JsonParser(engine).Parse(responseJson));
    }

    private static JsObject CreateCodedError(Engine engine, string code, string message)
    {
        var err = new JsObject(engine);
        err.FastSetDataProperty("code", new JsString(code));
        err.FastSetDataProperty("message", new JsString(message));
        return err;
    }

    private static WebDavException MapJavaScriptException(JavaScriptException ex) =>
        MapRejectedReason(ex.Error);

    private static WebDavException MapRejectedReason(JsValue reason)
    {
        string? code = null;
        if (reason is ObjectInstance obj)
        {
            var codeProp = obj.Get("code");
            if (codeProp.IsString()) code = codeProp.AsString();
        }
        else if (reason.IsString())
        {
            code = reason.AsString();
        }

        return new WebDavException(NormalizeErrorCode(code));
    }

    private static string NormalizeErrorCode(string? raw) => raw switch
    {
        "AuthenticationRequired" or "AuthenticationFailed" => "AuthenticationFailed",
        "ResourceMissing" or "NotFound" => "ResourceMissing",
        "InvalidAddress" => "InvalidAddress",
        "InvalidDirectoryResponse" => "InvalidDirectoryResponse",
        "InvalidRedirect" => "InvalidRedirect",
        "PluginHostBlocked" => "PluginHostBlocked",
        "PluginInvalid" => "PluginInvalid",
        "PluginTimeout" => "PluginTimeout",
        "PluginMemoryLimit" => "PluginMemoryLimit",
        "TlsConnectionFailed" => "TlsConnectionFailed",
        "Cancelled" => "Cancelled",
        _ => "ConnectionFailed"
    };

    private static string ArgText(JsValue[] args, int index) =>
        index < args.Length && !args[index].IsUndefined() && !args[index].IsNull()
            ? args[index].ToString()
            : string.Empty;

    private static string ScrubLog(string message, IReadOnlyDictionary<string, string> secrets)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;
        string trimmed = message.Length > 256 ? message[..256] : message;
        foreach (var secret in secrets.Values)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
                trimmed = trimmed.Replace(secret, "***", StringComparison.Ordinal);
        }
        return trimmed;
    }

    private void RecordFatal(string pluginId, string contentHash, string probeKey, string reason, bool immediate)
    {
        int count = _consecutiveFatals.AddOrUpdate(probeKey, 1, static (_, c) => c + 1);
        if (immediate || count == FatalFailuresBeforeQuarantine)
        {
            _onFatalFailure?.Invoke(pluginId, contentHash, reason);
        }
    }

    public void InvalidatePlugin(string pluginId)
    {
        if (_buckets.TryRemove(pluginId + "#background", out var bg))
            bg.Dispose();
        if (_buckets.TryRemove(pluginId + "#interactive", out var fg))
            fg.Dispose();
    }

    private void SweepIdleEngines(object? state)
    {
        if (_disposed) return;
        var cutoff = DateTimeOffset.UtcNow - IdleEngineLifetime;
        foreach (var bucket in _buckets.Values)
            bucket.SweepIdle(cutoff);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleSweepTimer.Dispose();
        foreach (var bucket in _buckets.Values) bucket.Dispose();
        _buckets.Clear();
    }

    private sealed record PendingHostOp(Task Task, ManualPromise Manual);

    private sealed class EngineSlot : IDisposable
    {
        public string ContentHash { get; }
        public Engine Engine { get; }
        public PluginExecutionConstraint Constraint { get; }
        public ObjectInstance Exports { get; }
        public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;

        private EngineSlot(string contentHash, Engine engine, PluginExecutionConstraint constraint, ObjectInstance exports)
        {
            ContentHash = contentHash;
            Engine = engine;
            Constraint = constraint;
            Exports = exports;
        }

        public static EngineSlot Create(CompiledSourcePluginPayload payload, int maxStatements, TimeSpan? maxCpuTime, long maxAllocatedBytes, CancellationToken token)
        {
            var constraint = new PluginExecutionConstraint(maxStatements, maxCpuTime, maxAllocatedBytes);
            var loader = new InMemoryPluginModuleLoader(payload.PreparedModules);
            var engine = new Engine(options =>
            {
                options.Strict(true);
                options.DisableStringCompilation(true);
                options.LimitRecursion(64);
                options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(250);
                options.Constraints.MaxArraySize = 1_000_000;
                options.Constraint(constraint);
                options.EnableModules(loader);
                // AllowClr() is intentionally NEVER enabled.
            });

            constraint.BeginInvocation(token);
            constraint.BeginJsSlice();
            ObjectInstance exports;
            try
            {
                token.ThrowIfCancellationRequested();
                exports = engine.Modules.Import(payload.EntryModuleKey);
                engine.Advanced.ProcessTasks();
            }
            catch
            {
                engine.Dispose();
                throw;
            }
            finally
            {
                constraint.EndInvocation();
            }

            return new EngineSlot(payload.Descriptor.ContentHash ?? string.Empty, engine, constraint, exports);
        }

        public void Dispose() => Engine.Dispose();
    }

    private sealed class PluginPoolBucket : IDisposable
    {
        private readonly SemaphoreSlim _concurrency = new(MaxEnginesPerPlugin, MaxEnginesPerPlugin);
        private readonly Stack<EngineSlot> _idle = new(MaxEnginesPerPlugin);
        private readonly object _gate = new();
        private bool _disposed;

        public async Task<EngineSlot> AcquireAsync(
            CompiledSourcePluginPayload payload,
            int maxStatements,
            TimeSpan? maxCpuTime,
            long maxAllocatedBytes,
            CancellationToken token)
        {
            await _concurrency.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string hash = payload.Descriptor.ContentHash ?? string.Empty;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    while (_idle.Count > 0)
                    {
                        var candidate = _idle.Pop();
                        if (string.Equals(candidate.ContentHash, hash, StringComparison.Ordinal))
                            return candidate;
                        candidate.Dispose();
                    }
                }
                return EngineSlot.Create(payload, maxStatements, maxCpuTime, maxAllocatedBytes, token);
            }
            catch
            {
                _concurrency.Release();
                throw;
            }
        }

        public void Release(EngineSlot slot, bool discard)
        {
            bool keep = false;
            if (!discard)
            {
                lock (_gate)
                {
                    if (!_disposed && _idle.Count < MaxEnginesPerPlugin)
                    {
                        slot.LastUsedUtc = DateTimeOffset.UtcNow;
                        _idle.Push(slot);
                        keep = true;
                    }
                }
            }
            if (!keep) slot.Dispose();
            _concurrency.Release();
        }

        public void SweepIdle(DateTimeOffset cutoff)
        {
            List<EngineSlot>? toDispose = null;
            lock (_gate)
            {
                if (_disposed || _idle.Count == 0) return;
                var retained = new List<EngineSlot>(_idle.Count);
                while (_idle.Count > 0)
                {
                    var slot = _idle.Pop();
                    if (slot.LastUsedUtc < cutoff) (toDispose ??= []).Add(slot);
                    else retained.Add(slot);
                }
                for (int i = retained.Count - 1; i >= 0; i--) _idle.Push(retained[i]);
            }
            if (toDispose is not null)
                foreach (var slot in toDispose) slot.Dispose();
        }

        public void Dispose()
        {
            List<EngineSlot> toDispose;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                toDispose = [.. _idle];
                _idle.Clear();
            }
            foreach (var slot in toDispose) slot.Dispose();
            // Do NOT dispose _concurrency while in-flight borrowers may still exit through Release();
            // SemaphoreSlim never touches AvailableWaitHandle here, so it owns no unmanaged kernel handle.
        }
    }
}
