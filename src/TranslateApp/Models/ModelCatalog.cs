using System.Text.Json.Serialization;

namespace AgyTranslate.Models;

public sealed record ModelOption(
    string Id,
    string DisplayName,
    IReadOnlyList<string> SupportedEfforts,
    string DefaultEffort)
{
    public override string ToString() => DisplayName;
}

public sealed record ModelCatalog
{
    public string ProviderId { get; init; } = string.Empty;
    public IReadOnlyList<ModelOption> Models { get; init; } = [];
    public IReadOnlyList<string> GlobalEfforts { get; init; } = [];
    public string? DefaultModelId { get; init; }
    public string? DefaultEffort { get; init; }

    // Legacy v0.1 cache compatibility ("Provider": "Antigravity" | "Codex")
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider
    {
        get => null;
        init
        {
            if (string.IsNullOrWhiteSpace(ProviderId) && !string.IsNullOrWhiteSpace(value))
                ProviderId = NormalizeLegacyProviderId(value);
        }
    }

    public ModelCatalog() { }

    public ModelCatalog(
        string providerId,
        IReadOnlyList<ModelOption> models,
        IReadOnlyList<string> globalEfforts,
        string? defaultModelId,
        string? defaultEffort)
    {
        ProviderId = providerId;
        Models = models;
        GlobalEfforts = globalEfforts;
        DefaultModelId = defaultModelId;
        DefaultEffort = defaultEffort;
    }

    public static string NormalizeLegacyProviderId(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "antigravity" => "antigravity",
        "codex" => "codex",
        var other => other
    };
}

public enum TranslationSourceKind
{
    Text = 0,
    Image = 1
}

public sealed record TranslationRequest(
    TranslationSourceKind Kind,
    string? Text,
    byte[]? ImagePngBytes,
    string TargetLanguage,
    bool BypassCache = false);

public sealed record TranslationUsage(
    int InputTokens,
    int OutputTokens,
    int ThoughtTokens,
    int CachedReadTokens);

public sealed record TranslationResult(
    string TranslatedText,
    string ProviderId,
    string ModelId,
    string Effort,
    bool FromCache,
    long ElapsedMs,
    long? TtftMs,
    TranslationUsage? Usage);
