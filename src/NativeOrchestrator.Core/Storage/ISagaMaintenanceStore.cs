namespace NativeOrchestrator;

/// <summary>
/// The store side of maintenance (<c>AddMaintenance</c>): a lease per maintenance task, so one instance runs each
/// occurrence, and the purge of finished sagas. A store that implements it alongside <see cref="ISagaRepository"/> and
/// <see cref="ISagaWorkQueue"/> is registered for it by <see cref="SagaOrchestratorBuilder.UseStore{TStore}"/>.
/// </summary>
public interface ISagaMaintenanceStore
{
  /// <summary>
  /// Leases a maintenance task for one occurrence, in one atomic operation. It is
  /// <see cref="MaintenanceLeaseOutcome.Acquired"/> only if the occurrence isn't completed yet (no later or equal
  /// occurrence was completed) and the task's lease is free or expired at <see cref="MaintenanceLeaseRequest.NowUtc"/>.
  /// </summary>
  /// <param name="request">What to lease.</param>
  /// <param name="cancellationToken">Cancels the operation.</param>
  Task<MaintenanceLeaseResult> TryAcquireLeaseAsync(MaintenanceLeaseRequest request, CancellationToken cancellationToken);

  /// <summary>Extends a lease. Returns <see langword="false"/> if it was lost (it expired and another instance took it).</summary>
  /// <param name="lease">The lease.</param>
  /// <param name="expiresAtUtc">The new expiry time.</param>
  /// <param name="cancellationToken">Cancels the operation.</param>
  Task<bool> RenewLeaseAsync(MaintenanceLease lease, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken);

  /// <summary>
  /// Records the lease's occurrence as completed and frees the lease, so no instance runs that occurrence again.
  /// Returns <see langword="false"/>, and changes nothing, if the lease was lost.
  /// </summary>
  /// <param name="lease">The lease.</param>
  /// <param name="completedAtUtc">When the task finished.</param>
  /// <param name="cancellationToken">Cancels the operation.</param>
  Task<bool> CompleteAsync(MaintenanceLease lease, DateTimeOffset completedAtUtc, CancellationToken cancellationToken);

  /// <summary>Frees a lease without completing its occurrence, if it is still held, so the occurrence can run again.</summary>
  /// <param name="lease">The lease.</param>
  /// <param name="cancellationToken">Cancels the operation.</param>
  Task ReleaseLeaseAsync(MaintenanceLease lease, CancellationToken cancellationToken);

  /// <summary>
  /// Deletes up to <see cref="SagaPurgeRequest.MaxCount"/> finished sagas, oldest <see cref="SagaRecord.CompletedAtUtc"/>
  /// first, with their steps and history, in one transaction. A saga is deleted only if its status is in
  /// <see cref="SagaPurgeRequest.Statuses"/>, it completed before <see cref="SagaPurgeRequest.CompletedBeforeUtc"/>, it
  /// holds no <see cref="SagaRecord.ActiveInstanceKey"/>, and its lease is free or expired. Its correlation ID can then
  /// be used again. Sagas that another operation has locked may be skipped rather than waited for.
  /// </summary>
  /// <param name="request">What to delete.</param>
  /// <param name="cancellationToken">Cancels the operation.</param>
  /// <returns>How many sagas were deleted.</returns>
  Task<int> PurgeFinishedSagasAsync(SagaPurgeRequest request, CancellationToken cancellationToken);
}
