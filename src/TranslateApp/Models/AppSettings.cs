using System.Text.Json.Serialization;

namespace AgyTranslate.Models;

public enum ProviderKind
{
    Antigravity = 0,
    Codex = 1
}

public sealed class AppSettings
{
    // Startup defaults configured in SettingsWindow
    public ProviderKind DefaultProvider { get; set; } = ProviderKind.Antigravity;
    public string AntigravityModel { get; set; } = "gemini-4-hydrogen";
    public string AntigravityThoughtLevel { get; set; } = "low";
    public string AntigravityBinaryPath { get; set; } = string.Empty;
    public string AntigravityAgentName { get; set; } = "translator";

    public string CodexModel { get; set; } = string.Empty;
    public string CodexReasoningEffort { get; set; } = "low";
    public string CodexBinaryPath { get; set; } = string.Empty;

    // Runtime-only active state (initialized from defaults on startup; temporary switches in popup do NOT overwrite defaults)
    [JsonIgnore]
    public ProviderKind ActiveProvider { get; set; } = ProviderKind.Antigravity;

    [JsonIgnore]
    private readonly Dictionary<ProviderKind, string> _runtimeModels = new();

    [JsonIgnore]
    private readonly Dictionary<ProviderKind, string> _runtimeEfforts = new();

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
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 520;
    public double WindowHeight { get; set; } = 400;

    public void InitializeRuntimeFromDefaults()
    {
        ActiveProvider = DefaultProvider;
        _runtimeModels[ProviderKind.Antigravity] = AntigravityModel;
        _runtimeEfforts[ProviderKind.Antigravity] = AntigravityThoughtLevel;
        _runtimeModels[ProviderKind.Codex] = CodexModel;
        _runtimeEfforts[ProviderKind.Codex] = CodexReasoningEffort;
    }

    public string GetDefaultModel(ProviderKind kind) =>
        kind == ProviderKind.Antigravity ? AntigravityModel : CodexModel;

    public void SetDefaultModel(ProviderKind kind, string value)
    {
        if (kind == ProviderKind.Antigravity) AntigravityModel = value;
        else CodexModel = value;
        _runtimeModels[kind] = value;
    }

    public string GetDefaultEffort(ProviderKind kind) =>
        kind == ProviderKind.Antigravity ? AntigravityThoughtLevel : CodexReasoningEffort;

    public void SetDefaultEffort(ProviderKind kind, string value)
    {
        if (kind == ProviderKind.Antigravity) AntigravityThoughtLevel = value;
        else CodexReasoningEffort = value;
        _runtimeEfforts[kind] = value;
    }

    public string GetSelectedModel(ProviderKind kind) =>
        _runtimeModels.TryGetValue(kind, out var m) ? m : GetDefaultModel(kind);

    public void SetSelectedModel(ProviderKind kind, string value)
    {
        _runtimeModels[kind] = value;
    }

    public string GetSelectedEffort(ProviderKind kind) =>
        _runtimeEfforts.TryGetValue(kind, out var e) ? e : GetDefaultEffort(kind);

    public void SetSelectedEffort(ProviderKind kind, string value)
    {
        _runtimeEfforts[kind] = value;
    }
}
