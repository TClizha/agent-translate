using System.Diagnostics;
using System.IO;
using System.Text;

namespace AgyTranslate.Services;

/// <summary>
/// Shared hardened stdio subprocess transport used by both JSON-RPC (ACP / Codex)
/// and NDJSON (Claude Code / Pi RPC) protocol clients.
/// </summary>
public sealed class StdioProcessPipe : IAsyncDisposable
{
    private const int MaxStdoutLineChars = 4 * 1024 * 1024; // 4M chars cap against unbounded line OOM
    private const int MaxStderrLineChars = 64 * 1024;
    private static readonly char[] CmdUnsafeChars = ['&', '|', '<', '>', '^', '%', '!', '"', '\r', '\n', '`', '\0'];

    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<string> _recentStderr = new();

    private Task? _stdoutTask;
    private Task? _stderrTask;
    private int _started;
    private int _disposed;

    public bool IsAlive
    {
        get
        {
            try { return Volatile.Read(ref _disposed) == 0 && !_process.HasExited; }
            catch { return false; }
        }
    }

    public string LastStderr
    {
        get
        {
            lock (_recentStderr)
            {
                var raw = string.Join(Environment.NewLine, _recentStderr);
                return raw.Length > 1200 ? raw[^1200..] : raw;
            }
        }
    }

    public event Action<string>? LineReceived;
    public event Action<string>? StderrLineReceived;
    public event Action<int?>? Exited;

    private StdioProcessPipe(Process process)
    {
        _process = process;
        _stdin = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false))
        {
            AutoFlush = true,
            NewLine = "\n"
        };
    }

    /// <summary>
    /// Creates and spawns the subprocess without starting read loops yet so callers can subscribe
    /// to events before calling <see cref="StartReading"/> (preventing missed fast-exit events).
    /// </summary>
    public static StdioProcessPipe Create(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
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
            var escapedArgs = arguments.Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a);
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

        return new StdioProcessPipe(process);
    }

    public void StartReading()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _stdoutTask = Task.Run(ReadStdoutLoopAsync);
        _stderrTask = Task.Run(ReadStderrLoopAsync);
    }

    public static void ValidateSafeForCmd(string value, string fieldLabel)
    {
        if (value.IndexOfAny(CmdUnsafeChars) >= 0)
            throw new ArgumentException($"{fieldLabel}包含不安全的命令解释器字符，已拒绝执行。");
    }

    private async Task ReadStdoutLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await ReadBoundedLineAsync(_process.StandardOutput, MaxStdoutLineChars, _disposeCts.Token).ConfigureAwait(false);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    LineReceived?.Invoke(line);
                }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            int? exitCode = null;
            try
            {
                if (_process.HasExited) exitCode = _process.ExitCode;
            }
            catch { }

            try { Exited?.Invoke(exitCode); } catch { }
        }
    }

    private async Task ReadStderrLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await ReadBoundedLineAsync(_process.StandardError, MaxStderrLineChars, _disposeCts.Token).ConfigureAwait(false);
                if (line == null) break;
                var trimmed = line.Length > 500 ? line[..500] + "..." : line;
                lock (_recentStderr)
                {
                    _recentStderr.Add(trimmed);
                    if (_recentStderr.Count > 20) _recentStderr.RemoveAt(0);
                }
                try { StderrLineReceived?.Invoke(trimmed); } catch { }
            }
        }
        catch { }
    }

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[1];
        bool overflowed = false;

        while (true)
        {
            var n = await reader.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0)
                return sb.Length == 0 && !overflowed ? null : sb.ToString();

            var ch = buf[0];
            if (ch == '\n')
                return overflowed ? string.Empty : sb.ToString();
            if (ch == '\r')
                continue;

            if (!overflowed)
            {
                if (sb.Length < maxChars)
                    sb.Append(ch);
                else
                    overflowed = true;
            }
        }
    }

    public async Task WriteLineAsync(string line, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stdin.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _disposeCts.Cancel(); } catch { }
        try { _stdin.Close(); } catch { }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch { }

        try
        {
            if (_stdoutTask != null) await _stdoutTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            if (_stderrTask != null) await _stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch { }

        _process.Dispose();
        _stdin.Dispose();
        _writeLock.Dispose();
        _disposeCts.Dispose();
    }
}
