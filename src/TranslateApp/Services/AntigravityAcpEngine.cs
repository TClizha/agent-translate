using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

public sealed partial class AntigravityAcpEngine : ITranslationEngine
{
    public static bool IsValidAgentName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SafeAgentNameRegex().IsMatch(name);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex SafeAgentNameRegex();
    private readonly SettingsService _settings;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    private JsonRpcStdioClient? _rpc;
    private string? _sessionId;
    private string? _activeModelId;
    private string? _activeEffort;
    private int _turnsInSession;
    private ActiveTurnState? _activeTurn;

    public ProviderKind Kind => ProviderKind.Antigravity;
    public bool IsConnected => _rpc is { IsAlive: true } && !string.IsNullOrEmpty(_sessionId);
    public bool HasConversationHistory => _turnsInSession > 0;
    public ModelCatalog? Catalog { get; private set; }

    public AntigravityAcpEngine(SettingsService settings)
    {
        _settings = settings;
    }

    public async Task<ModelCatalog> ConnectAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected && Catalog != null) return Catalog;

            await DisposeClientInternalAsync().ConfigureAwait(false);

            var bin = _settings.ResolveAgyBinary()
                ?? throw new FileNotFoundException("未找到 agy.exe，请先安装 Antigravity CLI 或在设置中指定路径。");

            var agentName = _settings.Current.AntigravityAgentName?.Trim() ?? "translator";
            if (!IsValidAgentName(agentName))
                throw new ArgumentException($"无效的自定义 Agent 名称（仅允许字母、数字、下划线和短横线）：{agentName}");

            var args = new[] { "acp", "--agent", agentName, "--include-default-customizations=false" };

            var rpc = JsonRpcStdioClient.Start(bin, args, _settings.WorkspaceRoot);
            rpc.NotificationReceived += OnNotification;
            rpc.Exited += _ => _sessionId = null;

            _rpc = rpc;

            await rpc.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "agent-translate-desktop",
                    ["version"] = "0.1.0"
                },
                ["clientCapabilities"] = new JsonObject
                {
                    ["fs"] = new JsonObject
                    {
                        ["readTextFile"] = false,
                        ["writeTextFile"] = false
                    },
                    ["terminal"] = false
                }
            }, ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false);

            var sessionResult = await rpc.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = _settings.WorkspaceRoot,
                ["mcpServers"] = new JsonArray()
            }, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            _sessionId = sessionResult?["sessionId"]?.GetValue<string>()
                ?? throw new InvalidOperationException("ACP session/new 未返回 sessionId。");
            _turnsInSession = 0;

            Catalog = ParseCatalog(sessionResult);
            _activeModelId = Catalog.DefaultModelId;
            _activeEffort = Catalog.DefaultEffort;

            return Catalog;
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
        if (!IsConnected)
            await ConnectAsync(ct).ConfigureAwait(false);

        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        try
        {
            if (!IsConnected)
                await ConnectAsync(ct).ConfigureAwait(false);

            var rpc = _rpc!;
            var sessionId = _sessionId!;

            var effectiveModel = ResolveModel(modelId);
            var effectiveEffort = ResolveEffort(effort);

            await EnsureSessionConfigAsync(rpc, sessionId, effectiveModel, effectiveEffort, ct).ConfigureAwait(false);

            var promptBlocks = BuildPromptBlocks(request);
            var state = new ActiveTurnState(sessionId, sw, onDelta);
            _activeTurn = state;

            JsonNode? result;
            try
            {
                using var cancelReg = ct.Register(() =>
                {
                    state.MarkCancelled();
                    _ = TryCancelSessionAsync(rpc, sessionId);
                });

                result = await rpc.RequestAsync("session/prompt", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["prompt"] = promptBlocks
                }, ct, TimeSpan.FromSeconds(120)).ConfigureAwait(false);
            }
            catch
            {
                state.MarkCancelled();
                // Isolate session on cancellation/timeout so delayed chunks cannot bleed into next turn
                _sessionId = null;
                throw;
            }
            finally
            {
                _activeTurn = null;
            }

            sw.Stop();
            _turnsInSession++;

            var usage = ParseUsage(result?["usage"]) ?? state.LastUsage;
            var output = state.Buffer.ToString().Trim();

            if (_turnsInSession >= _settings.Current.MaxTurnsPerSession)
            {
                _ = Task.Run(() => RotateSessionInBackgroundAsync());
            }

            return new TranslationResult(
                TranslatedText: output,
                Provider: ProviderKind.Antigravity,
                ModelId: effectiveModel,
                Effort: effectiveEffort,
                FromCache: false,
                ElapsedMs: sw.ElapsedMilliseconds,
                TtftMs: state.TtftMs,
                Usage: usage);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    public async Task<ModelCatalog> RefreshModelsAsync(CancellationToken ct = default)
    {
        if (!IsConnected)
            return await ConnectAsync(ct).ConfigureAwait(false);

        // If idle, rotate to a fresh session to pull latest live configOptions/models
        if (!await _turnLock.WaitAsync(0, ct).ConfigureAwait(false))
            return Catalog ?? await ConnectAsync(ct).ConfigureAwait(false);

        try
        {
            if (_rpc is not { IsAlive: true })
                return await ConnectAsync(ct).ConfigureAwait(false);

            var sessionResult = await _rpc.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = _settings.WorkspaceRoot,
                ["mcpServers"] = new JsonArray()
            }, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            var newId = sessionResult?["sessionId"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(newId))
            {
                _sessionId = newId;
                _turnsInSession = 0;
                var refreshed = ParseCatalog(sessionResult);
                if (refreshed.Models.Count > 0) Catalog = refreshed;
                _activeModelId = refreshed.DefaultModelId;
                _activeEffort = refreshed.DefaultEffort;
            }

            return Catalog!;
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
            if (_rpc is not { IsAlive: true }) return;
            var sessionResult = await _rpc.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = _settings.WorkspaceRoot,
                ["mcpServers"] = new JsonArray()
            }, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            var newId = sessionResult?["sessionId"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(newId))
            {
                _sessionId = newId;
                _turnsInSession = 0;
                var refreshed = ParseCatalog(sessionResult);
                if (refreshed.Models.Count > 0) Catalog = refreshed;
                _activeModelId = refreshed.DefaultModelId;
                _activeEffort = refreshed.DefaultEffort;
            }
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task RotateSessionInBackgroundAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await ResetSessionAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Background session rotation failure will recover on next turn
        }
    }

    private async Task EnsureSessionConfigAsync(
        JsonRpcStdioClient rpc,
        string sessionId,
        string modelId,
        string effort,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(modelId) &&
            !string.Equals(_activeModelId, modelId, StringComparison.Ordinal))
        {
            await rpc.RequestAsync("session/set_config_option", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["configId"] = "model",
                ["value"] = modelId
            }, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            _activeModelId = modelId;
        }

        if (!string.IsNullOrWhiteSpace(effort) &&
            !string.Equals(_activeEffort, effort, StringComparison.Ordinal))
        {
            await rpc.RequestAsync("session/set_config_option", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["configId"] = "thought_level",
                ["value"] = effort
            }, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            _activeEffort = effort;
        }
    }

    private static async Task TryCancelSessionAsync(JsonRpcStdioClient rpc, string sessionId)
    {
        try
        {
            await rpc.NotifyAsync("session/cancel", new JsonObject
            {
                ["sessionId"] = sessionId
            }).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cancel
        }
    }

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (!string.Equals(method, "session/update", StringComparison.Ordinal)) return;
        var turn = _activeTurn;
        if (turn == null || turn.IsCancelled) return;

        var incomingSessionId = parameters?["sessionId"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(incomingSessionId) &&
            !string.Equals(incomingSessionId, turn.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        var update = parameters?["update"] ?? parameters;
        var updateType = update?["sessionUpdate"]?.GetValue<string>()
            ?? update?["type"]?.GetValue<string>();

        if (updateType is "agent_message_chunk" or "message_chunk")
        {
            var chunk = update?["content"]?["text"]?.GetValue<string>()
                ?? update?["delta"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(chunk))
            {
                turn.Append(chunk);
            }
        }
        else if (updateType == "usage_update")
        {
            var turnUsage = update?["_meta"]?["antigravity"]?["turnUsage"];
            var parsed = ParseUsage(turnUsage);
            if (parsed != null) turn.LastUsage = parsed;
        }
    }

    private static JsonArray BuildPromptBlocks(TranslationRequest req)
    {
        var blocks = new JsonArray();
        if (req.Kind == TranslationSourceKind.Image && req.ImagePngBytes is { Length: > 0 })
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = PromptBuilder.BuildImagePrompt(req)
            });
            blocks.Add(new JsonObject
            {
                ["type"] = "image",
                ["mimeType"] = "image/png",
                ["data"] = Convert.ToBase64String(req.ImagePngBytes)
            });
        }
        else
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = PromptBuilder.BuildTextPrompt(req)
            });
        }
        return blocks;
    }

    private static ModelCatalog ParseCatalog(JsonNode? sessionResult)
    {
        var models = new List<ModelOption>();
        var efforts = new List<string>();
        string? defaultModel = null;
        string? defaultEffort = null;

        if (sessionResult?["configOptions"] is JsonArray configOptions)
        {
            foreach (var opt in configOptions)
            {
                var id = opt?["id"]?.GetValue<string>();
                if (id == "thought_level")
                {
                    defaultEffort = opt?["currentValue"]?.GetValue<string>();
                    if (opt?["options"] is JsonArray effortArr)
                    {
                        foreach (var e in effortArr)
                        {
                            var val = e?["value"]?.GetValue<string>();
                            if (!string.IsNullOrWhiteSpace(val)) efforts.Add(val);
                        }
                    }
                }
            }

            if (efforts.Count == 0) efforts.AddRange(["low", "medium", "high"]);

            foreach (var opt in configOptions)
            {
                var id = opt?["id"]?.GetValue<string>();
                if (id == "model")
                {
                    defaultModel = opt?["currentValue"]?.GetValue<string>();
                    if (opt?["options"] is JsonArray modelArr)
                    {
                        foreach (var m in modelArr)
                        {
                            var val = m?["value"]?.GetValue<string>();
                            var name = m?["name"]?.GetValue<string>() ?? val;
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                models.Add(new ModelOption(val, name!, efforts.ToList(), defaultEffort ?? "low"));
                            }
                        }
                    }
                }
            }
        }

        if (models.Count == 0 && sessionResult?["models"]?["availableModels"] is JsonArray avail)
        {
            if (efforts.Count == 0) efforts.AddRange(["low", "medium", "high"]);
            foreach (var m in avail)
            {
                var id = m?["modelId"]?.GetValue<string>();
                var name = m?["name"]?.GetValue<string>() ?? id;
                if (!string.IsNullOrWhiteSpace(id))
                    models.Add(new ModelOption(id, name!, efforts.ToList(), "low"));
            }
            defaultModel = sessionResult["models"]?["currentModelId"]?.GetValue<string>();
        }

        return new ModelCatalog(
            ProviderKind.Antigravity,
            models,
            efforts,
            defaultModel ?? models.FirstOrDefault()?.Id,
            defaultEffort ?? "low");
    }

    private string ResolveModel(string requested)
    {
        if (Catalog == null || Catalog.Models.Count == 0) return requested;
        if (Catalog.Models.Any(m => string.Equals(m.Id, requested, StringComparison.Ordinal)))
            return requested;
        return Catalog.Models.FirstOrDefault(m => m.Id.Contains("hydrogen", StringComparison.OrdinalIgnoreCase))?.Id
            ?? Catalog.DefaultModelId
            ?? Catalog.Models[0].Id;
    }

    private string ResolveEffort(string requested)
    {
        if (Catalog == null || Catalog.GlobalEfforts.Count == 0) return requested;
        if (Catalog.GlobalEfforts.Any(e => string.Equals(e, requested, StringComparison.OrdinalIgnoreCase)))
            return requested;
        return Catalog.GlobalEfforts.Contains("low") ? "low" : Catalog.GlobalEfforts[0];
    }

    private static TranslationUsage? ParseUsage(JsonNode? node)
    {
        if (node == null) return null;
        return new TranslationUsage(
            InputTokens: node["inputTokens"]?.GetValue<int>() ?? 0,
            OutputTokens: node["outputTokens"]?.GetValue<int>() ?? 0,
            ThoughtTokens: node["thoughtTokens"]?.GetValue<int>() ?? 0,
            CachedReadTokens: node["cachedReadTokens"]?.GetValue<int>() ?? 0);
    }

    private async Task DisposeClientInternalAsync()
    {
        _sessionId = null;
        _activeModelId = null;
        _activeEffort = null;
        if (_rpc != null)
        {
            await _rpc.DisposeAsync().ConfigureAwait(false);
            _rpc = null;
        }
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

        public string SessionId { get; }
        public bool IsCancelled => _cancelled;
        public StringBuilder Buffer { get; } = new();
        public long? TtftMs { get; private set; }
        public TranslationUsage? LastUsage { get; set; }

        public ActiveTurnState(string sessionId, Stopwatch sw, Action<string> onDelta)
        {
            SessionId = sessionId;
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
