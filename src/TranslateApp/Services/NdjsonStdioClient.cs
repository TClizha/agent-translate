using System.Text.Json.Nodes;

namespace AgyTranslate.Services;

/// <summary>
/// Bidirectional NDJSON (JSON Lines) client over stdio built on <see cref="StdioProcessPipe"/>.
/// Used by Claude Code (<c>--input-format stream-json --output-format stream-json</c>)
/// and Pi (<c>--mode rpc</c>).
/// </summary>
public sealed class NdjsonStdioClient : IAsyncDisposable
{
    private readonly StdioProcessPipe _pipe;
    private int _disposed;

    public bool IsAlive => Volatile.Read(ref _disposed) == 0 && _pipe.IsAlive;
    public string LastStderr => _pipe.LastStderr;

    public event Action<JsonObject>? MessageReceived;
    public event Action<int?>? Exited;

    private NdjsonStdioClient(StdioProcessPipe pipe)
    {
        _pipe = pipe;
        _pipe.LineReceived += HandleLine;
        _pipe.Exited += code =>
        {
            try { Exited?.Invoke(code); } catch { }
        };
    }

    /// <summary>
    /// Creates the client without starting the read loops yet so the engine can subscribe
    /// to <see cref="MessageReceived"/> and <see cref="Exited"/> before calling <see cref="StartReading"/> (W5-R1).
    /// </summary>
    public static NdjsonStdioClient Create(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var pipe = StdioProcessPipe.Create(fileName, arguments, workingDirectory);
        return new NdjsonStdioClient(pipe);
    }

    public void StartReading() => _pipe.StartReading();

    public static NdjsonStdioClient Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var client = Create(fileName, arguments, workingDirectory);
        client.StartReading();
        return client;
    }

    private void HandleLine(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{')) return;

        try
        {
            if (JsonNode.Parse(trimmed) is JsonObject obj)
            {
                MessageReceived?.Invoke(obj);
            }
        }
        catch { }
    }

    public Task SendAsync(JsonNode payload, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IsAlive)
            throw new InvalidOperationException($"CLI 进程未运行。{LastStderr}");

        return _pipe.WriteLineAsync(payload.ToJsonString(), ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _pipe.DisposeAsync().ConfigureAwait(false);
    }
}
