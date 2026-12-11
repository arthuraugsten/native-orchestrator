namespace NativeOrchestrator;

/// <summary>
/// A job that <see cref="SagaMaintenanceService"/> runs at each maintenance occurrence, on one instance at a time. Each
/// task has its own lease, named after the task.
/// </summary>
internal interface ISagaMaintenanceTask
{
  /// <summary>The task's name: stored as the lease's key, so keep it stable.</summary>
  string Name { get; }

  /// <summary>
  /// Runs the task. It must be idempotent: after a crash or a lost lease, another instance runs it again. Long work
  /// renews the lease with <see cref="MaintenanceRun.RenewLeaseAsync"/> as it goes.
  /// </summary>
  /// <returns><see langword="true"/> if it finished; <see langword="false"/> if it stopped because the lease was lost.</returns>
  Task<bool> RunAsync(MaintenanceRun run, CancellationToken cancellationToken);
}
