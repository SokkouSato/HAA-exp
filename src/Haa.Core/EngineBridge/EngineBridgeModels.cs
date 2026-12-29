using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haa.Core.EngineBridge;

// ---- JSON-RPC 2.0 wire envelope ----

public sealed record EngineRpcRequest(
    string Jsonrpc,
    string? Id,
    string Method,
    JsonElement? Params = null);

public sealed record EngineRpcError(
    int Code,
    string Message,
    string? ErrorCode = null);

public sealed record EngineRpcResponse(
    string Jsonrpc,
    string? Id,
    JsonElement? Result = null,
    EngineRpcError? Error = null);

// ---- host.ping ----

public sealed record EnginePingResult(
    bool Ok,
    string PipeName,
    string InstallHash,
    DateTimeOffset ServerTimeUtc);

// ---- catalog.describe ----

public sealed record EngineCatalogDescribeParams(string? LanguageCode = null);

public enum EngineTaskCapabilityDiagnosticSeverity
{
    Warning,
    Error
}

public sealed record EngineTaskCapabilityDiagnostic(
    string Code,
    EngineTaskCapabilityDiagnosticSeverity Severity,
    string? TaskEntry,
    string? PropertyName,
    string Message);

public sealed record EngineTaskCapabilitySpec(
    string Entry,
    bool IsStartupPanel = false,
    bool SupportsFormation = false,
    bool SupportsCombatScript = false,
    string? CombatScriptTargetNode = null,
    string? TeamOption = null,
    IReadOnlyList<string>? ReplacedHiddenOptions = null,
    IReadOnlyList<string>? AdvancedOptions = null,
    string? FormationTargetNode = null,
    string? SupportTargetNode = null);

public sealed record EngineCatalogTaskSummary(
    string Entry,
    string Name,
    string Label,
    string? StableId,
    bool DefaultCheck,
    IReadOnlyList<string> Options,
    EngineTaskCapabilitySpec Capabilities);

public sealed record EngineCatalogOptionCaseSummary(
    string Name,
    string Label,
    string? StableId,
    IReadOnlyList<string> ChildOptions);

public sealed record EngineCatalogInputSummary(
    string Name,
    string Label,
    string Default,
    string PipelineType,
    string? Verify);

public sealed record EngineCatalogOptionSummary(
    string Name,
    string Type,
    string Label,
    string? DefaultCase,
    IReadOnlyList<EngineCatalogOptionCaseSummary> Cases,
    IReadOnlyList<EngineCatalogInputSummary> Inputs);

public sealed record EngineCatalogDescribeResult(
    int InterfaceVersion,
    string Name,
    string Version,
    string LanguageCode,
    IReadOnlyList<string> AvailableLanguages,
    IReadOnlyList<EngineCatalogTaskSummary> Tasks,
    IReadOnlyDictionary<string, EngineCatalogOptionSummary> Options,
    IReadOnlyList<EngineTaskCapabilityDiagnostic> Diagnostics);

// ---- Run / Ledger / Events ----

public enum EngineRunState
{
    Pending,
    DispatchMarked,
    Running,
    Succeeded,
    Failed,
    Stopped,
    OutcomeUnknown,
    Cancelled
}

public static class EngineRunStateExtensions
{
    public static bool IsTerminal(this EngineRunState state) => state is
        EngineRunState.Succeeded or
        EngineRunState.Failed or
        EngineRunState.Stopped or
        EngineRunState.OutcomeUnknown or
        EngineRunState.Cancelled;
}

public sealed class EngineOptionValue
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Value { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SelectedCases { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Inputs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, EngineOptionValue>? Children { get; set; }
}

public sealed record EngineRunBudget(
    int? MaxSpentAp = null,
    int? MaxRuns = null,
    bool AllowPremium = false,
    int MaxMiniPotions = 0,
    int MaxHalfPotions = 0,
    int MaxFullPotions = 0);

public sealed record EngineRequestedExecutionPolicy(
    string? PreRunScript = null,
    string? PostRunScript = null,
    bool RunProgram = false,
    bool Shutdown = false,
    bool CloseController = false,
    bool StrictMode = true,
    bool UntrustedSource = true);

public sealed record EngineSanitizedExecutionPolicy(
    bool StrictMode,
    bool CloseController,
    bool ScriptsStripped,
    IReadOnlyList<string> StrippedFields);

public sealed record EngineTaskDraft(
    string TaskEntry,
    IReadOnlyDictionary<string, EngineOptionValue>? Options = null);

public sealed record EngineRunDraft(
    IReadOnlyList<EngineTaskDraft> Tasks,
    EngineRunBudget? Budget = null,
    EngineRequestedExecutionPolicy? Policy = null,
    string? DeviceId = null,
    string? PlayerSpaceId = null,
    string? LanguageCode = null,
    string? Notes = null);

public enum EngineCompileIssueSeverity
{
    Warning,
    Error
}

public sealed record EngineCompileIssue(
    string Code,
    EngineCompileIssueSeverity Severity,
    string? TaskEntry,
    string? OptionName,
    string? FieldName,
    string Message);

public sealed record EngineCompiledTaskCommitment(
    string Entry,
    string? StableId,
    string Name,
    IReadOnlyDictionary<string, string> ResolvedSelections,
    string PipelineOverrideJson);

public sealed record EngineCompiledCommitment(
    string PreviewId,
    string ContentDigest,
    string InterfaceVersion,
    string LanguageCode,
    string? DeviceId,
    string PlayerSpaceId,
    IReadOnlyList<EngineCompiledTaskCommitment> Tasks,
    EngineRunBudget Budget,
    EngineSanitizedExecutionPolicy Policy,
    IReadOnlyList<EngineCompileIssue> Warnings,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record EngineRunPreviewResult(
    bool Ok,
    EngineCompiledCommitment? Commitment,
    IReadOnlyList<EngineCompileIssue> Errors,
    IReadOnlyList<EngineCompileIssue> Warnings);

public sealed record EngineRunSubmitRequest(
    string PreviewDigest,
    string IdempotencyKey,
    string? Caller = null);

public sealed record EngineRunSubmitResult(
    bool Ok,
    string? ErrorCode,
    string? Message,
    string? IntentId,
    EngineRunState? State,
    bool IdempotentReplay,
    string? ContentDigest,
    DateTimeOffset? CreatedAtUtc);

public sealed record EngineRunCancelRequest(
    string IntentId,
    bool Force = false);

public sealed record EngineRunCancelResult(
    bool Ok,
    string? ErrorCode,
    string? Message,
    string? IntentId,
    EngineRunState? State,
    bool ForceRequested);

public sealed record EngineRunReceipt(
    string IntentId,
    string ContentDigest,
    EngineRunState TerminalState,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    string ReasonCode,
    string Message,
    bool GracefulStopRequested,
    bool ForceStopInvoked,
    EngineRunBudget Budget);

public sealed record EngineRunEventRecord(
    long Seq,
    string IntentId,
    string EventType,
    EngineRunState State,
    string ReasonCode,
    string Message,
    DateTimeOffset OccurredAtUtc);

public sealed record EngineEventsReadRequest(
    long AfterSeq = 0,
    int Limit = 100,
    string? IntentId = null,
    int WaitTimeoutMs = 0);

public sealed record EngineEventsReadResult(
    IReadOnlyList<EngineRunEventRecord> Events,
    long NextAfterSeq,
    bool HasMore,
    EngineRunReceipt? LatestReceipt);

// ---- state.snapshot ----

public sealed record EngineResourceMetricSnapshot(
    int Value,
    int? UpperLimit,
    DateTimeOffset? UpdatedAtUtc,
    double? AgeSeconds,
    bool IsFresh,
    bool IsFutureTimestamp);

public sealed record EngineAppStateSnapshot(
    bool Exists,
    string? SourceSection,
    DateTimeOffset ReadAtUtc,
    EngineResourceMetricSnapshot? Ap,
    EngineResourceMetricSnapshot? Dp,
    long? Stone,
    long? Rf,
    long? Coin,
    string? WeeklyMissionsJson,
    IReadOnlyList<string> Warnings);

public sealed record EngineRunIntentSummary(
    string IntentId,
    string ContentDigest,
    EngineRunState State,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    EngineRunReceipt? Receipt);

public sealed record EngineInventorySpaceSummary(
    string PlayerSpaceId,
    DateTimeOffset? LastCapturedAtUtc,
    int ItemCount,
    int CharacterCount,
    int ArCardCount,
    IReadOnlyList<string> ResourceKeys);

public sealed record EngineInventorySummary(
    IReadOnlyList<EngineInventorySpaceSummary> PlayerSpaces,
    int TotalEventsApplied);

public sealed record EngineStateSnapshot(
    string InstallHash,
    DateTimeOffset ObservedAtUtc,
    EngineAppStateSnapshot AppState,
    string? ActiveIntentId,
    EngineRunState? ActiveState,
    IReadOnlyList<EngineRunIntentSummary> RecentIntents,
    long LastEventSeq,
    EngineInventorySummary Inventory);

// ---- diagnose.inspect ----

public sealed record EngineDiagnosticCheck(
    string Id,
    string Category,
    string Status,
    string Message,
    string? Detail = null);

public sealed record EngineLedgerDiagnosticSummary(
    int TotalIntents,
    int ActiveCount,
    int OutcomeUnknownCount,
    int FailedCount,
    int SucceededCount,
    int StoppedCount,
    int CancelledCount,
    long LastEventSeq,
    IReadOnlyList<EngineRunReceipt> RecentTerminalReceipts,
    IReadOnlyList<EngineRunEventRecord> RecentErrorEvents);

public sealed record EngineDiagnosticReport(
    bool Ok,
    string OverallStatus,
    string InstallHash,
    string PipeName,
    string RootDirectory,
    string AssetsDirectory,
    DateTimeOffset GeneratedAtUtc,
    bool CatalogLoaded,
    int CatalogTaskCount,
    int CatalogOptionCount,
    string? CatalogError,
    EngineAppStateSnapshot AppState,
    EngineInventorySummary Inventory,
    EngineLedgerDiagnosticSummary Ledger,
    IReadOnlyList<EngineDiagnosticCheck> Checks);

// ---- inventory.query ----

public sealed record EngineInventoryQueryRequest(
    string? PlayerSpaceId = null,
    string? ItemId = null,
    string? NameContains = null,
    string? Category = null,
    int? MinQuantity = null,
    string? CardId = null,
    string? ArId = null,
    bool IncludeResources = true,
    bool IncludeItems = true,
    bool IncludeCharacters = true,
    bool IncludeArCards = true,
    int Limit = 200);

public sealed record EngineInventoryQueriedResource(
    string Key,
    long Value,
    long? UpperLimit,
    DateTimeOffset ObservedAtUtc,
    string Source,
    string EventId);

public sealed record EngineInventoryQueriedItem(
    string ItemId,
    int Quantity,
    string? Name,
    string? Category,
    DateTimeOffset ObservedAtUtc,
    string Source,
    string EventId);

public sealed record EngineInventoryQueriedCharacter(
    string CardId,
    int? Level,
    int? LimitBreak,
    int? SkillLevel,
    DateTimeOffset ObservedAtUtc,
    string Source,
    string EventId);

public sealed record EngineInventoryQueriedArCard(
    string ArId,
    int? Level,
    int? LimitBreak,
    DateTimeOffset ObservedAtUtc,
    string Source,
    string EventId);

public sealed record EngineInventoryQuerySpaceResult(
    string PlayerSpaceId,
    DateTimeOffset? LastCapturedAtUtc,
    IReadOnlyList<EngineInventoryQueriedResource> Resources,
    IReadOnlyList<EngineInventoryQueriedItem> Items,
    IReadOnlyList<EngineInventoryQueriedCharacter> Characters,
    IReadOnlyList<EngineInventoryQueriedArCard> ArCards);

public sealed record EngineInventoryQueryResult(
    bool Ok,
    string? ErrorCode,
    string? Message,
    int TotalSpacesMatched,
    int ReturnedResourceCount,
    int ReturnedItemCount,
    int ReturnedCharacterCount,
    int ReturnedArCardCount,
    bool Truncated,
    IReadOnlyList<EngineInventoryQuerySpaceResult> Spaces);

// ---- Source-generated JSON context matching HAA-engine camelCase + string enums ----

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(EngineRpcRequest))]
[JsonSerializable(typeof(EngineRpcError))]
[JsonSerializable(typeof(EngineRpcResponse))]
[JsonSerializable(typeof(EnginePingResult))]
[JsonSerializable(typeof(EngineCatalogDescribeParams))]
[JsonSerializable(typeof(EngineCatalogDescribeResult))]
[JsonSerializable(typeof(EngineStateSnapshot))]
[JsonSerializable(typeof(EngineDiagnosticReport))]
[JsonSerializable(typeof(EngineInventoryQueryRequest))]
[JsonSerializable(typeof(EngineInventoryQueryResult))]
[JsonSerializable(typeof(EngineOptionValue))]
[JsonSerializable(typeof(EngineRunDraft))]
[JsonSerializable(typeof(EngineRunPreviewResult))]
[JsonSerializable(typeof(EngineRunSubmitRequest))]
[JsonSerializable(typeof(EngineRunSubmitResult))]
[JsonSerializable(typeof(EngineRunCancelRequest))]
[JsonSerializable(typeof(EngineRunCancelResult))]
[JsonSerializable(typeof(EngineEventsReadRequest))]
[JsonSerializable(typeof(EngineEventsReadResult))]
public sealed partial class EngineBridgeJsonContext : JsonSerializerContext;
