using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

/// <summary>
/// Generic Agent Client Protocol (ACP) stdio JSON-RPC engine.
/// Powers Antigravity (<c>agy acp</c>) and any user-configured ACP-compatible CLI
/// (e.g. Kimi Code, OpenCode, Gemini CLI, or custom ACP adapters).
/// </summary>
public sealed partial class GenericAcpEngine : ITranslationEngine
{
    public static bool IsValidAgentName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SafeAgentNameRegex().IsMatch(name);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex SafeAgentNameRegex();

    private readonly ProviderDefinition _definition;
    private readonly SettingsService _settings;
    private readonly ProviderUserSettings? _userSettingsOverride;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    private JsonRpcStdioClient? _rpc;
    private string? _sessionId;
    private string? _activeModelId;
    private string? _activeEffort;
    private string _effortConfigId = "thought_level";
    private bool _serverSupportsImage;
    private bool _needsSessionReset;
    private string? _workingDir;
    private int _turnsInSession;
    private ActiveTurnState? _activeTurn;

    public string ProviderId => _definition.Id;
    public ProviderDefinition Definition => _definition;
    public bool IsConnected => _rpc is { IsAlive: true } && !string.IsNullOrEmpty(_sessionId);
    public bool HasConversationHistory => _turnsInSession > 0;
    public ModelCatalog? Catalog { get; private set; }

    public GenericAcpEngine(ProviderDefinition definition, SettingsService settings, ProviderUserSettings? userSettingsOverride = null)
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

            var rpc = JsonRpcStdioClient.Create(launch.NormalizedBinaryPath, launch.ExpandedArguments, _workingDir);
            rpc.NotificationReceived += OnNotification;
            rpc.Exited += _ => _sessionId = null;
            _rpc = rpc;
            rpc.StartReading();

            try
            {
                var initResult = await rpc.RequestAsync("initialize", new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "agent-translate-desktop",
                        ["version"] = "0.2.0"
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

                // Per ACP official schema, promptCapabilities.image defaults to false unless explicitly true (W9-R1)
                _serverSupportsImage = initResult?["agentCapabilities"]?["promptCapabilities"]?["image"]?.GetValue<bool>() == true;

                var sessionResult = await rpc.RequestAsync("session/new", new JsonObject
                {
                    ["cwd"] = _workingDir,
                    ["mcpServers"] = new JsonArray()
                }, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

                _sessionId = sessionResult?["sessionId"]?.GetValue<string>()
                    ?? throw new InvalidOperationException($"{_definition.DisplayName}: ACP session/new 未返回 sessionId。");
                _turnsInSession = 0;
                _needsSessionReset = false;

                Catalog = ParseCatalog(sessionResult);
                _activeModelId = Catalog.DefaultModelId;
                _activeEffort = Catalog.DefaultEffort;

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
        try
        {
            if (!IsConnected)
                await ConnectAsync(ct).ConfigureAwait(false);

            if (request.Kind == TranslationSourceKind.Image && !_serverSupportsImage)
                throw new NotSupportedException($"{_definition.DisplayName} 服务端未声明支持图片输入（promptCapabilities.image != true）。");

            if (_needsSessionReset)
            {
                await ResetSessionCoreAsync(ct).ConfigureAwait(false);
                if (!IsConnected)
                    await ConnectAsync(ct).ConfigureAwait(false);
            }

            var rpc = _rpc!;
            var sessionId = _sessionId!;

            var effectiveModel = ResolveModel(modelId);
            var effectiveEffort = _definition.Capabilities.SupportsEffort ? ResolveEffort(effort) : string.Empty;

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

            // Deterministic session rotation before next turn (avoids background race when SupportsSessionReuse=false, W4)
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

        if (!await _turnLock.WaitAsync(0, ct).ConfigureAwait(false))
            return Catalog ?? await ConnectAsync(ct).ConfigureAwait(false);

        try
        {
            if (_rpc is not { IsAlive: true })
                return await ConnectAsync(ct).ConfigureAwait(false);

            var cwd = _workingDir ?? ProviderRegistry.CreateIsolatedWorkingDirectory(_definition, _settings);
            var sessionResult = await _rpc.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = cwd,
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
            await ResetSessionCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task ResetSessionCoreAsync(CancellationToken ct)
    {
        // Invalidate old session BEFORE attempting session/new so a failed reset can NEVER fall back to stale session (W4-R1)
        _sessionId = null;
        _turnsInSession = 0;

        if (_rpc is not { IsAlive: true })
        {
            await DisposeClientInternalAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            var cwd = _workingDir ?? ProviderRegistry.CreateIsolatedWorkingDirectory(_definition, _settings);
            var sessionResult = await _rpc.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = cwd,
                ["mcpServers"] = new JsonArray()
            }, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            var newId = sessionResult?["sessionId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(newId))
                throw new InvalidOperationException($"{_definition.DisplayName}: ACP session/new 重置未返回有效 sessionId。");

            _sessionId = newId;
            _turnsInSession = 0;
            _needsSessionReset = false;
            var refreshed = ParseCatalog(sessionResult);
            if (refreshed.Models.Count > 0) Catalog = refreshed;
            _activeModelId = refreshed.DefaultModelId;
            _activeEffort = refreshed.DefaultEffort;
        }
        catch
        {
            // Recycle connection completely so no request can ever bleed into an unreset session
            await DisposeClientInternalAsync().ConfigureAwait(false);
            throw;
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
            !string.Equals(modelId, "default", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_activeModelId, modelId, StringComparison.Ordinal))
        {
            try
            {
                await rpc.RequestAsync("session/set_config_option", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["configId"] = "model",
                    ["value"] = modelId
                }, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                _activeModelId = modelId;
            }
            catch when (!_definition.Capabilities.SupportsDynamicModelCatalog)
            {
                // Minimalist ACP servers may not support runtime model switching
            }
        }

        if (_definition.Capabilities.SupportsEffort &&
            !string.IsNullOrWhiteSpace(effort) &&
            !string.Equals(_activeEffort, effort, StringComparison.Ordinal))
        {
            try
            {
                await rpc.RequestAsync("session/set_config_option", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["configId"] = _effortConfigId,
                    ["value"] = effort
                }, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                _activeEffort = effort;
            }
            catch
            {
                // Do not lie about _activeEffort when server rejects the config update (W9)
            }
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
        catch { }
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
            var turnUsage = update?["_meta"]?["antigravity"]?["turnUsage"] ?? update?["usage"];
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

    private ModelCatalog ParseCatalog(JsonNode? sessionResult)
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
                if (id is "thought_level" or "reasoning_effort")
                {
                    _effortConfigId = id;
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

            if (efforts.Count == 0 && _definition.Capabilities.SupportsEffort)
                efforts.AddRange(["low", "medium", "high"]);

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
            if (efforts.Count == 0 && _definition.Capabilities.SupportsEffort)
                efforts.AddRange(["low", "medium", "high"]);

            foreach (var m in avail)
            {
                var id = m?["modelId"]?.GetValue<string>() ?? m?["id"]?.GetValue<string>();
                var name = m?["name"]?.GetValue<string>() ?? id;
                if (!string.IsNullOrWhiteSpace(id))
                    models.Add(new ModelOption(id, name!, efforts.ToList(), "low"));
            }
            defaultModel = sessionResult["models"]?["currentModelId"]?.GetValue<string>();
        }

        if (models.Count == 0)
        {
            if (_definition.FallbackModels.Count > 0)
            {
                models.AddRange(_definition.FallbackModels);
                defaultModel = models[0].Id;
            }
            else
            {
                models.Add(new ModelOption("default", $"{_definition.CompactLabel} (默认)", efforts.ToList(), defaultEffort ?? "low"));
                defaultModel = "default";
            }
        }

        return new ModelCatalog(
            _definition.Id,
            models,
            efforts,
            defaultModel ?? models.FirstOrDefault()?.Id,
            defaultEffort ?? (efforts.Contains("low") ? "low" : efforts.FirstOrDefault() ?? string.Empty));
    }

    private string ResolveModel(string requested)
    {
        if (Catalog == null || Catalog.Models.Count == 0) return requested;
        if (Catalog.Models.Any(m => string.Equals(m.Id, requested, StringComparison.Ordinal)))
            return requested;
        if (!string.IsNullOrWhiteSpace(_definition.PreferredModelSubstring))
        {
            var pref = Catalog.Models.FirstOrDefault(m =>
                m.Id.Contains(_definition.PreferredModelSubstring, StringComparison.OrdinalIgnoreCase))?.Id;
            if (!string.IsNullOrWhiteSpace(pref)) return pref;
        }
        return Catalog.DefaultModelId ?? Catalog.Models[0].Id;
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
        _needsSessionReset = false;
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
