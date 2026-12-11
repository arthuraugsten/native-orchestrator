namespace NativeOrchestrator;

/// <summary>The result of <see cref="ISagaMaintenanceStore.TryAcquireLeaseAsync"/>.</summary>
/// <param name="Outcome">Whether the lease was acquired, and if not, why.</param>
/// <param name="Lease">The lease, when <paramref name="Outcome"/> is <see cref="MaintenanceLeaseOutcome.Acquired"/>.</param>
public sealed record MaintenanceLeaseResult(MaintenanceLeaseOutcome Outcome, MaintenanceLease? Lease)
{
  /// <summary>Another instance holds the lease.</summary>
  public static MaintenanceLeaseResult Held { get; } = new(MaintenanceLeaseOutcome.Held, null);

  /// <summary>The occurrence was already completed.</summary>
  public static MaintenanceLeaseResult AlreadyCompleted { get; } = new(MaintenanceLeaseOutcome.AlreadyCompleted, null);

  /// <summary>The lease was acquired.</summary>
  /// <param name="lease">The lease.</param>
  public static MaintenanceLeaseResult Acquired(MaintenanceLease lease)
  {
    ArgumentNullException.ThrowIfNull(lease);

    return new(MaintenanceLeaseOutcome.Acquired, lease);
  }
}
