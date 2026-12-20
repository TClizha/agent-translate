using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

/// <summary>
/// Bidirectional JSONL RPC driver for Pi coding agent (<c>pi --mode rpc --no-session --no-tools --no-extensions</c>).
/// Strictly verifies model switching, thinking level, session reset, and <c>agent_settled</c> completion
/// so user content is never sent to an unintended provider or cached from an aborted/errored turn (B4).
/// </summary>
public sealed class PiRpcEngine : ITranslationEngine
{
    private readonly ProviderDefinition _definition;
    private readonly SettingsService _settings;
    private readonly ProviderUserSettings? _userSettingsOverride;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pendingCommands = new();

    private NdjsonStdioClient? _client;
    private string? _workingDir;
    private string? _activeModelCompositeId;
    private string? _activeThinkingLevel;
    private bool _needsSessionReset;
    private long _reqSeq;
    private int _turnsInSession;
    private ActiveTurnState? _activeTurn;

    public string ProviderId => _definition.Id;
    public ProviderDefinition Definition => _definition;
    public bool IsConnected => _client is { IsAlive: true } && Catalog != null;
    public bool HasConversationHistory => _turnsInSession > 0;
    public ModelCatalog? Catalog { get; private set; }

    public PiRpcEngine(ProviderDefinition definition, SettingsService settings, ProviderUserSettings? userSettingsOverride = null)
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
            _workingDir = ProviderRegistry.CreateIsolatedWorkingDirectory(_definition, _settings);

            var client = NdjsonStdioClient.Create(launch.NormalizedBinaryPath, launch.ExpandedArguments, _workingDir);
            client.MessageReceived += OnMessage;
            client.Exited += OnClientExited;
            _client = client;
            client.StartReading();

            try
            {
                Catalog = await FetchModelsInternalAsync(ct).ConfigureAwait(false);
                _turnsInSession = 0;
                _needsSessionReset = false;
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

    public async Task<ModelCatalog> RefreshModelsAsync(CancellationToken ct = default)
    {
        if (!IsConnected)
            return await ConnectAsync(ct).ConfigureAwait(false);

        var refreshed = await FetchModelsInternalAsync(ct).ConfigureAwait(false);
        if (refreshed.Models.Count > 0) Catalog = refreshed;
        return Catalog!;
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
        try
        {
            if (!IsConnected)
                await ConnectAsync(ct).ConfigureAwait(false);

            if (_needsSessionReset)
            {
                await ResetSessionCoreAsync(ct).ConfigureAwait(false);
                if (!IsConnected)
                    await ConnectAsync(ct).ConfigureAwait(false);
            }

            var effectiveModel = ResolveModel(modelId);
            var effectiveEffort = _definition.Capabilities.SupportsEffort ? ResolveEffort(effort) : string.Empty;

            // Strictly verify model & thinking level BEFORE sending user text/image (B4)
            await EnsureModelAndThinkingAsync(effectiveModel, effectiveEffort, ct).ConfigureAwait(false);

            var promptCmd = new JsonObject
            {
                ["type"] = "prompt",
                ["message"] = request.Kind == TranslationSourceKind.Image
                    ? PromptBuilder.BuildImagePrompt(request)
                    : PromptBuilder.BuildTextPrompt(request)
            };

            if (request.Kind == TranslationSourceKind.Image && request.ImagePngBytes is { Length: > 0 })
            {
                promptCmd["images"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "image",
                        ["mimeType"] = "image/png",
                        ["data"] = Convert.ToBase64String(request.ImagePngBytes)
                    }
                };
            }

            var state = new ActiveTurnState(sw, onDelta);
            _activeTurn = state;

            try
            {
                var ack = await SendCommandAsync(promptCmd, ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                if (ack["success"]?.GetValue<bool>() != true)
                {
                    var err = ack["error"]?.GetValue<string>() ?? "Pi RPC prompt 命令执行失败";
                    throw new InvalidOperationException(err);
                }

                // Some RPC commands return data.disposition == "handled" when completed synchronously without agent stream
                var disposition = ack["data"]?["disposition"]?.GetValue<string>();
                if (string.Equals(disposition, "handled", StringComparison.OrdinalIgnoreCase))
                {
                    state.Completion.TrySetResult(true);
                }

                using var cancelReg = ct.Register(() =>
                {
                    state.MarkCancelled();
                    _ = TryAbortAsync();
                    state.Completion.TrySetCanceled(ct);
                });

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
                await state.Completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                state.MarkCancelled();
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

            // Deterministic non-racy session reset flag evaluated synchronously at start of next turn (W4)
            if (!_definition.Capabilities.SupportsSessionReuse ||
                _turnsInSession >= _settings.Current.MaxTurnsPerSession)
            {
                _needsSessionReset = true;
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
            await ResetSessionCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task ResetSessionCoreAsync(CancellationToken ct)
    {
        _needsSessionReset = false;
        if (_client is not { IsAlive: true }) return;
        try
        {
            var res = await SendCommandAsync(new JsonObject { ["type"] = "new_session" }, ct, TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
            var ok = res["success"]?.GetValue<bool>() == true;
            var cancelled = res["data"]?["cancelled"]?.GetValue<bool>() == true;
            if (!ok || cancelled)
            {
                // Recycle process so stale conversation cannot leak into next turn (B4)
                await DisposeClientInternalAsync().ConfigureAwait(false);
                return;
            }
            _turnsInSession = 0;
        }
        catch
        {
            await DisposeClientInternalAsync().ConfigureAwait(false);
        }
    }

    private async Task<ModelCatalog> FetchModelsInternalAsync(CancellationToken ct)
    {
        var models = new List<ModelOption>();
        var efforts = _definition.Capabilities.SupportsEffort
            ? new List<string> { "off", "minimal", "low", "medium", "high" }
            : new List<string>();
        string? defaultModel = null;

        var stateRes = await SendCommandAsync(new JsonObject { ["type"] = "get_state" }, ct, TimeSpan.FromSeconds(15))
            .ConfigureAwait(false);
        if (stateRes["success"]?.GetValue<bool>() == true)
        {
            var curModelNode = stateRes["data"]?["model"];
            var curProv = curModelNode?["provider"]?.GetValue<string>();
            var curId = curModelNode?["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(curId))
            {
                defaultModel = string.IsNullOrWhiteSpace(curProv) ? curId : $"{curProv}/{curId}";
                _activeModelCompositeId = defaultModel;
            }
            _activeThinkingLevel = stateRes["data"]?["thinkingLevel"]?.GetValue<string>();
        }

        var res = await SendCommandAsync(new JsonObject { ["type"] = "get_available_models" }, ct, TimeSpan.FromSeconds(20))
            .ConfigureAwait(false);
        if (res["success"]?.GetValue<bool>() != true)
        {
            var err = res["error"]?.GetValue<string>() ?? "Pi RPC 获取可用模型列表失败";
            throw new InvalidOperationException(err);
        }

        var arr = res["data"]?["models"] as JsonArray ?? res["models"] as JsonArray;
        if (arr != null)
        {
            foreach (var item in arr)
            {
                var id = item?["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id)) continue;
                var prov = item?["provider"]?.GetValue<string>();
                var compositeId = string.IsNullOrWhiteSpace(prov) ? id : $"{prov}/{id}";
                var name = item?["name"]?.GetValue<string>() ?? id;
                var display = string.IsNullOrWhiteSpace(prov) ? name : $"{name} ({prov})";
                models.Add(new ModelOption(compositeId, display, efforts.ToList(), "low"));
            }
        }

        if (models.Count == 0)
        {
            if (_definition.FallbackModels.Count > 0)
                models.AddRange(_definition.FallbackModels);
            else if (!string.IsNullOrWhiteSpace(defaultModel))
                models.Add(new ModelOption(defaultModel, defaultModel, efforts.ToList(), "low"));
            else
                throw new InvalidOperationException("Pi RPC 未返回任何可用模型，请先配置模型提供商。");
        }

        return new ModelCatalog(
            _definition.Id,
            models,
            efforts,
            defaultModel ?? models[0].Id,
            _activeThinkingLevel ?? (efforts.Contains("low") ? "low" : efforts.FirstOrDefault() ?? string.Empty));
    }

    private async Task EnsureModelAndThinkingAsync(string compositeModelId, string effort, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(compositeModelId) &&
            !string.Equals(compositeModelId, "default", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_activeModelCompositeId, compositeModelId, StringComparison.Ordinal))
        {
            var slashIdx = compositeModelId.IndexOf('/');
            if (slashIdx <= 0 || slashIdx >= compositeModelId.Length - 1)
                throw new InvalidOperationException($"无效的 Pi 模型标识（缺少 provider/modelId）：{compositeModelId}");

            var prov = compositeModelId[..slashIdx];
            var id = compositeModelId[(slashIdx + 1)..];
            var res = await SendCommandAsync(new JsonObject
            {
                ["type"] = "set_model",
                ["provider"] = prov,
                ["modelId"] = id
            }, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            if (res["success"]?.GetValue<bool>() != true)
            {
                var err = res["error"]?.GetValue<string>() ?? "服务端拒绝切换模型";
                throw new InvalidOperationException($"Pi 切换模型到 {compositeModelId} 失败（已中止发送以防发往错误提供商）：{err}");
            }

            // Strictly require returned provider & model identity to be present and match requested target (B4-R1)
            var returnedNode = res["data"]?["model"] ?? res["data"];
            var retProv = returnedNode?["provider"]?.GetValue<string>();
            var retId = returnedNode?["id"]?.GetValue<string>() ?? returnedNode?["modelId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(retProv) || string.IsNullOrWhiteSpace(retId))
                throw new InvalidOperationException($"Pi 切换模型响应缺少 provider/id 身份确认，已中止发送。");
            if (!string.Equals(retProv, prov, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Pi 返回的实际提供商 ({retProv}) 与预期 ({prov}) 不符，已中止发送。");
            if (!string.Equals(retId, id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Pi 返回的实际模型 ({retId}) 与预期 ({id}) 不符，已中止发送。");

            _activeModelCompositeId = compositeModelId;
        }

        if (_definition.Capabilities.SupportsEffort &&
            !string.IsNullOrWhiteSpace(effort) &&
            !string.Equals(_activeThinkingLevel, effort, StringComparison.OrdinalIgnoreCase))
        {
            var res = await SendCommandAsync(new JsonObject
            {
                ["type"] = "set_thinking_level",
                ["level"] = effort
            }, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            if (res["success"]?.GetValue<bool>() != true)
            {
                var err = res["error"]?.GetValue<string>() ?? "服务端拒绝设置思考强度";
                throw new InvalidOperationException($"Pi 设置思考强度为 {effort} 失败：{err}");
            }
            _activeThinkingLevel = effort;
        }
    }

    private async Task<JsonObject> SendCommandAsync(JsonObject command, CancellationToken ct, TimeSpan timeout)
    {
        var client = _client ?? throw new InvalidOperationException($"{_definition.DisplayName} 未连接。");
        var id = $"req-{Interlocked.Increment(ref _reqSeq)}";
        command["id"] = id;

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[id] = tcs;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        try
        {
            await client.SendAsync(command, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _pendingCommands.TryRemove(id, out _);
            throw new TimeoutException($"Pi RPC 命令 '{command["type"]}' 写入超时。");
        }
        catch
        {
            _pendingCommands.TryRemove(id, out _);
            throw;
        }

        using var reg = linked.Token.Register(() =>
        {
            if (_pendingCommands.TryRemove(id, out var pending))
            {
                if (ct.IsCancellationRequested) pending.TrySetCanceled(ct);
                else pending.TrySetException(new TimeoutException($"Pi RPC 命令 '{command["type"]}' 超时。"));
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task TryAbortAsync()
    {
        try
        {
            if (_client is { IsAlive: true })
                await _client.SendAsync(new JsonObject { ["type"] = "abort" }).ConfigureAwait(false);
        }
        catch { }
    }

    private void OnMessage(JsonObject obj)
    {
        var type = obj["type"]?.GetValue<string>();
        if (type == "response")
        {
            var id = obj["id"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(id) && _pendingCommands.TryRemove(id, out var tcs))
            {
                tcs.TrySetResult(obj);
            }
            return;
        }

        var turn = _activeTurn;
        if (turn == null || turn.IsCancelled) return;

        switch (type)
        {
            case "message_update":
            {
                var evt = obj["assistantMessageEvent"];
                if (evt?["type"]?.GetValue<string>() == "text_delta")
                {
                    var delta = evt["delta"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(delta))
                        turn.Append(delta);
                }
                break;
            }
            case "message_end":
            {
                var msg = obj["message"];
                if (msg?["role"]?.GetValue<string>() == "assistant")
                {
                    var stopReason = msg["stopReason"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(stopReason) &&
                        !string.Equals(stopReason, "stop", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(stopReason, "end_turn", StringComparison.OrdinalIgnoreCase))
                    {
                        var errMsg = msg["errorMessage"]?.GetValue<string>()
                            ?? $"Pi 回合未完整结束 (stopReason={stopReason})，已拒绝缓存残缺译文";
                        turn.Completion.TrySetException(new InvalidOperationException(errMsg));
                        break;
                    }

                    if (msg["content"] is JsonArray content)
                    {
                        var sb = new StringBuilder();
                        foreach (var block in content)
                        {
                            if (block?["type"]?.GetValue<string>() == "text")
                                sb.Append(block["text"]?.GetValue<string>());
                        }
                        if (sb.Length > 0) turn.FallbackFinalText = sb.ToString();
                    }
                    if (msg["usage"] is JsonObject u)
                    {
                        turn.Usage = new TranslationUsage(
                            InputTokens: u["input"]?.GetValue<int>() ?? u["inputTokens"]?.GetValue<int>() ?? 0,
                            OutputTokens: u["output"]?.GetValue<int>() ?? u["outputTokens"]?.GetValue<int>() ?? 0,
                            ThoughtTokens: 0,
                            CachedReadTokens: u["cacheRead"]?.GetValue<int>() ?? 0);
                    }
                }
                break;
            }
            case "agent_settled":
            {
                // Authoritative session-level completion event (B4)
                var aborted = obj["aborted"]?.GetValue<bool>() == true;
                if (aborted)
                {
                    turn.Completion.TrySetException(new OperationCanceledException("Pi 回合被中止。"));
                }
                else
                {
                    turn.Completion.TrySetResult(true);
                }
                break;
            }
            case "error":
            {
                var err = obj["error"]?.GetValue<string>() ?? obj["message"]?.GetValue<string>() ?? "Pi RPC 执行失败";
                turn.Completion.TrySetException(new InvalidOperationException(err));
                break;
            }
        }
    }

    private void OnClientExited(int? code)
    {
        var err = new IOException($"{_definition.DisplayName} 进程已退出 (code={code?.ToString() ?? "unknown"})。");
        foreach (var kv in _pendingCommands)
        {
            if (_pendingCommands.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(err);
        }
        var turn = _activeTurn;
        if (turn != null && !turn.IsCancelled)
            turn.Completion.TrySetException(err);
    }

    public static string ResolveModelStrict(ModelCatalog? catalog, string requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return catalog?.DefaultModelId
                ?? catalog?.Models.FirstOrDefault()?.Id
                ?? throw new InvalidOperationException("Pi 未返回默认可用模型。");
        }

        if (catalog == null || catalog.Models.Count == 0)
            throw new InvalidOperationException($"Pi 模型目录为空，无法验证所选模型 {requested}。");

        if (catalog.Models.Any(m => string.Equals(m.Id, requested, StringComparison.Ordinal)))
            return requested;

        // Never silently redirect an explicitly selected provider/model to a different provider (B4-R1)
        throw new InvalidOperationException($"所选 Pi 模型 '{requested}' 在当前模型列表中不可用，已中止发送以防内容发往其他提供商。");
    }

    private string ResolveModel(string requested) => ResolveModelStrict(Catalog, requested);

    private string ResolveEffort(string requested)
    {
        if (Catalog == null || Catalog.GlobalEfforts.Count == 0) return requested;
        if (Catalog.GlobalEfforts.Any(e => string.Equals(e, requested, StringComparison.OrdinalIgnoreCase)))
            return requested;
        return Catalog.GlobalEfforts.Contains("low") ? "low" : Catalog.GlobalEfforts[0];
    }

    private async Task DisposeClientInternalAsync()
    {
        _activeModelCompositeId = null;
        _activeThinkingLevel = null;
        _turnsInSession = 0;
        _needsSessionReset = false;
        foreach (var kv in _pendingCommands)
        {
            if (_pendingCommands.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }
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
