using System.Text.Json.Serialization;

namespace AgyTranslate.Models;

public enum WorkingDirectoryPolicy
{
    IsolatedEmpty = 0,
    TranslatorAgentWorkspace = 1
}

public sealed record EngineCapabilities(
    bool SupportsImageInput = true,
    bool SupportsEffort = true,
    bool SupportsDynamicModelCatalog = true,
    bool SupportsSessionReuse = true);

public sealed record CustomOptionField(
    string Key,
    string Label,
    string DefaultValue = "",
    string? Placeholder = null,
    string? ValidationPattern = null);

public sealed record ProviderDefinition
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string ShortName { get; init; } = string.Empty;
    public required string Driver { get; init; }
    public IReadOnlyList<string> BinaryCandidates { get; init; } = [];
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public WorkingDirectoryPolicy WorkingDirPolicy { get; init; } = WorkingDirectoryPolicy.IsolatedEmpty;
    public EngineCapabilities Capabilities { get; init; } = new();
    public string? PreferredModelSubstring { get; init; }
    public IReadOnlyList<ModelOption> FallbackModels { get; init; } = [];
    public IReadOnlyList<CustomOptionField> ExtraFields { get; init; } = [];
    public bool EnabledByDefault { get; init; } = true;

    [JsonIgnore]
    public bool IsBuiltIn { get; init; }

    [JsonIgnore]
    public string? SourceFilePath { get; init; }

    [JsonIgnore]
    public string CompactLabel => string.IsNullOrWhiteSpace(ShortName) ? DisplayName : ShortName;

    public override string ToString() => DisplayName;
}
