namespace NativeOrchestrator;

/// <summary>One run of a maintenance task: its lease and options, and a way to keep the lease.</summary>
internal sealed class MaintenanceRun
{
  private readonly ISagaMaintenanceStore _store;
  private readonly TimeProvider _timeProvider;

  public MaintenanceRun(MaintenanceLease lease, SagaMaintenanceOptions options, ISagaMaintenanceStore store, TimeProvider timeProvider)
  {
    Lease = lease;
    Options = options;
    _store = store;
    _timeProvider = timeProvider;
  }

  public MaintenanceLease Lease { get; }

  public SagaMaintenanceOptions Options { get; }

  /// <summary>Extends the lease by <see cref="SagaMaintenanceOptions.LeaseDuration"/>. Returns whether it is still held.</summary>
  public Task<bool> RenewLeaseAsync(CancellationToken cancellationToken) =>
    _store.RenewLeaseAsync(Lease, _timeProvider.GetUtcNow() + Options.LeaseDuration, cancellationToken);
}
