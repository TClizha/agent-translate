using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgyTranslate.Services;

/// <summary>
/// JSON-RPC 2.0 over stdio built on top of <see cref="StdioProcessPipe"/>.
/// Automatically rejects server-to-client tool/permission requests (-32601).
/// </summary>
public sealed class JsonRpcStdioClient : IAsyncDisposable
{
    private readonly StdioProcessPipe _pipe;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private long _nextId;
    private int _disposed;

    public bool IsAlive => Volatile.Read(ref _disposed) == 0 && _pipe.IsAlive;
    public string LastStderr => _pipe.LastStderr;

    public event Action<string, JsonNode?>? NotificationReceived;
    public event Action<int?>? Exited;

    private JsonRpcStdioClient(StdioProcessPipe pipe)
    {
        _pipe = pipe;
        _pipe.LineReceived += HandleLine;
        _pipe.Exited += OnPipeExited;
    }

    /// <summary>
    /// Creates the client without starting the read loops yet so the engine can subscribe
    /// to <see cref="NotificationReceived"/> and <see cref="Exited"/> before calling <see cref="StartReading"/> (W5-R1).
    /// </summary>
    public static JsonRpcStdioClient Create(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var pipe = StdioProcessPipe.Create(fileName, arguments, workingDirectory);
        return new JsonRpcStdioClient(pipe);
    }

    public void StartReading() => _pipe.StartReading();

    public static JsonRpcStdioClient Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var client = Create(fileName, arguments, workingDirectory);
        client.StartReading();
        return client;
    }

    private void OnPipeExited(int? exitCode)
    {
        var err = new IOException($"CLI 进程已退出 (code={exitCode?.ToString() ?? "unknown"})。{LastStderr}");
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(err);
        }

        try { Exited?.Invoke(exitCode); } catch { }
    }

    private void HandleLine(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{')) return;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(trimmed);
        }
        catch
        {
            return;
        }

        if (node is not JsonObject obj) return;

        var hasId = obj.TryGetPropertyValue("id", out var idNode) && idNode != null;
        var hasMethod = obj.TryGetPropertyValue("method", out var methodNode) && methodNode != null;

        // Response to our request
        if (hasId && !hasMethod)
        {
            if (TryGetLongId(idNode, out var id) && _pending.TryRemove(id, out var tcs))
            {
                if (obj.TryGetPropertyValue("error", out var errNode) && errNode != null)
                {
                    var msg = errNode["message"]?.GetValue<string>() ?? errNode.ToJsonString();
                    tcs.TrySetException(new InvalidOperationException($"RPC 错误: {msg}"));
                }
                else
                {
                    obj.TryGetPropertyValue("result", out var resultNode);
                    tcs.TrySetResult(resultNode);
                }
            }
            return;
        }

        // Server-to-client request: reject interactive/tool/permission callbacks cleanly
        if (hasId && hasMethod)
        {
            _ = SendMethodNotFoundAsync(idNode!.DeepClone());
            return;
        }

        // Notification
        if (hasMethod)
        {
            var method = methodNode!.GetValue<string>();
            obj.TryGetPropertyValue("params", out var paramsNode);
            try
            {
                NotificationReceived?.Invoke(method, paramsNode);
            }
            catch { }
        }
    }

    private async Task SendMethodNotFoundAsync(JsonNode idNode)
    {
        try
        {
            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode,
                ["error"] = new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = "Client does not allow interactive tool/permission requests."
                }
            };
            await _pipe.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task<JsonNode?> RequestAsync(
        string method,
        JsonNode? parameters = null,
        CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IsAlive)
            throw new InvalidOperationException($"CLI 进程未运行。{LastStderr}");

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters != null) payload["params"] = parameters;

        // Timeout covers BOTH stdin write AND waiting for response (prevents deadlocks on stalled stdin)
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout.HasValue) linkedCts.CancelAfter(timeout.Value);

        try
        {
            await _pipe.WriteLineAsync(payload.ToJsonString(), linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            throw new TimeoutException($"RPC 请求 '{method}' 写入超时。{LastStderr}");
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        using var reg = linkedCts.Token.Register(() =>
        {
            if (_pending.TryRemove(id, out var pendingTcs))
            {
                if (ct.IsCancellationRequested)
                    pendingTcs.TrySetCanceled(ct);
                else
                    pendingTcs.TrySetException(new TimeoutException($"RPC 请求 '{method}' 超时。{LastStderr}"));
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task NotifyAsync(string method, JsonNode? parameters = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters != null) payload["params"] = parameters;
        await _pipe.WriteLineAsync(payload.ToJsonString(), ct).ConfigureAwait(false);
    }

    private static bool TryGetLongId(JsonNode? node, out long id)
    {
        id = 0;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<long>(out id)) return true;
        if (jv.TryGetValue<string>(out var s) && long.TryParse(s, out id)) return true;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        await _pipe.DisposeAsync().ConfigureAwait(false);
    }
}
