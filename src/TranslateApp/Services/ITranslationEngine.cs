using AgyTranslate.Models;

namespace AgyTranslate.Services;

public interface ITranslationEngine : IAsyncDisposable
{
    string ProviderId { get; }
    ProviderDefinition Definition { get; }
    EngineCapabilities Capabilities => Definition.Capabilities;
    bool IsConnected { get; }
    bool HasConversationHistory { get; }
    ModelCatalog? Catalog { get; }

    Task<ModelCatalog> ConnectAsync(CancellationToken ct = default);

    Task<ModelCatalog> RefreshModelsAsync(CancellationToken ct = default);

    Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        string modelId,
        string effort,
        Action<string> onDelta,
        CancellationToken ct = default);

    Task ResetSessionAsync(CancellationToken ct = default);
}
