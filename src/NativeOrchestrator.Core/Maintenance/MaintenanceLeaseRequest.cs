namespace NativeOrchestrator;

/// <summary>What <see cref="ISagaMaintenanceStore.TryAcquireLeaseAsync"/> leases.</summary>
/// <param name="TaskName">The maintenance task.</param>
/// <param name="OccurrenceUtc">The occurrence of the maintenance schedule to run.</param>
/// <param name="Owner">The instance asking (<see cref="SagaOrchestratorOptions.InstanceName"/>).</param>
/// <param name="NowUtc">The current time. A lease that expires before it is free.</param>
/// <param name="ExpiresAtUtc">When the new lease expires.</param>
public sealed record MaintenanceLeaseRequest(string TaskName, DateTimeOffset OccurrenceUtc, string Owner, DateTimeOffset NowUtc, DateTimeOffset ExpiresAtUtc);
