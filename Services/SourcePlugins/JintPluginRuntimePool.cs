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
    private readonly object _poolGate = new();
    private readonly Dictionary<string, PluginPoolBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _consecutiveFatals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _probedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _idleSweepTimer;
    private volatile bool _disposed;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _stopping;

    public JintPluginRuntimePool(
        HostHttpProxy httpProxy,
        ILogger logger,
        Action<string, string>? beginProbe = null,
        Action<string, string>? markProbeHealthy = null,
        Action<string, string, string>? onFatalFailure = null)
    {
        _stopping = _shutdown.Token;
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
        payload.ThrowIfRetired();
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(
            token, connectionContext.Retirement, payload.Retirement, _stopping);
        token = scope.Token;
        string executionHash = payload.Descriptor.ExecutionHash ?? throw new WebDavException("PluginInvalid");
        string probeKey = $"{pluginId}|{executionHash}";
        string bucketKey = lane == PluginExecutionLane.Interactive ? pluginId + "#interactive" : pluginId + "#background";

        token.ThrowIfCancellationRequested();
        // Reject a stale provider during the service's asynchronous quarantine/rescan.
        if (_consecutiveFatals.TryGetValue(probeKey, out int failures) && failures >= FatalFailuresBeforeQuarantine)
            throw new WebDavException("PluginQuarantined");
        PluginPoolBucket bucket;
        lock (_poolGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_buckets.TryGetValue(bucketKey, out bucket!))
                _buckets[bucketKey] = bucket = new PluginPoolBucket();
            bucket.Borrowers++;
        }
        bool startedProbe = _probedKeys.TryAdd(probeKey, 0);
        EngineSlot? slot = null;
        bool discardSlot = connectionContext.IsDraft || connectionContext.Source.Id <= 0;
        try
        {
            if (startedProbe) _beginProbe?.Invoke(pluginId, executionHash);
            // Import executes top-level JS. Count failures and honor cancellation just like an export.
            slot = await bucket.AcquireAsync(payload, connectionContext, maxStatements, maxCpuTime, maxAllocatedBytes, token).ConfigureAwait(false);
            payload.ThrowIfRetired();
            token.ThrowIfCancellationRequested();
            string? result = await ExecuteOnSlotAsync(
                slot, payload, exportName, envelope, connectionContext,
                maxStatements, maxCpuTime, maxAllocatedBytes, token).ConfigureAwait(false);
            payload.ThrowIfRetired();
            token.ThrowIfCancellationRequested();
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
            RecordFatal(pluginId, executionHash, probeKey, $"Timeout/statement limit: {ex.Message}", immediate: false);
            throw new WebDavException("PluginTimeout");
        }
        catch (PluginMemoryLimitException ex)
        {
            discardSlot = true;
            RecordFatal(pluginId, executionHash, probeKey, $"Memory allocation limit: {ex.Message}", immediate: false);
            throw new WebDavException("PluginMemoryLimit");
        }
        catch (RecursionDepthOverflowException)
        {
            discardSlot = true;
            RecordFatal(pluginId, executionHash, probeKey, "Maximum call stack recursion depth exceeded.", immediate: false);
            throw new WebDavException("PluginInvalid");
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            discardSlot = true;
            RecordFatal(pluginId, executionHash, probeKey, "Regular expression execution timed out.", immediate: false);
            throw new WebDavException("PluginTimeout");
        }
        catch (WebDavException ex)
        {
            if (slot is null && ex.Code == "PluginInvalid")
                RecordFatal(pluginId, executionHash, probeKey, "Invalid module.", immediate: false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            discardSlot = true;
            _logger.LogWarning("Source plugin {PluginId} export {Export} failed ({ExceptionType})", pluginId, exportName, ex.GetType().Name);
            RecordFatal(pluginId, executionHash, probeKey, $"Runtime error: {ex.GetType().Name}", immediate: false);
            throw new WebDavException(slot is null ? "PluginInvalid" : "ConnectionFailed");
        }
        finally
        {
            try
            {
                if (slot is not null) bucket.Release(slot, discardSlot || token.IsCancellationRequested);
            }
            finally
            {
                lock (_poolGate)
                {
                    if (--bucket.Borrowers == 0 && bucket.Empty) _buckets.Remove(bucketKey);
                }
                if (startedProbe) _markProbeHealthy?.Invoke(pluginId, executionHash);
            }
        }
    }

    internal void ReportInvalidItems(string pluginId, int count) =>
        _logger.LogWarning("Source plugin {PluginId}: skipped {Count} invalid discovery items", pluginId, count);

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
                if (exportName == "browse")
                {
                    // Distinguish the root and first page from real opaque identifiers.
                    if (envelope.NodeId is null) inputJs.AsObject().Set("nodeId", JsValue.Null, true);
                    if (envelope.Cursor is null) inputJs.AsObject().Set("cursor", JsValue.Null, true);
                }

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

            // Only an explicit JS null permits a lower download quality.
            if (exportName == "resolveDownload" && settledValue.IsUndefined())
                throw new WebDavException("InvalidDirectoryResponse");
            if (settledValue.IsUndefined() || settledValue.IsNull())
                return null;

            constraint.BeginJsSlice();
            try
            {
                var serializer = new Jint.Native.Json.JsonSerializer(engine);
                var jsonVal = serializer.Serialize(settledValue);
                if (exportName == "resolveDownload" && (!jsonVal.IsString() || jsonVal.AsString() == "null"))
                    throw new WebDavException("InvalidDirectoryResponse");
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
        if (payload.Descriptor.Permissions.Account is not null)
            ctx.FastSetDataProperty("accountId", new JsString(connectionContext.AccountGrant?.Identity ?? ""));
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

            var task = dto.Account && payload.Descriptor.Permissions.Account is SourceAccountProfile profile
                ? profile.RequestAsync(_httpProxy.AccountClient, connectionContext, dto, token)
                : _httpProxy.SendPluginApiRequestAsync(dto, payload.Descriptor.Permissions, connectionContext,
                    payload.Descriptor.Capabilities.CertificatePinning, token);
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

        // One budget per invocation across all enabled levels.
        int logCount = 0;
        JsValue WriteLog(LogLevel level, JsValue[] args)
        {
            if (_logger.IsEnabled(level) && Interlocked.Increment(ref logCount) <= 16)
            {
                string message = ScrubLog(ArgText(args, 0), connectionContext.Secrets);
                _logger.Log(level, "SourcePlugin[{PluginId}]: {Message}", payload.Descriptor.Id, message);
            }
            return JsValue.Undefined;
        }

        var logObj = new JsObject(engine);
        logObj.FastSetDataProperty("debug", new ClrFunction(engine, "debug", (_, args) => WriteLog(LogLevel.Debug, args)));
        logObj.FastSetDataProperty("info", new ClrFunction(engine, "info", (_, args) => WriteLog(LogLevel.Information, args)));
        logObj.FastSetDataProperty("warn", new ClrFunction(engine, "warn", (_, args) => WriteLog(LogLevel.Warning, args)));
        logObj.FastSetDataProperty("error", new ClrFunction(engine, "error", (_, args) => WriteLog(LogLevel.Error, args)));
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
        "TrackUnavailable" => "TrackUnavailable",
        "PlaybackRequestFailed" => "PlaybackRequestFailed",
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

    private static readonly System.Buffers.SearchValues<string> SensitiveLogMarkers = System.Buffers.SearchValues.Create(
        ["http://", "https://", "authorization", "bearer ", "cookie", "token", "password", "secret"],
        StringComparison.OrdinalIgnoreCase);

    private static string ScrubLog(string message, IReadOnlyDictionary<string, string> secrets)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;
        // Bound work on untrusted data. Redact before truncation so a secret spanning the cut cannot leak.
        if (message.Length > 4096 || message.AsSpan().ContainsAny(SensitiveLogMarkers))
            return "[plugin log omitted]";
        foreach (var secret in secrets.Values)
        {
            if (!string.IsNullOrEmpty(secret))
                message = message.Replace(secret, secret.Length < 3 ? "*" : "***", StringComparison.Ordinal);
        }
        message = message.ReplaceLineEndings(" ");
        return message.Length > 256 ? message[..256] : message;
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
        InvalidateLane(pluginId + "#background");
        InvalidateLane(pluginId + "#interactive");
    }

    private void InvalidateLane(string key)
    {
        // Keep the semaphore until all in-flight callers (including waiters) have returned.
        lock (_poolGate)
        {
            if (!_buckets.TryGetValue(key, out var bucket)) return;
            bucket.SweepIdle(DateTimeOffset.MaxValue);
            if (bucket.Borrowers == 0) _buckets.Remove(key);
        }
    }

    private void SweepIdleEngines(object? state)
    {
        if (_disposed) return;
        var cutoff = DateTimeOffset.UtcNow - IdleEngineLifetime;
        lock (_poolGate)
        {
            foreach (var (key, bucket) in _buckets)
            {
                bucket.SweepIdle(cutoff);
                if (bucket.Borrowers == 0 && bucket.Empty) _buckets.Remove(key);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleSweepTimer.Dispose();
        _shutdown.Cancel();
        _shutdown.Dispose();
        lock (_poolGate)
        {
            foreach (var bucket in _buckets.Values) bucket.Dispose();
            _buckets.Clear();
        }
    }

    private sealed record PendingHostOp(Task Task, ManualPromise Manual);

    private sealed class EngineSlot : IDisposable
    {
        private readonly WeakReference<SourceConnectionContext> _owner;
        private readonly CancellationTokenRegistration _registration;
        private readonly int _revision;
        private readonly string _contentHash;
        public int SourceId { get; }

        public bool Expired => !_owner.TryGetTarget(out var owner) || owner.Retirement.IsCancellationRequested;
        public bool Matches(SourceConnectionContext context, string contentHash) =>
            _owner.TryGetTarget(out var owner) && ReferenceEquals(owner, context) &&
            SourceId == context.Source.Id && _revision == context.Source.ConfigurationRevision &&
            _contentHash == contentHash;
        public Engine Engine { get; }
        public PluginExecutionConstraint Constraint { get; }
        public ObjectInstance Exports { get; }
        public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;

        private EngineSlot(PluginPoolBucket bucket, SourceConnectionContext context, string contentHash,
            Engine engine, PluginExecutionConstraint constraint, ObjectInstance exports)
        {
            // Exactly one context is created per authenticated session. Never index by account data.
            _owner = new(context);
            SourceId = context.Source.Id;
            _revision = context.Source.ConfigurationRevision;
            _contentHash = contentHash;
            _registration = context.Retirement.UnsafeRegister(
                static state => ((PluginPoolBucket)state!).SweepIdle(DateTimeOffset.MinValue), bucket);
            Engine = engine;
            Constraint = constraint;
            Exports = exports;
        }

        public static EngineSlot Create(PluginPoolBucket bucket, CompiledSourcePluginPayload payload,
            SourceConnectionContext context, int maxStatements, TimeSpan? maxCpuTime,
            long maxAllocatedBytes, CancellationToken token)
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

            return new EngineSlot(bucket, context, payload.Descriptor.ContentHash ?? string.Empty, engine, constraint, exports);
        }

        public void Dispose()
        {
            _registration.Unregister();
            Engine.Dispose();
        }
    }

    private sealed class PluginPoolBucket : IDisposable
    {
        private readonly SemaphoreSlim _concurrency = new(MaxEnginesPerPlugin, MaxEnginesPerPlugin);
        private readonly List<EngineSlot> _idle = new(MaxEnginesPerPlugin);
        private readonly object _gate = new();
        private bool _disposed;
        public int Borrowers; // Includes semaphore waiters. Protected by the parent pool gate.
        public bool Empty { get { lock (_gate) return _idle.Count == 0; } }

        public async Task<EngineSlot> AcquireAsync(CompiledSourcePluginPayload payload,
            SourceConnectionContext context, int maxStatements, TimeSpan? maxCpuTime,
            long maxAllocatedBytes, CancellationToken token)
        {
            await _concurrency.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string hash = payload.Descriptor.ContentHash ?? string.Empty;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!context.IsDraft && context.Source.Id > 0)
                    {
                        for (int i = _idle.Count - 1; i >= 0; i--)
                        {
                            var candidate = _idle[i];
                            if (candidate.SourceId != context.Source.Id) continue;
                            _idle.RemoveAt(i);
                            if (candidate.Matches(context, hash)) return candidate;
                            candidate.Dispose();
                        }
                    }
                    // The idle set and active calls share a single per-lane engine budget.
                    if (_idle.Count > _concurrency.CurrentCount)
                    {
                        var oldest = _idle[0];
                        _idle.RemoveAt(0);
                        oldest.Dispose();
                    }
                }
                token.ThrowIfCancellationRequested();
                return EngineSlot.Create(this, payload, context, maxStatements, maxCpuTime, maxAllocatedBytes, token);
            }
            catch
            {
                _concurrency.Release();
                throw;
            }
        }

        public void Release(EngineSlot slot, bool discard)
        {
            try
            {
                lock (_gate)
                {
                    if (!_disposed && !discard && !slot.Expired && _idle.Count < MaxEnginesPerPlugin)
                    {
                        slot.LastUsedUtc = DateTimeOffset.UtcNow;
                        _idle.Add(slot);
                        return;
                    }
                }
                slot.Dispose();
            }
            finally { _concurrency.Release(); }
        }

        public void SweepIdle(DateTimeOffset cutoff)
        {
            lock (_gate)
            {
                for (int i = _idle.Count - 1; i >= 0; i--)
                {
                    var slot = _idle[i];
                    if (slot.LastUsedUtc >= cutoff && !slot.Expired) continue;
                    _idle.RemoveAt(i);
                    slot.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                foreach (var slot in _idle) slot.Dispose();
                _idle.Clear();
            }
            // Borrowers still release the semaphore. Its AvailableWaitHandle was never created.
        }
    }
}
