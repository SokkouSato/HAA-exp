namespace Haa.Core.EngineBridge;

/// <summary>
/// Opt-in Named Pipe JSON-RPC 2.0 client contract for talking to a local HAA-engine host.
/// Implementations must have zero side effects on local ConfigStore or TaskRunner state
/// when no HAA-engine host is running.
/// </summary>
public interface IHaaEngineClient
{
    string PipeName { get; }

    Task<bool> IsHostAvailableAsync(CancellationToken cancellationToken = default);

    Task<EngineCatalogDescribeResult> DescribeCatalogAsync(
        string languageCode = "zh_cn",
        CancellationToken cancellationToken = default);

    Task<EngineStateSnapshot> GetStateSnapshotAsync(
        CancellationToken cancellationToken = default);

    Task<EngineDiagnosticReport> InspectDiagnosticsAsync(
        CancellationToken cancellationToken = default);

    Task<EngineInventoryQueryResult> QueryInventoryAsync(
        EngineInventoryQueryRequest? request = null,
        CancellationToken cancellationToken = default);

    Task<EngineRunPreviewResult> PreviewRunAsync(
        EngineRunDraft draft,
        CancellationToken cancellationToken = default);

    Task<EngineRunSubmitResult> SubmitRunAsync(
        EngineRunSubmitRequest request,
        CancellationToken cancellationToken = default);

    Task<EngineRunCancelResult> CancelRunAsync(
        EngineRunCancelRequest request,
        CancellationToken cancellationToken = default);

    Task<EngineEventsReadResult> ReadEventsAsync(
        EngineEventsReadRequest? request = null,
        CancellationToken cancellationToken = default);
}
