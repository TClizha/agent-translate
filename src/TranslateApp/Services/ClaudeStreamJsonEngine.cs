using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

/// <summary>
/// Bidirectional NDJSON streaming driver for Claude Code CLI
/// (<c>claude -p --input-format stream-json --output-format stream-json --include-partial-messages --verbose</c>).
/// </summary>
public sealed partial class ClaudeStreamJsonEngine : ITranslationEngine
{
    private static readonly HashSet<string> AllowedCliEfforts = new(StringComparer.OrdinalIgnoreCase)
    {
        "low", "medium", "high", "max", "minimal", "none"
    };

    public static bool IsValidCliModelId(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) &&
        !modelId.StartsWith('-') &&
        SafeCliModelIdRegex().IsMatch(modelId);

    public static bool IsValidCliEffort(string? effort) =>
        !string.IsNullOrWhiteSpace(effort) && AllowedCliEfforts.Contains(effort.Trim());

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}$", RegexOptions.Compiled)]
    private static partial Regex SafeCliModelIdRegex();
    private const string TranslatorSystemPrompt =
        "You are a fast, accurate translator. Translate user-provided text or text in images into natural, idiomatic target language. Output ONLY the translation. Never use tools, never explain, never add markdown fences.";

    public static readonly IReadOnlyList<string> DefaultEfforts = ["low", "medium", "high"];

    public static IReadOnlyList<ModelOption> CreateDefaultModels() =>
    [
        new ModelOption("claude-sonnet-4-6", "Claude Sonnet 4.6", [.. DefaultEfforts], "low"),
        new ModelOption("claude-haiku-4-5", "Claude Haiku 4.5", [.. DefaultEfforts], "low"),
        new ModelOption("claude-opus-4-6", "Claude Opus 4.6", [.. DefaultEfforts], "low")
    ];

    public static IReadOnlyList<string> BuildFixedSecurityPrefix() =>
    [
        "-p",
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--include-partial-messages",
        "--verbose",
        "--tools", "",
        "--strict-mcp-config",
        "--no-session-persistence",
        "--system-prompt", TranslatorSystemPrompt
    ];

    private static readonly HashSet<string> ForbiddenCustomClaudeFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--tools", "--allowedtools", "--allowed-tools",
        "--dangerously-skip-permissions", "--permission-mode",
        "--mcp-config", "--settings", "--setting-sources", "--plugin-dir"
    };

    private readonly ProviderDefinition _definition;
    private readonly SettingsService _settings;
    private readonly ProviderUserSettings? _userSettingsOverride;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    private NdjsonStdioClient? _client;
    private string? _workingDir;
    private string? _runningModelId;
    private string? _runningEffort;
    private int _turnsInSession;
    private ActiveTurnState? _activeTurn;

    public string ProviderId => _definition.Id;
    public ProviderDefinition Definition => _definition;
    public bool IsConnected => _client is { IsAlive: true } && Catalog != null;
    public bool HasConversationHistory => _turnsInSession > 0;
    public ModelCatalog? Catalog { get; private set; }

    public ClaudeStreamJsonEngine(ProviderDefinition definition, SettingsService settings, ProviderUserSettings? userSettingsOverride = null)
    {
        _definition = definition;
        _settings = settings;
        _userSettingsOverride = userSettingsOverride;
    }

    private ProviderUserSettings GetEffectiveUserSettings() =>
        _userSettingsOverride ?? _settings.Current.GetOrCreateProvider(_definition.Id, _definition.EnabledByDefault);

    public async Task<ModelCatalog> ConnectAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var userCfg = GetEffectiveUserSettings();
            var launch = ProviderRegistry.ResolveAndVerifyLaunchSpec(_definition, userCfg);

            Catalog = BuildCatalog(userCfg);

            var selectedModel = ResolveModel(_settings.Current.GetSelectedModel(_definition.Id));
            var selectedEffort = ResolveEffort(selectedModel, _settings.Current.GetSelectedEffort(_definition.Id));

            await EnsureProcessRunningAsync(launch, selectedModel, selectedEffort).ConfigureAwait(false);
            return Catalog;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public Task<ModelCatalog> RefreshModelsAsync(CancellationToken ct = default)
    {
        var userCfg = GetEffectiveUserSettings();
        Catalog = BuildCatalog(userCfg);
        return Task.FromResult(Catalog);
    }

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        string modelId,
        string effort,
        Action<string> onDelta,
        CancellationToken ct = default)
    {
        if (request.Kind == TranslationSourceKind.Image && !_definition.Capabilities.SupportsImageInput)
            throw new NotSupportedException($"{_definition.DisplayName} 当前预设未启用图片多模态输入。");

        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        try
        {
            var userCfg = GetEffectiveUserSettings();
            Catalog ??= BuildCatalog(userCfg);

            var effectiveModel = ResolveModel(modelId);
            var effectiveEffort = _definition.Capabilities.SupportsEffort
                ? ResolveEffort(effectiveModel, effort)
                : string.Empty;

            var launch = ProviderRegistry.ResolveAndVerifyLaunchSpec(_definition, userCfg);
            await EnsureProcessRunningAsync(launch, effectiveModel, effectiveEffort).ConfigureAwait(false);

            var client = _client!;
            var contentBlocks = new JsonArray();
            if (request.Kind == TranslationSourceKind.Image && request.ImagePngBytes is { Length: > 0 })
            {
                contentBlocks.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = PromptBuilder.BuildImagePrompt(request)
                });
                contentBlocks.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = "image/png",
                        ["data"] = Convert.ToBase64String(request.ImagePngBytes)
                    }
                });
            }
            else
            {
                contentBlocks.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = PromptBuilder.BuildTextPrompt(request)
                });
            }

            var payload = new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = contentBlocks
                }
            };

            var state = new ActiveTurnState(sw, onDelta);
            _activeTurn = state;

            try
            {
                await client.SendAsync(payload, ct).ConfigureAwait(false);

                using var cancelReg = ct.Register(() =>
                {
                    state.MarkCancelled();
                    state.Completion.TrySetCanceled(ct);
                });

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
                await state.Completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                state.MarkCancelled();
                // Kill and recycle stream-json process on cancel/timeout so stale tokens cannot bleed
                await DisposeClientInternalAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                _activeTurn = null;
            }

            sw.Stop();
            _turnsInSession++;

            var output = state.Buffer.ToString().Trim();
            if (string.IsNullOrEmpty(output) && !string.IsNullOrEmpty(state.FallbackFinalText))
            {
                output = state.FallbackFinalText.Trim();
                onDelta(output);
            }

            if (!_definition.Capabilities.SupportsSessionReuse ||
                _turnsInSession >= _settings.Current.MaxTurnsPerSession)
            {
                await DisposeClientInternalAsync().ConfigureAwait(false);
            }

            return new TranslationResult(
                TranslatedText: output,
                ProviderId: _definition.Id,
                ModelId: effectiveModel,
                Effort: effectiveEffort,
                FromCache: false,
                ElapsedMs: sw.ElapsedMilliseconds,
                TtftMs: state.TtftMs,
                Usage: state.Usage);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    public async Task ResetSessionAsync(CancellationToken ct = default)
    {
        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisposeClientInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task EnsureProcessRunningAsync(
        ProviderRegistry.ResolvedLaunchSpec launch,
        string modelId,
        string effort)
    {
        if (_client is { IsAlive: true } &&
            string.Equals(_runningModelId, modelId, StringComparison.Ordinal) &&
            string.Equals(_runningEffort, effort, StringComparison.Ordinal))
        {
            return;
        }

        await DisposeClientInternalAsync().ConfigureAwait(false);

        _workingDir = ProviderRegistry.CreateIsolatedWorkingDirectory(_definition, _settings);

        var fixedPrefix = BuildFixedSecurityPrefix();
        var args = new List<string>(fixedPrefix);

        if (!string.IsNullOrWhiteSpace(modelId) && !string.Equals(modelId, "default", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsValidCliModelId(modelId))
                throw new ArgumentException($"非法 Claude 模型 ID，已拒绝拼接到启动参数：{modelId}");
            if (!_definition.IsBuiltIn &&
                !launch.DynamicModelAllowList.Contains(modelId, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"模型 '{modelId}' 不在该自定义 Claude 预设已授权的模型白名单内，已拒绝启动。");
            }
            args.Add("--model");
            args.Add(modelId);
        }

        if (_definition.Capabilities.SupportsEffort && !string.IsNullOrWhiteSpace(effort))
        {
            if (!IsValidCliEffort(effort))
                throw new ArgumentException($"非法 Claude 思考强度参数，已拒绝拼接：{effort}");
            if (!_definition.IsBuiltIn &&
                !launch.DynamicEffortAllowList.Contains(effort, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"思考强度 '{effort}' 不在该自定义 Claude 预设已授权的档位白名单内，已拒绝启动。");
            }
            args.Add("--effort");
            args.Add(effort);
        }

        // Extra user preset arguments follow the fixed prefix inside launch.ExpandedArguments (B1-R2)
        foreach (var extra in launch.ExpandedArguments.Skip(fixedPrefix.Count))
        {
            if (string.IsNullOrWhiteSpace(extra)) continue;
            var flagName = extra.Split('=', 2)[0];
            if (ForbiddenCustomClaudeFlags.Contains(flagName))
                throw new ArgumentException($"出于安全隔离限制，禁止覆盖 Claude 权限参数：{flagName}");
            args.Add(extra);
        }

        var client = NdjsonStdioClient.Create(launch.NormalizedBinaryPath, args, _workingDir);
        client.MessageReceived += OnMessage;
        client.Exited += code =>
        {
            var turn = _activeTurn;
            if (turn != null && !turn.IsCancelled)
            {
                turn.Completion.TrySetException(new IOException(
                    $"{_definition.DisplayName} 进程意外退出 (code={code?.ToString() ?? "unknown"})。{client.LastStderr}"));
            }
        };

        _client = client;
        _runningModelId = modelId;
        _runningEffort = effort;
        _turnsInSession = 0;
        client.StartReading();
    }

    private void OnMessage(JsonObject obj)
    {
        var turn = _activeTurn;
        if (turn == null || turn.IsCancelled) return;

        var type = obj["type"]?.GetValue<string>();
        switch (type)
        {
            case "stream_event":
            {
                var evt = obj["event"];
                var evtType = evt?["type"]?.GetValue<string>();
                if (evtType == "content_block_delta")
                {
                    var delta = evt?["delta"];
                    if (delta?["type"]?.GetValue<string>() == "text_delta")
                    {
                        var text = delta["text"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(text))
                            turn.Append(text);
                    }
                }
                break;
            }
            case "assistant":
            {
                if (obj["message"]?["content"] is JsonArray arr)
                {
                    var sb = new StringBuilder();
                    foreach (var block in arr)
                    {
                        if (block?["type"]?.GetValue<string>() == "text")
                        {
                            var t = block["text"]?.GetValue<string>();
                            if (!string.IsNullOrEmpty(t)) sb.Append(t);
                        }
                    }
                    if (sb.Length > 0) turn.FallbackFinalText = sb.ToString();
                }
                break;
            }
            case "result":
            {
                var isError = obj["is_error"]?.GetValue<bool>() ?? false;
                if (obj["usage"] is JsonObject u)
                {
                    turn.Usage = new TranslationUsage(
                        InputTokens: u["input_tokens"]?.GetValue<int>() ?? 0,
                        OutputTokens: u["output_tokens"]?.GetValue<int>() ?? 0,
                        ThoughtTokens: 0,
                        CachedReadTokens: u["cache_read_input_tokens"]?.GetValue<int>() ?? 0);
                }

                if (isError)
                {
                    var msg = obj["result"]?.GetValue<string>()
                        ?? obj["error"]?.GetValue<string>()
                        ?? $"{_definition.DisplayName} 返回错误";
                    turn.Completion.TrySetException(new InvalidOperationException(msg));
                }
                else
                {
                    var resText = obj["result"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(resText) && string.IsNullOrEmpty(turn.FallbackFinalText))
                        turn.FallbackFinalText = resText;
                    turn.Completion.TrySetResult(true);
                }
                break;
            }
        }
    }

    private ModelCatalog BuildCatalog(ProviderUserSettings userCfg)
    {
        var models = _definition.FallbackModels.Count > 0
            ? _definition.FallbackModels.ToList()
            : CreateDefaultModels().ToList();

        var customModel = userCfg.GetOption("customModel").Trim();
        if (!string.IsNullOrWhiteSpace(customModel) && !models.Any(m => string.Equals(m.Id, customModel, StringComparison.Ordinal)))
        {
            models.Insert(0, new ModelOption(customModel, $"{customModel} (自定义)", [.. DefaultEfforts], "low"));
        }

        var efforts = _definition.Capabilities.SupportsEffort
            ? models.SelectMany(m => m.SupportedEfforts).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();
        if (efforts.Count == 0 && _definition.Capabilities.SupportsEffort)
            efforts.AddRange(DefaultEfforts);

        return new ModelCatalog(
            _definition.Id,
            models,
            efforts,
            models.FirstOrDefault()?.Id,
            efforts.Contains("low") ? "low" : efforts.FirstOrDefault() ?? string.Empty);
    }

    private string ResolveModel(string requested)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return requested;
        return Catalog?.DefaultModelId ?? Catalog?.Models.FirstOrDefault()?.Id ?? "claude-sonnet-4-6";
    }

    private string ResolveEffort(string modelId, string requested)
    {
        var opt = Catalog?.Models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));
        var allowed = opt?.SupportedEfforts ?? Catalog?.GlobalEfforts;
        if (allowed == null || allowed.Count == 0) return requested;
        if (allowed.Any(e => string.Equals(e, requested, StringComparison.OrdinalIgnoreCase)))
            return requested;
        return allowed.Contains("low") ? "low" : allowed[0];
    }

    private async Task DisposeClientInternalAsync()
    {
        _runningModelId = null;
        _runningEffort = null;
        _turnsInSession = 0;
        if (_client != null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
        ProviderRegistry.TryCleanupIsolatedWorkingDirectory(_workingDir, _settings);
        _workingDir = null;
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClientInternalAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
        _turnLock.Dispose();
    }

    private sealed class ActiveTurnState
    {
        private readonly Stopwatch _sw;
        private readonly Action<string> _onDelta;
        private volatile bool _cancelled;

        public bool IsCancelled => _cancelled;
        public StringBuilder Buffer { get; } = new();
        public string? FallbackFinalText { get; set; }
        public long? TtftMs { get; private set; }
        public TranslationUsage? Usage { get; set; }
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ActiveTurnState(Stopwatch sw, Action<string> onDelta)
        {
            _sw = sw;
            _onDelta = onDelta;
        }

        public void MarkCancelled() => _cancelled = true;

        public void Append(string chunk)
        {
            if (_cancelled) return;
            TtftMs ??= _sw.ElapsedMilliseconds;
            Buffer.Append(chunk);
            _onDelta(chunk);
        }
    }
}
