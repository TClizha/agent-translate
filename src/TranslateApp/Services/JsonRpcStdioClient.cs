using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgyTranslate.Services;

public sealed class JsonRpcStdioClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly CancellationTokenSource _readerCts = new();
    private readonly List<string> _recentStderr = new();
    private readonly object _stderrLock = new();
    private long _nextId;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private int _disposed;

    public event Action<string, JsonNode?>? NotificationReceived;
    public event Func<long, string, JsonNode?, Task<JsonNode?>>? ServerRequestReceived;
    public event Action<string>? Exited;

    public bool IsAlive => !_process.HasExited;

    public string RecentStderr
    {
        get
        {
            lock (_stderrLock) return string.Join("\n", _recentStderr);
        }
    }

    private JsonRpcStdioClient(Process process)
    {
        _process = process;
        _stdin = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false))
        {
            AutoFlush = true,
            NewLine = "\n"
        };
    }

    private static readonly char[] CmdUnsafeChars = ['&', '|', '<', '>', '^', '%', '!', '"', '\r', '\n', '`', '\0'];

    public static JsonRpcStdioClient Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !Path.IsPathFullyQualified(fileName))
            throw new ArgumentException("CLI 可执行文件路径必须为有效绝对路径。", nameof(fileName));

        var fullFile = Path.GetFullPath(fileName);
        if (!File.Exists(fullFile))
            throw new FileNotFoundException($"未找到 CLI 可执行文件：{fullFile}", fullFile);

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // .cmd / .bat launchers on Windows must be invoked via cmd.exe when UseShellExecute=false
        var ext = Path.GetExtension(fullFile);
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            ValidateSafeForCmd(fullFile, "CLI 路径");
            foreach (var arg in arguments)
            {
                ValidateSafeForCmd(arg, "启动参数");
            }

            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            var escapedArgs = arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
            var joinedArgs = string.Join(" ", escapedArgs);
            var cmdLine = string.IsNullOrEmpty(joinedArgs)
                ? $"\"{fullFile}\""
                : $"\"{fullFile}\" {joinedArgs}";
            psi.Arguments = $"/d /s /c \"{cmdLine}\"";
        }
        else
        {
            psi.FileName = fullFile;
            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动子进程：{fullFile}");

        var client = new JsonRpcStdioClient(process);
        client.StartReadLoops();
        return client;
    }

    private static void ValidateSafeForCmd(string value, string fieldLabel)
    {
        if (value.IndexOfAny(CmdUnsafeChars) >= 0)
            throw new ArgumentException($"{fieldLabel}包含不安全的命令解释器字符，已拒绝执行。");
    }

    private void StartReadLoops()
    {
        _stdoutTask = Task.Run(ReadStdoutLoopAsync);
        _stderrTask = Task.Run(ReadStderrLoopAsync);
    }

    private async Task ReadStdoutLoopAsync()
    {
        try
        {
            using var reader = _process.StandardOutput;
            while (!_readerCts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_readerCts.Token).ConfigureAwait(false);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonNode? msg;
                try
                {
                    msg = JsonNode.Parse(line);
                }
                catch
                {
                    continue;
                }

                if (msg is not JsonObject obj) continue;

                var hasId = obj.TryGetPropertyValue("id", out var idNode) && idNode != null;
                var hasMethod = obj.TryGetPropertyValue("method", out var methodNode) && methodNode != null;

                if (hasId && !hasMethod)
                {
                    if (TryReadId(idNode!, out var id) && _pending.TryRemove(id, out var tcs))
                    {
                        if (obj.TryGetPropertyValue("error", out var errNode) && errNode != null)
                        {
                            var errMsg = errNode["message"]?.GetValue<string>() ?? errNode.ToJsonString();
                            tcs.TrySetException(new InvalidOperationException($"RPC 错误: {errMsg}"));
                        }
                        else
                        {
                            tcs.TrySetResult(obj["result"]);
                        }
                    }
                    continue;
                }

                if (hasMethod && !hasId)
                {
                    var method = methodNode!.GetValue<string>();
                    NotificationReceived?.Invoke(method, obj["params"]);
                    continue;
                }

                if (hasMethod && hasId && TryReadId(idNode!, out var reqId))
                {
                    var method = methodNode!.GetValue<string>();
                    _ = HandleServerRequestAsync(reqId, method, obj["params"]);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            FailAllPending(new IOException($"JSON-RPC 读取中断: {ex.Message}", ex));
        }
        finally
        {
            var reason = string.IsNullOrWhiteSpace(RecentStderr)
                ? "子进程已退出"
                : $"子进程已退出: {RecentStderr}";
            FailAllPending(new IOException(reason));
            Exited?.Invoke(reason);
        }
    }

    private async Task ReadStderrLoopAsync()
    {
        try
        {
            using var reader = _process.StandardError;
            while (!_readerCts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_readerCts.Token).ConfigureAwait(false);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                lock (_stderrLock)
                {
                    _recentStderr.Add(line.Trim());
                    if (_recentStderr.Count > 25) _recentStderr.RemoveAt(0);
                }
            }
        }
        catch
        {
            // Ignore shutdown errors
        }
    }

    private async Task HandleServerRequestAsync(long reqId, string method, JsonNode? parameters)
    {
        try
        {
            if (ServerRequestReceived != null)
            {
                var result = await ServerRequestReceived.Invoke(reqId, method, parameters).ConfigureAwait(false);
                await SendRawAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = reqId,
                    ["result"] = result ?? new JsonObject()
                }).ConfigureAwait(false);
                return;
            }

            await SendRawAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["error"] = new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = $"Client does not allow interactive tool/permission requests: {method}"
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            // Ignore broken pipe during shutdown
        }
    }

    public async Task<JsonNode?> RequestAsync(
        string method,
        JsonNode? parameters,
        CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout.HasValue) linkedCts.CancelAfter(timeout.Value);

        await using var reg = linkedCts.Token.Register(() =>
        {
            if (_pending.TryRemove(id, out var pendingTcs))
            {
                pendingTcs.TrySetCanceled(ct.IsCancellationRequested ? ct : linkedCts.Token);
            }
        });

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters != null) payload["params"] = parameters;

        await SendRawAsync(payload, ct).ConfigureAwait(false);
        return await tcs.Task.ConfigureAwait(false);
    }

    public Task NotifyAsync(string method, JsonNode? parameters = null, CancellationToken ct = default)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters != null) payload["params"] = parameters;
        return SendRawAsync(payload, ct);
    }

    private async Task SendRawAsync(JsonObject obj, CancellationToken ct = default)
    {
        var json = obj.ToJsonString();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stdin.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private static bool TryReadId(JsonNode node, out long id)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue<long>(out id)) return true;
            if (val.TryGetValue<string>(out var s) && long.TryParse(s, out id)) return true;
        }
        id = 0;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _readerCts.Cancel();
        try
        {
            if (!_process.HasExited)
            {
                try { _stdin.Close(); } catch { }
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may already have exited
        }

        try
        {
            if (_stdoutTask != null) await _stdoutTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch { }
        try
        {
            if (_stderrTask != null) await _stderrTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch { }

        _process.Dispose();
        _writeLock.Dispose();
        _readerCts.Dispose();
    }
}
