namespace AgyTranslate.Models;

public sealed class HistoryEntry
{
    public long Id { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public TranslationSourceKind SourceKind { get; set; }
    public string SourceText { get; set; } = string.Empty;
    public string? ThumbnailPath { get; set; }
    public string TargetLanguage { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string Effort { get; set; } = string.Empty;
    public int HitCount { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastUsedAt { get; set; }

    public string PreviewTitle
    {
        get
        {
            if (SourceKind == TranslationSourceKind.Image)
                return "[截图] " + SingleLine(TranslatedText, 42);
            return SingleLine(SourceText, 48);
        }
    }

    public string PreviewSubtitle => SingleLine(TranslatedText, 60);

    public string MetaLabel =>
        $"{ModelId} · {HitCount}次 · {LastUsedAt.LocalDateTime:MM-dd HH:mm}";

    private static string SingleLine(string text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "…";
    }
}
