namespace NativeOrchestrator;

/// <summary>The outcome of <see cref="ISagaMaintenanceStore.TryAcquireLeaseAsync"/>.</summary>
public enum MaintenanceLeaseOutcome
{
  /// <summary>This instance holds the lease and runs the occurrence.</summary>
  Acquired,

  /// <summary>Another instance holds an unexpired lease on the task; it may still be running the occurrence.</summary>
  Held,

  /// <summary>The occurrence (or a later one) was already completed.</summary>
  AlreadyCompleted,
}
