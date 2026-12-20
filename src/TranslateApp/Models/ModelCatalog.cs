namespace AgyTranslate.Models;

public sealed record ModelOption(
    string Id,
    string DisplayName,
    IReadOnlyList<string> SupportedEfforts,
    string DefaultEffort)
{
    public override string ToString() => DisplayName;
}

public sealed record ModelCatalog(
    ProviderKind Provider,
    IReadOnlyList<ModelOption> Models,
    IReadOnlyList<string> GlobalEfforts,
    string? DefaultModelId,
    string? DefaultEffort);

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
    ProviderKind Provider,
    string ModelId,
    string Effort,
    bool FromCache,
    long ElapsedMs,
    long? TtftMs,
    TranslationUsage? Usage);
