using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

public sealed class CodexAppServerEngine : ITranslationEngine
{
    private const string TranslatorInstructions =
        "You are a fast, accurate translator. Translate user-provided text or text in images into natural, idiomatic target language. Output ONLY the translation. Do not run tools, shell commands, or add explanations.";

    private readonly ProviderDefinition _definition;
    private readonly SettingsService _settings;
    private readonly ProviderUserSettings? _userSettingsOverride;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    private JsonRpcStdioClient? _rpc;
    private string? _workingDir;
    private string? _threadId;
    private string? _threadModelId;
    private string? _threadEffort;
    private int _turnsInThread;
    private ActiveTurnState? _activeTurn;

    public string ProviderId => _definition.Id;
    public ProviderDefinition Definition => _definition;
    public bool IsConnected => _rpc is { IsAlive: true } && Catalog != null;
    public bool HasConversationHistory => _turnsInThread > 0;
    public ModelCatalog? Catalog { get; private set; }

    public CodexAppServerEngine(ProviderDefinition definition, SettingsService settings, ProviderUserSettings? userSettingsOverride = null)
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
            if (IsConnected && Catalog != null) return Catalog;

            await DisposeClientInternalAsync().ConfigureAwait(false);

            var userCfg = GetEffectiveUserSettings();
            var launch = ProviderRegistry.ResolveAndVerifyLaunchSpec(_definition, userCfg);

            // Use a per-engine unique isolated empty cwd outside DataDirectory (W4)
            _workingDir = ProviderRegistry.CreateIsolatedWorkingDirectory(_definition, _settings);

            var rpc = JsonRpcStdioClient.Create(launch.NormalizedBinaryPath, launch.ExpandedArguments, _workingDir);
            rpc.NotificationReceived += OnNotification;
            rpc.Exited += _ => _threadId = null;
            _rpc = rpc;
            rpc.StartReading();

            try
            {
                await rpc.RequestAsync("initialize", new JsonObject
                {
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "agent-translate-desktop",
                        ["title"] = "AgentTranslate",
                        ["version"] = "0.2.0"
                    }
                }, ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false);

                await rpc.NotifyAsync("initialized", new JsonObject(), ct).ConfigureAwait(false);

                var modelListNode = await rpc.RequestAsync("model/list", new JsonObject(), ct, TimeSpan.FromSeconds(20))
                    .ConfigureAwait(false);

                Catalog = ParseModelList(modelListNode);
                return Catalog;
            }
            catch
            {
                await DisposeClientInternalAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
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

        if (!IsConnected)
            await ConnectAsync(ct).ConfigureAwait(false);

        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        string? tempImagePath = null;
        try
        {
            if (!IsConnected)
                await ConnectAsync(ct).ConfigureAwait(false);

            var rpc = _rpc!;
            var effectiveModel = ResolveModel(modelId);
            var effectiveEffort = ResolveEffort(effectiveModel, effort);

            await EnsureThreadAsync(rpc, effectiveModel, effectiveEffort, ct).ConfigureAwait(false);
            var threadId = _threadId!;

            var inputArray = new JsonArray();
            if (request.Kind == TranslationSourceKind.Image && request.ImagePngBytes is { Length: > 0 })
            {
                var tmpDir = GetTempImagesDirectory();
                Directory.CreateDirectory(tmpDir);
                tempImagePath = Path.Combine(tmpDir, $"capture_{Guid.NewGuid():N}.png");
                await File.WriteAllBytesAsync(tempImagePath, request.ImagePngBytes, ct).ConfigureAwait(false);

                inputArray.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = PromptBuilder.BuildImagePrompt(request)
                });
                inputArray.Add(new JsonObject
                {
                    ["type"] = "localImage",
                    ["path"] = tempImagePath
                });
            }
            else
            {
                inputArray.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = PromptBuilder.BuildTextPrompt(request)
                });
            }

            var state = new ActiveTurnState(threadId, sw, onDelta);
            _activeTurn = state;

            try
            {
                var turnParams = new JsonObject
                {
                    ["threadId"] = threadId,
                    ["input"] = inputArray,
                    ["model"] = effectiveModel
                };
                if (!string.IsNullOrWhiteSpace(effectiveEffort))
                {
                    turnParams["effort"] = effectiveEffort;
                }

                var turnRes = await rpc.RequestAsync("turn/start", turnParams, ct, TimeSpan.FromSeconds(25))
                    .ConfigureAwait(false);
                state.TurnId = turnRes?["turn"]?["id"]?.GetValue<string>()
                    ?? turnRes?["turnId"]?.GetValue<string>();

                using var cancelReg = ct.Register(() =>
                {
                    state.MarkCancelled();
                    _ = TryInterruptTurnAsync(rpc, threadId, state.TurnId);
                    state.Completion.TrySetCanceled(ct);
                });

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
                await state.Completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                state.MarkCancelled();
                // Isolate thread on cancellation/timeout so delayed notifications cannot bleed into next turn
                _threadId = null;
                throw;
            }
            finally
            {
                _activeTurn = null;
            }

            sw.Stop();
            _turnsInThread++;

            var output = state.Buffer.ToString().Trim();
            if (string.IsNullOrEmpty(output) && !string.IsNullOrEmpty(state.FallbackFinalText))
            {
                output = state.FallbackFinalText.Trim();
                onDelta(output);
            }

            if (!_definition.Capabilities.SupportsSessionReuse ||
                _turnsInThread >= _settings.Current.MaxTurnsPerSession)
            {
                _threadId = null;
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
            if (tempImagePath != null)
            {
                try { File.Delete(tempImagePath); } catch { }
            }
            _turnLock.Release();
        }
    }

    public async Task<ModelCatalog> RefreshModelsAsync(CancellationToken ct = default)
    {
        if (!IsConnected || _rpc is not { IsAlive: true })
            return await ConnectAsync(ct).ConfigureAwait(false);

        var modelListNode = await _rpc.RequestAsync("model/list", new JsonObject(), ct, TimeSpan.FromSeconds(20))
            .ConfigureAwait(false);
        var refreshed = ParseModelList(modelListNode);
        if (refreshed.Models.Count > 0) Catalog = refreshed;
        return Catalog!;
    }

    public Task ResetSessionAsync(CancellationToken ct = default)
    {
        _threadId = null;
        _turnsInThread = 0;
        return Task.CompletedTask;
    }

    private async Task EnsureThreadAsync(
        JsonRpcStdioClient rpc,
        string modelId,
        string effort,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_threadId) &&
            string.Equals(_threadModelId, modelId, StringComparison.Ordinal) &&
            string.Equals(_threadEffort, effort, StringComparison.Ordinal))
        {
            return;
        }

        var cleanCwd = _workingDir ?? ProviderRegistry.CreateIsolatedWorkingDirectory(_definition, _settings);

        var threadParams = new JsonObject
        {
            ["model"] = modelId,
            ["cwd"] = cleanCwd,
            ["approvalPolicy"] = "never",
            ["sandbox"] = "read-only",
            ["ephemeral"] = true,
            ["baseInstructions"] = TranslatorInstructions,
            ["developerInstructions"] = TranslatorInstructions
        };

        var res = await rpc.RequestAsync("thread/start", threadParams, ct, TimeSpan.FromSeconds(25))
            .ConfigureAwait(false);

        _threadId = res?["thread"]?["id"]?.GetValue<string>()
            ?? res?["threadId"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Codex thread/start 未返回 threadId。");
        _threadModelId = modelId;
        _threadEffort = effort;
        _turnsInThread = 0;
    }

    private static async Task TryInterruptTurnAsync(JsonRpcStdioClient rpc, string threadId, string? turnId)
    {
        try
        {
            var payload = new JsonObject { ["threadId"] = threadId };
            if (!string.IsNullOrEmpty(turnId)) payload["turnId"] = turnId;
            await rpc.RequestAsync("turn/interrupt", payload, CancellationToken.None, TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
        catch
        {
            // Best-effort interrupt
        }
    }

    private void OnNotification(string method, JsonNode? parameters)
    {
        var turn = _activeTurn;
        if (turn == null || turn.IsCancelled) return;

        var incomingThreadId = parameters?["threadId"]?.GetValue<string>()
            ?? parameters?["thread"]?["id"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(incomingThreadId) &&
            !string.Equals(incomingThreadId, turn.ThreadId, StringComparison.Ordinal))
        {
            return;
        }

        var incomingTurnId = parameters?["turnId"]?.GetValue<string>()
            ?? parameters?["turn"]?["id"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(turn.TurnId) &&
            !string.IsNullOrEmpty(incomingTurnId) &&
            !string.Equals(incomingTurnId, turn.TurnId, StringComparison.Ordinal))
        {
            return;
        }

        switch (method)
        {
            case "item/agentMessage/delta":
            case "codex/event/agent_message_delta":
            {
                var delta = parameters?["delta"]?.GetValue<string>()
                    ?? parameters?["msg"]?["delta"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(delta))
                    turn.Append(delta);
                break;
            }
            case "item/completed":
            {
                var item = parameters?["item"];
                var type = item?["type"]?.GetValue<string>();
                if (type is "agentMessage" or "agent_message")
                {
                    var text = item?["text"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(text))
                        turn.FallbackFinalText = text;
                }
                break;
            }
            case "thread/tokenUsage/updated":
            {
                var last = parameters?["tokenUsage"]?["last"] ?? parameters?["last"];
                if (last != null)
                {
                    turn.Usage = new TranslationUsage(
                        InputTokens: last["inputTokens"]?.GetValue<int>() ?? last["input_tokens"]?.GetValue<int>() ?? 0,
                        OutputTokens: last["outputTokens"]?.GetValue<int>() ?? last["output_tokens"]?.GetValue<int>() ?? 0,
                        ThoughtTokens: last["reasoningOutputTokens"]?.GetValue<int>() ?? last["reasoning_output_tokens"]?.GetValue<int>() ?? 0,
                        CachedReadTokens: last["cachedInputTokens"]?.GetValue<int>() ?? last["cached_input_tokens"]?.GetValue<int>() ?? 0);
                }
                break;
            }
            case "turn/completed":
            {
                var status = parameters?["turn"]?["status"]?.GetValue<string>()
                    ?? parameters?["status"]?.GetValue<string>();
                if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                {
                    var err = parameters?["turn"]?["error"]?["message"]?.GetValue<string>()
                        ?? "Codex 回合执行失败";
                    turn.Completion.TrySetException(new InvalidOperationException(err));
                }
                else
                {
                    turn.Completion.TrySetResult(true);
                }
                break;
            }
            case "error":
            {
                var msg = parameters?["error"]?["message"]?.GetValue<string>()
                    ?? parameters?["message"]?.GetValue<string>()
                    ?? "Codex 后端返回错误";
                turn.Completion.TrySetException(new InvalidOperationException(msg));
                break;
            }
        }
    }

    private ModelCatalog ParseModelList(JsonNode? node)
    {
        var models = new List<ModelOption>();
        var globalEfforts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? defaultModel = null;
        string? defaultEffort = null;

        var items = node?["data"] as JsonArray ?? node?["models"] as JsonArray;
        if (items != null)
        {
            foreach (var item in items)
            {
                if (item == null) continue;
                var id = item["model"]?.GetValue<string>()
                    ?? item["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id)) continue;

                var displayName = item["displayName"]?.GetValue<string>()
                    ?? item["name"]?.GetValue<string>()
                    ?? id;

                var isDefault = item["isDefault"]?.GetValue<bool>()
                    ?? item["default"]?.GetValue<bool>()
                    ?? false;

                var itemDefaultEffort = item["defaultReasoningEffort"]?.GetValue<string>() ?? "low";
                var supported = new List<string>();

                if (item["supportedReasoningEfforts"] is JsonArray effortsArr)
                {
                    foreach (var e in effortsArr)
                    {
                        var val = e?["reasoningEffort"]?.GetValue<string>()
                            ?? (e is JsonValue jv ? jv.GetValue<string>() : null);
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            supported.Add(val);
                            globalEfforts.Add(val);
                        }
                    }
                }

                if (supported.Count == 0)
                {
                    supported.AddRange(["minimal", "low", "medium", "high"]);
                    foreach (var s in supported) globalEfforts.Add(s);
                }

                models.Add(new ModelOption(id, displayName, supported, itemDefaultEffort));
                if (isDefault && defaultModel == null)
                {
                    defaultModel = id;
                    defaultEffort = itemDefaultEffort;
                }
            }
        }

        if (globalEfforts.Count == 0)
        {
            foreach (var s in new[] { "none", "minimal", "low", "medium", "high" })
                globalEfforts.Add(s);
        }

        return new ModelCatalog(
            _definition.Id,
            models,
            globalEfforts.ToList(),
            defaultModel ?? models.FirstOrDefault()?.Id,
            defaultEffort ?? "low");
    }

    private string ResolveModel(string requested)
    {
        if (Catalog == null || Catalog.Models.Count == 0) return requested;
        if (Catalog.Models.Any(m => string.Equals(m.Id, requested, StringComparison.Ordinal)))
            return requested;
        return Catalog.DefaultModelId ?? Catalog.Models[0].Id;
    }

    private string ResolveEffort(string modelId, string requested)
    {
        var modelOpt = Catalog?.Models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));
        var allowed = modelOpt?.SupportedEfforts ?? Catalog?.GlobalEfforts;
        if (allowed == null || allowed.Count == 0) return requested;
        if (allowed.Any(e => string.Equals(e, requested, StringComparison.OrdinalIgnoreCase)))
            return requested;
        if (allowed.Contains("low")) return "low";
        return modelOpt?.DefaultEffort ?? allowed[0];
    }

    private async Task DisposeClientInternalAsync()
    {
        _threadId = null;
        _threadModelId = null;
        _threadEffort = null;
        if (_rpc != null)
        {
            await _rpc.DisposeAsync().ConfigureAwait(false);
            _rpc = null;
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

    public static string GetCleanWorkingDirectory() =>
        Path.Combine(Path.GetTempPath(), "AgentTranslate", "codex_isolated_cwd");

    public static string GetTempImagesDirectory() =>
        Path.Combine(Path.GetTempPath(), "AgentTranslate", "tmp_images");

    public static void PurgeStaleTempImages()
    {
        try
        {
            var dir = GetTempImagesDirectory();
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir, "*.png"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private sealed class ActiveTurnState
    {
        private readonly Stopwatch _sw;
        private readonly Action<string> _onDelta;
        private volatile bool _cancelled;

        public string ThreadId { get; }
        public string? TurnId { get; set; }
        public bool IsCancelled => _cancelled;
        public StringBuilder Buffer { get; } = new();
        public string? FallbackFinalText { get; set; }
        public long? TtftMs { get; private set; }
        public TranslationUsage? Usage { get; set; }
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ActiveTurnState(string threadId, Stopwatch sw, Action<string> onDelta)
        {
            ThreadId = threadId;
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
