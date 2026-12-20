using System.Diagnostics;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

public sealed class EngineCoordinator : IAsyncDisposable
{
    private readonly SettingsService _settings;
    private readonly HistoryCacheService _cache;
    private readonly Func<ProviderKind, ITranslationEngine> _engineFactory;
    private readonly SemaphoreSlim _poolLock = new(1, 1);
    private readonly Dictionary<ProviderKind, EngineSlot> _pool = new();
    private readonly System.Threading.Timer _maintenanceTimer;

    private CancellationTokenSource? _activeTurnCts;
    private int _disposed;

    public ProviderKind ActiveProvider => _settings.Current.ActiveProvider;
    public ModelCatalog? CurrentCatalog => GetCachedOrLiveCatalog(ActiveProvider);
    public bool IsConnected => _pool.TryGetValue(ActiveProvider, out var slot) && slot.Engine.IsConnected;

    public event Action<ModelCatalog>? CatalogUpdated;
    public event Action<string>? StatusChanged;

    public EngineCoordinator(
        SettingsService settings,
        HistoryCacheService cache,
        Func<ProviderKind, ITranslationEngine>? engineFactory = null)
    {
        _settings = settings;
        _cache = cache;
        _engineFactory = engineFactory ?? CreateDefaultEngine;

        // Periodic lightweight maintenance:
        // - Reset idle sessions after SessionIdleResetMinutes (default 5m, aligned with cloud KV cache TTL)
        // - Dispose inactive warm-pool engine after InactiveEngineIdleDisposeMinutes (default 15m)
        _maintenanceTimer = new System.Threading.Timer(
            _ => _ = RunMaintenanceTickAsync(),
            null,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));
    }

    private ITranslationEngine CreateDefaultEngine(ProviderKind kind) => kind switch
    {
        ProviderKind.Antigravity => new AntigravityAcpEngine(_settings),
        ProviderKind.Codex => new CodexAppServerEngine(_settings),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public ModelCatalog? GetCachedOrLiveCatalog(ProviderKind provider)
    {
        if (_pool.TryGetValue(provider, out var slot) && slot.Engine.Catalog is { Models.Count: > 0 } live)
            return live;
        return _settings.LoadCachedCatalog(provider);
    }

    public async Task<ModelCatalog> EnsureConnectedAsync(
        ProviderKind? provider = null,
        bool backgroundRefreshIfWarm = false,
        CancellationToken ct = default)
    {
        var target = provider ?? _settings.Current.ActiveProvider;
        EngineSlot slot;
        bool wasAlreadyConnected;

        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_settings.Current.ActiveProvider != target)
            {
                _settings.Current.ActiveProvider = target;
            }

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
            StatusChanged?.Invoke($"已就绪 ({target})");
            CatalogUpdated?.Invoke(liveCatalog);

            if (backgroundRefreshIfWarm)
            {
                _ = Task.Run(() => SilentRefreshCatalogAsync(target, slot));
            }
            return liveCatalog;
        }

        // SWR: emit local cached catalog immediately if available so UI never goes blank
        var cached = _settings.LoadCachedCatalog(target);
        if (cached != null)
        {
            ApplyDefaultSelectionIfMissing(target, cached);
            CatalogUpdated?.Invoke(cached);
        }

        StatusChanged?.Invoke($"正在连接 {target} 并同步模型列表...");
        var catalog = await slot.Engine.ConnectAsync(ct).ConfigureAwait(false);
        slot.LastUsedUtc = DateTimeOffset.UtcNow;

        _settings.SaveCachedCatalog(catalog);
        ApplyDefaultSelectionIfMissing(target, catalog);
        StatusChanged?.Invoke($"已就绪 ({target})");
        CatalogUpdated?.Invoke(catalog);
        return catalog;
    }

    public async Task<ModelCatalog> RestartAndRefreshAsync(ProviderKind? provider = null, CancellationToken ct = default)
    {
        var target = provider ?? _settings.Current.ActiveProvider;
        EngineSlot? oldSlot = null;

        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pool.Remove(target, out oldSlot))
            {
                StatusChanged?.Invoke($"正在重启 {target} 并刷新模型列表...");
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

        return await EnsureConnectedAsync(target, backgroundRefreshIfWarm: false, ct: ct).ConfigureAwait(false);
    }

    private async Task SilentRefreshCatalogAsync(ProviderKind target, EngineSlot slot)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var refreshed = await slot.Engine.RefreshModelsAsync(cts.Token).ConfigureAwait(false);
            if (refreshed.Models.Count > 0)
            {
                _settings.SaveCachedCatalog(refreshed);
                if (ActiveProvider == target)
                {
                    ApplyDefaultSelectionIfMissing(target, refreshed);
                    CatalogUpdated?.Invoke(refreshed);
                }
            }
        }
        catch
        {
            // Background refresh is best-effort; keep current working catalog
        }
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
        CancellationToken externalCt = default)
    {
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
                Enum.TryParse<ProviderKind>(cached.Provider, true, out var cachedProvider);
                return new TranslationResult(
                    TranslatedText: cached.TranslatedText,
                    Provider: cachedProvider,
                    ModelId: cached.ModelId,
                    Effort: cached.Effort,
                    FromCache: true,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    TtftMs: sw.ElapsedMilliseconds,
                    Usage: null);
            }
        }

        // 2. Ensure active engine is connected in warm pool
        var provider = _settings.Current.ActiveProvider;
        await EnsureConnectedAsync(provider, backgroundRefreshIfWarm: false, ct: ct).ConfigureAwait(false);

        EngineSlot slot;
        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            slot = _pool[provider];
            slot.LastUsedUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _poolLock.Release();
        }

        var modelId = _settings.Current.GetSelectedModel(provider);
        var effort = _settings.Current.GetSelectedEffort(provider);

        var result = await slot.Engine.TranslateAsync(request, modelId, effort, onDelta, ct).ConfigureAwait(false);
        slot.LastTranslationUtc = DateTimeOffset.UtcNow;
        slot.LastUsedUtc = DateTimeOffset.UtcNow;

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
                provider: result.Provider,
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
        var toResetSession = new List<EngineSlot>();

        await _poolLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var active = ActiveProvider;
            foreach (var (kind, slot) in _pool.ToList())
            {
                if (kind != active && (now - slot.LastUsedUtc) >= engineIdleTtl)
                {
                    _pool.Remove(kind);
                    toDispose.Add(slot);
                    continue;
                }

                if (slot.Engine.IsConnected &&
                    slot.Engine.HasConversationHistory &&
                    slot.LastTranslationUtc.HasValue &&
                    (now - slot.LastTranslationUtc.Value) >= sessionIdleTtl)
                {
                    toResetSession.Add(slot);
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

        foreach (var slot in toResetSession)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await slot.Engine.ResetSessionAsync(cts.Token).ConfigureAwait(false);
                slot.LastTranslationUtc = null;
                if (slot.Engine.Catalog is { Models.Count: > 0 } refreshed)
                {
                    _settings.SaveCachedCatalog(refreshed);
                }
            }
            catch
            {
                // Best-effort idle reset
            }
        }
    }

    public bool IsInWarmPool(ProviderKind provider) => _pool.ContainsKey(provider);

    public async Task<ModelCatalog> FetchCatalogForSettingsAsync(ProviderKind provider, CancellationToken ct = default)
    {
        EngineSlot slot;
        bool alreadyConnected;
        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_pool.TryGetValue(provider, out slot!))
            {
                slot = new EngineSlot(_engineFactory(provider));
                _pool[provider] = slot;
            }
            slot.LastUsedUtc = DateTimeOffset.UtcNow;
            alreadyConnected = slot.Engine.IsConnected && slot.Engine.Catalog != null;
        }
        finally
        {
            _poolLock.Release();
        }

        var catalog = alreadyConnected
            ? await slot.Engine.RefreshModelsAsync(ct).ConfigureAwait(false)
            : await slot.Engine.ConnectAsync(ct).ConfigureAwait(false);

        if (catalog.Models.Count > 0)
            _settings.SaveCachedCatalog(catalog);

        return catalog;
    }

    private void ApplyDefaultSelectionIfMissing(ProviderKind target, ModelCatalog catalog)
    {
        var selectedModel = _settings.Current.GetSelectedModel(target);
        if (string.IsNullOrWhiteSpace(selectedModel) || !catalog.Models.Any(m => m.Id == selectedModel))
        {
            var preferred = target == ProviderKind.Antigravity
                ? catalog.Models.FirstOrDefault(m => m.Id.Contains("hydrogen", StringComparison.OrdinalIgnoreCase))?.Id
                : catalog.DefaultModelId;
            var fallback = preferred ?? catalog.Models.FirstOrDefault()?.Id ?? string.Empty;
            _settings.Current.SetSelectedModel(target, fallback);
            if (string.IsNullOrWhiteSpace(_settings.Current.GetDefaultModel(target)))
            {
                _settings.Current.SetDefaultModel(target, fallback);
                _settings.Save();
            }
        }

        var selectedEffort = _settings.Current.GetSelectedEffort(target);
        if (string.IsNullOrWhiteSpace(selectedEffort) || !catalog.GlobalEfforts.Contains(selectedEffort))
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
        _poolLock.Dispose();
    }

    private sealed class EngineSlot(ITranslationEngine engine)
    {
        public ITranslationEngine Engine { get; } = engine;
        public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? LastTranslationUtc { get; set; }
    }
}
