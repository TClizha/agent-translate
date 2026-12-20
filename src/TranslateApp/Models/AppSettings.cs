using System.Text.Json.Serialization;

namespace AgyTranslate.Models;

public sealed class ProviderUserSettings
{
    public bool Enabled { get; set; } = true;
    public string BinaryPath { get; set; } = string.Empty;
    public string DefaultModel { get; set; } = string.Empty;
    public string DefaultEffort { get; set; } = "low";
    public string? TrustedPresetHash { get; set; }
    public bool RiskNoticeAcknowledged { get; set; }
    public Dictionary<string, string> ExtraOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string GetOption(string key, string fallback = "") =>
        ExtraOptions.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;

    public void SetOption(string key, string value)
    {
        ExtraOptions[key] = value;
    }
}

public sealed class AppSettings
{
    public string DefaultProviderId { get; set; } = "codex";

    public Dictionary<string, ProviderUserSettings> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Runtime-only active state (initialized from defaults on startup; temporary switches in popup do NOT overwrite defaults)
    [JsonIgnore]
    public string ActiveProviderId { get; set; } = "codex";

    [JsonIgnore]
    private readonly Dictionary<string, string> _runtimeModels = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    private readonly Dictionary<string, string> _runtimeEfforts = new(StringComparer.OrdinalIgnoreCase);

    public string TargetLanguage { get; set; } = "Simplified Chinese";
    public string TextHotkey { get; set; } = "Alt+Q";
    public string ScreenshotHotkey { get; set; } = "Alt+W";

    public int CacheRetentionDays { get; set; } = 30;
    public int MaxTurnsPerSession { get; set; } = 10;
    public int SessionIdleResetMinutes { get; set; } = 5;
    public int InactiveEngineIdleDisposeMinutes { get; set; } = 15;

    public bool PinWindow { get; set; } = false;
    public bool FollowMouse { get; set; } = true;
    public bool FallbackToClipboardWhenNoSelection { get; set; } = false;
    public bool CheckUpdatesOnStartup { get; set; } = true;
    public string? SkippedUpdateVersion { get; set; }

    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 520;
    public double WindowHeight { get; set; } = 400;

    // --- Legacy v0.1.0 one-way deserialization compatibility shims (migrated on Load, never written back) ---
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultProvider { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AntigravityModel { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AntigravityThoughtLevel { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AntigravityBinaryPath { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AntigravityAgentName { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CodexModel { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CodexReasoningEffort { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CodexBinaryPath { get; set; }

    public bool MigrateLegacyV1FieldsIfNeeded()
    {
        bool migrated = false;

        // Ensure case-insensitive dictionary after System.Text.Json deserialization
        if (Providers.Comparer != StringComparer.OrdinalIgnoreCase)
        {
            Providers = new Dictionary<string, ProviderUserSettings>(Providers, StringComparer.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(DefaultProvider))
        {
            DefaultProviderId = ModelCatalog.NormalizeLegacyProviderId(DefaultProvider);
            DefaultProvider = null;
            migrated = true;
        }

        if (AntigravityModel != null || AntigravityThoughtLevel != null || AntigravityBinaryPath != null || AntigravityAgentName != null)
        {
            var agy = GetOrCreateProvider("antigravity");
            if (!string.IsNullOrWhiteSpace(AntigravityModel) && string.IsNullOrWhiteSpace(agy.DefaultModel))
                agy.DefaultModel = AntigravityModel;
            if (!string.IsNullOrWhiteSpace(AntigravityThoughtLevel))
                agy.DefaultEffort = AntigravityThoughtLevel;
            if (!string.IsNullOrWhiteSpace(AntigravityBinaryPath) && string.IsNullOrWhiteSpace(agy.BinaryPath))
                agy.BinaryPath = AntigravityBinaryPath;
            if (!string.IsNullOrWhiteSpace(AntigravityAgentName))
                agy.SetOption("agentName", AntigravityAgentName);

            AntigravityModel = null;
            AntigravityThoughtLevel = null;
            AntigravityBinaryPath = null;
            AntigravityAgentName = null;
            migrated = true;
        }

        if (CodexModel != null || CodexReasoningEffort != null || CodexBinaryPath != null)
        {
            var codex = GetOrCreateProvider("codex");
            if (!string.IsNullOrWhiteSpace(CodexModel) && string.IsNullOrWhiteSpace(codex.DefaultModel))
                codex.DefaultModel = CodexModel;
            if (!string.IsNullOrWhiteSpace(CodexReasoningEffort))
                codex.DefaultEffort = CodexReasoningEffort;
            if (!string.IsNullOrWhiteSpace(CodexBinaryPath) && string.IsNullOrWhiteSpace(codex.BinaryPath))
                codex.BinaryPath = CodexBinaryPath;

            CodexModel = null;
            CodexReasoningEffort = null;
            CodexBinaryPath = null;
            migrated = true;
        }

        return migrated;
    }

    public ProviderUserSettings GetOrCreateProvider(string providerId, bool defaultEnabled = true)
    {
        if (!Providers.TryGetValue(providerId, out var cfg))
        {
            cfg = new ProviderUserSettings { Enabled = defaultEnabled };
            Providers[providerId] = cfg;
        }
        return cfg;
    }

    public void InitializeRuntimeFromDefaults()
    {
        ActiveProviderId = string.IsNullOrWhiteSpace(DefaultProviderId) ? "antigravity" : DefaultProviderId;
        _runtimeModels.Clear();
        _runtimeEfforts.Clear();
        foreach (var (id, cfg) in Providers)
        {
            _runtimeModels[id] = cfg.DefaultModel;
            _runtimeEfforts[id] = cfg.DefaultEffort;
        }
    }

    public string GetDefaultModel(string providerId) =>
        Providers.TryGetValue(providerId, out var cfg) ? cfg.DefaultModel : string.Empty;

    public void SetDefaultModel(string providerId, string value)
    {
        var cfg = GetOrCreateProvider(providerId);
        cfg.DefaultModel = value;
        _runtimeModels[providerId] = value;
    }

    public string GetDefaultEffort(string providerId) =>
        Providers.TryGetValue(providerId, out var cfg) ? cfg.DefaultEffort : "low";

    public void SetDefaultEffort(string providerId, string value)
    {
        var cfg = GetOrCreateProvider(providerId);
        cfg.DefaultEffort = value;
        _runtimeEfforts[providerId] = value;
    }

    public string GetSelectedModel(string providerId) =>
        _runtimeModels.TryGetValue(providerId, out var m) ? m : GetDefaultModel(providerId);

    public void SetSelectedModel(string providerId, string value)
    {
        _runtimeModels[providerId] = value;
    }

    public string GetSelectedEffort(string providerId) =>
        _runtimeEfforts.TryGetValue(providerId, out var e) ? e : GetDefaultEffort(providerId);

    public void SetSelectedEffort(string providerId, string value)
    {
        _runtimeEfforts[providerId] = value;
    }
}
