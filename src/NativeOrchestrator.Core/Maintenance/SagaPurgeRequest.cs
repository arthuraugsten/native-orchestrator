namespace NativeOrchestrator;

/// <summary>What <see cref="ISagaMaintenanceStore.PurgeFinishedSagasAsync"/> deletes.</summary>
/// <param name="CompletedBeforeUtc">Only sagas whose <see cref="SagaRecord.CompletedAtUtc"/> is before this.</param>
/// <param name="Statuses">Only sagas with one of these statuses: always finished ones.</param>
/// <param name="MaxCount">The most sagas to delete in this call.</param>
/// <param name="NowUtc">The current time. A saga whose lease expires after it is kept.</param>
public sealed record SagaPurgeRequest(DateTimeOffset CompletedBeforeUtc, IReadOnlyList<SagaStatus> Statuses, int MaxCount, DateTimeOffset NowUtc);
