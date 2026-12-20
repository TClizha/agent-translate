using System.Diagnostics;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

public sealed class EngineCoordinator : IAsyncDisposable
{
    private readonly SettingsService _settings;
    private readonly HistoryCacheService _cache;
    private readonly Func<string, ITranslationEngine> _engineFactory;
    private readonly SemaphoreSlim _poolLock = new(1, 1);
    private readonly Dictionary<string, EngineSlot> _pool = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Timer _maintenanceTimer;

    private CancellationTokenSource? _activeTurnCts;
    private long _selectionGeneration;
    private int _disposed;

    public long SelectionGeneration => Volatile.Read(ref _selectionGeneration);
    public string ActiveProviderId => _settings.Current.ActiveProviderId;
    public ProviderDefinition? ActiveProviderDefinition => _settings.Registry.GetById(ActiveProviderId);
    public ModelCatalog? CurrentCatalog => GetCachedOrLiveCatalog(ActiveProviderId);
    public bool IsConnected => _pool.TryGetValue(ActiveProviderId, out var slot) && slot.Engine.IsConnected;

    public event Action<ModelCatalog>? CatalogUpdated;
    public event Action<string>? StatusChanged;

    public EngineCoordinator(
        SettingsService settings,
        HistoryCacheService cache,
        Func<string, ITranslationEngine>? engineFactory = null)
    {
        _settings = settings;
        _cache = cache;
        _engineFactory = engineFactory ?? (id => _settings.Registry.CreateEngine(id, _settings));

        // Periodic lightweight maintenance:
        // - Lazily flag idle sessions for reset after SessionIdleResetMinutes (default 5m, executed only before the next real translation; never emits unattended session/new)
        // - Dispose ANY idle engine (both active and inactive) after InactiveEngineIdleDisposeMinutes (default 15m) so 0 background CLI processes linger when unused
        _maintenanceTimer = new System.Threading.Timer(
            _ => _ = RunMaintenanceTickAsync(),
            null,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Atomically updates active provider and advances monotonic selection generation so stale
    /// slow-backend connection completions can never hijack the UI or active selection (B5).
    /// </summary>
    public long BeginProviderSelection(string providerId)
    {
        _settings.Current.ActiveProviderId = providerId;
        return Interlocked.Increment(ref _selectionGeneration);
    }

    public bool IsCurrentSelection(string providerId, long expectedGeneration) =>
        Volatile.Read(ref _selectionGeneration) == expectedGeneration &&
        string.Equals(_settings.Current.ActiveProviderId, providerId, StringComparison.OrdinalIgnoreCase);

    public string GetDisplayLabel(string providerId) =>
        _settings.Registry.GetById(providerId)?.CompactLabel ?? providerId;

    public ModelCatalog? GetCachedOrLiveCatalog(string providerId)
    {
        if (_pool.TryGetValue(providerId, out var slot) && slot.Engine.Catalog is { Models.Count: > 0 } live)
            return live;
        return _settings.LoadCachedCatalog(providerId);
    }

    public async Task<ModelCatalog> EnsureConnectedAsync(
        string? providerId = null,
        bool backgroundRefreshIfWarm = false,
        CancellationToken ct = default,
        long? expectedGeneration = null)
    {
        string target;
        long gen;
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            target = providerId;
            if (expectedGeneration.HasValue)
            {
                gen = expectedGeneration.Value;
            }
            else if (!string.Equals(_settings.Current.ActiveProviderId, target, StringComparison.OrdinalIgnoreCase))
            {
                gen = BeginProviderSelection(target);
            }
            else
            {
                gen = SelectionGeneration;
            }
        }
        else
        {
            target = _settings.Current.ActiveProviderId;
            gen = SelectionGeneration;
        }

        var label = GetDisplayLabel(target);
        EngineSlot slot;
        bool wasAlreadyConnected;

        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_pool.TryGetValue(target, out slot!))
            {
                slot = new EngineSlot(_engineFactory(target));
                _pool[target] = slot;
            }

            slot.LastUsedUtc = DateTimeOffset.UtcNow;
            wasAlreadyConnected = slot.Engine.IsConnected && slot.Engine.Catalog != null;
        }
        finally
        {
            _poolLock.Release();
        }

        if (wasAlreadyConnected)
        {
            var liveCatalog = slot.Engine.Catalog!;
            ApplyDefaultSelectionIfMissing(target, liveCatalog);
            if (IsCurrentSelection(target, gen))
            {
                StatusChanged?.Invoke($"已就绪 ({label})");
                CatalogUpdated?.Invoke(liveCatalog);
            }

            if (backgroundRefreshIfWarm && slot.Engine.Capabilities.SupportsDynamicModelCatalog)
            {
                _ = Task.Run(() => SilentRefreshCatalogAsync(target, slot, gen));
            }
            return liveCatalog;
        }

        // SWR: emit local cached catalog immediately if still current selection
        var cached = _settings.LoadCachedCatalog(target);
        if (cached != null)
        {
            ApplyDefaultSelectionIfMissing(target, cached);
            if (IsCurrentSelection(target, gen))
            {
                CatalogUpdated?.Invoke(cached);
            }
        }

        if (IsCurrentSelection(target, gen))
            StatusChanged?.Invoke($"正在连接 {label} 并同步模型列表...");

        var catalog = await slot.Engine.ConnectAsync(ct).ConfigureAwait(false);
        slot.LastUsedUtc = DateTimeOffset.UtcNow;

        if (catalog.Models.Count > 0)
            _settings.SaveCachedCatalog(catalog);
        ApplyDefaultSelectionIfMissing(target, catalog);

        // Guard UI notifications by monotonic generation so slow backends never overwrite a newer selection (B5)
        if (IsCurrentSelection(target, gen))
        {
            StatusChanged?.Invoke($"已就绪 ({label})");
            CatalogUpdated?.Invoke(catalog);
        }
        return catalog;
    }

    public async Task<ModelCatalog> RestartAndRefreshAsync(string? providerId = null, CancellationToken ct = default)
    {
        var target = string.IsNullOrWhiteSpace(providerId) ? _settings.Current.ActiveProviderId : providerId;
        var gen = SelectionGeneration;
        var label = GetDisplayLabel(target);
        EngineSlot? oldSlot = null;

        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pool.Remove(target, out oldSlot) && IsCurrentSelection(target, gen))
            {
                StatusChanged?.Invoke($"正在重启 {label} 并刷新模型列表...");
            }
        }
        finally
        {
            _poolLock.Release();
        }

        if (oldSlot != null)
        {
            await oldSlot.Engine.DisposeAsync().ConfigureAwait(false);
        }

        return await EnsureConnectedAsync(target, backgroundRefreshIfWarm: false, ct: ct, expectedGeneration: gen).ConfigureAwait(false);
    }

    public async Task DisposeAllEnginesAsync()
    {
        List<EngineSlot> all;
        await _poolLock.WaitAsync().ConfigureAwait(false);
        try
        {
            all = _pool.Values.ToList();
            _pool.Clear();
        }
        finally
        {
            _poolLock.Release();
        }

        foreach (var slot in all)
        {
            try { await slot.Engine.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async Task SilentRefreshCatalogAsync(string target, EngineSlot slot, long gen)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var refreshed = await slot.Engine.RefreshModelsAsync(cts.Token).ConfigureAwait(false);
            if (refreshed.Models.Count > 0)
            {
                _settings.SaveCachedCatalog(refreshed);
                if (IsCurrentSelection(target, gen))
                {
                    ApplyDefaultSelectionIfMissing(target, refreshed);
                    CatalogUpdated?.Invoke(refreshed);
                }
            }
        }
        catch { }
    }

    public void CancelActiveTranslation()
    {
        try
        {
            _activeTurnCts?.Cancel();
        }
        catch { }
    }

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string> onDelta,
        CancellationToken externalCt = default,
        string? explicitProviderId = null,
        string? explicitModelId = null,
        string? explicitEffort = null)
    {
        // Freeze immutable provider/model/effort snapshot at turn start (B5)
        var gen = SelectionGeneration;
        var provider = string.IsNullOrWhiteSpace(explicitProviderId) ? _settings.Current.ActiveProviderId : explicitProviderId;
        var modelId = explicitModelId ?? _settings.Current.GetSelectedModel(provider);
        var effort = explicitEffort ?? _settings.Current.GetSelectedEffort(provider);

        CancelActiveTranslation();
        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _activeTurnCts = turnCts;
        var ct = turnCts.Token;

        var sw = Stopwatch.StartNew();
        var hash = request.Kind == TranslationSourceKind.Image && request.ImagePngBytes != null
            ? HistoryCacheService.ComputeImageHash(request.ImagePngBytes)
            : HistoryCacheService.ComputeTextHash(request.Text ?? string.Empty);

        // 1. Check 30-day SQLite deduplicated cache unless explicitly bypassed
        if (!request.BypassCache)
        {
            var cached = _cache.TryGetFresh(hash, request.TargetLanguage, _settings.Current.CacheRetentionDays);
            if (cached != null)
            {
                sw.Stop();
                onDelta(cached.TranslatedText);
                return new TranslationResult(
                    TranslatedText: cached.TranslatedText,
                    ProviderId: ModelCatalog.NormalizeLegacyProviderId(cached.Provider),
                    ModelId: cached.ModelId,
                    Effort: cached.Effort,
                    FromCache: true,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    TtftMs: sw.ElapsedMilliseconds,
                    Usage: null);
            }
        }

        // 2. Ensure the frozen target engine is connected without letting another switch redirect mid-turn
        await EnsureConnectedAsync(provider, backgroundRefreshIfWarm: false, ct: ct, expectedGeneration: gen).ConfigureAwait(false);

        // Re-read model/effort only if initially empty before first connect populated defaults
        if (string.IsNullOrWhiteSpace(modelId)) modelId = _settings.Current.GetSelectedModel(provider);
        if (string.IsNullOrWhiteSpace(effort)) effort = _settings.Current.GetSelectedEffort(provider);

        EngineSlot slot;
        bool shouldResetSession;
        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_pool.TryGetValue(provider, out slot!))
            {
                slot = new EngineSlot(_engineFactory(provider));
                _pool[provider] = slot;
            }
            slot.ActiveTranslations++;
            slot.LastUsedUtc = DateTimeOffset.UtcNow;
            shouldResetSession = slot.PendingSessionReset;
            slot.PendingSessionReset = false;
        }
        finally
        {
            _poolLock.Release();
        }

        TranslationResult result;
        try
        {
            // Execute deferred idle session reset lazily on a real user turn (never via unattended background timer)
            if (shouldResetSession && slot.Engine.IsConnected && slot.Engine.HasConversationHistory)
            {
                try
                {
                    await slot.Engine.ResetSessionAsync(ct).ConfigureAwait(false);
                    if (slot.Engine.Catalog is { Models.Count: > 0 } refreshed)
                        _settings.SaveCachedCatalog(refreshed);
                }
                catch { }
            }

            result = await slot.Engine.TranslateAsync(request, modelId, effort, onDelta, ct).ConfigureAwait(false);
            slot.LastTranslationUtc = DateTimeOffset.UtcNow;
            slot.LastUsedUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            await _poolLock.WaitAsync().ConfigureAwait(false);
            try
            {
                slot.ActiveTranslations = Math.Max(0, slot.ActiveTranslations - 1);
            }
            finally
            {
                _poolLock.Release();
            }
        }

        // 3. Persist into 30-day cache & history
        if (!string.IsNullOrWhiteSpace(result.TranslatedText))
        {
            var sourceText = request.Kind == TranslationSourceKind.Text
                ? (request.Text ?? string.Empty).Trim()
                : "[截图翻译]";

            _cache.Upsert(
                contentHash: hash,
                sourceKind: request.Kind,
                sourceText: sourceText,
                imagePngBytes: request.ImagePngBytes,
                targetLanguage: request.TargetLanguage,
                translatedText: result.TranslatedText,
                providerId: result.ProviderId,
                modelId: result.ModelId,
                effort: result.Effort);
        }

        return result;
    }

    public async Task RunMaintenanceTickAsync(DateTimeOffset? nowOverride = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var sessionIdleTtl = TimeSpan.FromMinutes(Math.Max(1, _settings.Current.SessionIdleResetMinutes));
        var engineIdleTtl = TimeSpan.FromMinutes(Math.Max(2, _settings.Current.InactiveEngineIdleDisposeMinutes));

        var toDispose = new List<EngineSlot>();

        await _poolLock.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var (providerId, slot) in _pool.ToList())
            {
                if (slot.ActiveTranslations > 0)
                    continue;

                // Dispose ALL idle engines (both active and inactive) so zero CLI subprocesses linger when unused
                if ((now - slot.LastUsedUtc) >= engineIdleTtl)
                {
                    _pool.Remove(providerId);
                    toDispose.Add(slot);
                    continue;
                }

                // Mark stale session for lazy reset on the next real user translation (never emit unattended session/new)
                if (slot.Engine.IsConnected &&
                    slot.Engine.HasConversationHistory &&
                    slot.LastTranslationUtc.HasValue &&
                    (now - slot.LastTranslationUtc.Value) >= sessionIdleTtl)
                {
                    slot.PendingSessionReset = true;
                    slot.LastTranslationUtc = null;
                }
            }
        }
        finally
        {
            _poolLock.Release();
        }

        foreach (var slot in toDispose)
        {
            try { await slot.Engine.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    public bool IsInWarmPool(string providerId) => _pool.ContainsKey(providerId);

    /// <summary>
    /// Probes models for SettingsWindow using a completely isolated throwaway engine & staged config snapshot,
    /// immediately disposing the probe engine so cancelling Settings never leaves stray processes or mutates live config (W3-R1).
    /// </summary>
    public async Task<ModelCatalog> ProbeCatalogForSettingsAsync(
        string providerId,
        ProviderUserSettings stagedOverride,
        CancellationToken ct = default)
    {
        var snapshot = new ProviderUserSettings
        {
            Enabled = stagedOverride.Enabled,
            BinaryPath = stagedOverride.BinaryPath,
            DefaultModel = stagedOverride.DefaultModel,
            DefaultEffort = stagedOverride.DefaultEffort,
            TrustedPresetHash = stagedOverride.TrustedPresetHash,
            ExtraOptions = new Dictionary<string, string>(stagedOverride.ExtraOptions, StringComparer.OrdinalIgnoreCase)
        };

        await using var probeEngine = _settings.Registry.CreateEngine(providerId, _settings, snapshot);
        return await probeEngine.ConnectAsync(ct).ConfigureAwait(false);
    }

    private void ApplyDefaultSelectionIfMissing(string target, ModelCatalog catalog)
    {
        var def = _settings.Registry.GetById(target);
        var selectedModel = _settings.Current.GetSelectedModel(target);
        // Only fill in a default model when unset; NEVER silently replace an explicit user selection with another model/provider (B4-R1)
        if (string.IsNullOrWhiteSpace(selectedModel))
        {
            string? preferred = null;
            if (!string.IsNullOrWhiteSpace(def?.PreferredModelSubstring))
            {
                preferred = catalog.Models
                    .FirstOrDefault(m => m.Id.Contains(def.PreferredModelSubstring, StringComparison.OrdinalIgnoreCase))?.Id;
            }
            var fallback = preferred ?? catalog.DefaultModelId ?? catalog.Models.FirstOrDefault()?.Id ?? string.Empty;
            _settings.Current.SetSelectedModel(target, fallback);
            if (string.IsNullOrWhiteSpace(_settings.Current.GetDefaultModel(target)))
            {
                _settings.Current.SetDefaultModel(target, fallback);
                _settings.Save();
            }
        }

        var selectedEffort = _settings.Current.GetSelectedEffort(target);
        if (catalog.GlobalEfforts.Count > 0 && string.IsNullOrWhiteSpace(selectedEffort))
        {
            var preferredEffort = catalog.GlobalEfforts.Contains("low")
                ? "low"
                : (catalog.DefaultEffort ?? catalog.GlobalEfforts.FirstOrDefault() ?? "low");
            _settings.Current.SetSelectedEffort(target, preferredEffort);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _maintenanceTimer.DisposeAsync().ConfigureAwait(false);
        CancelActiveTranslation();
        await DisposeAllEnginesAsync().ConfigureAwait(false);
        _poolLock.Dispose();
    }

    private sealed class EngineSlot(ITranslationEngine engine)
    {
        public ITranslationEngine Engine { get; } = engine;
        public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? LastTranslationUtc { get; set; }
        public bool PendingSessionReset { get; set; }
        public int ActiveTranslations { get; set; }
    }
}
