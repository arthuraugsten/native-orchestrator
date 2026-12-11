namespace NativeOrchestrator.Data.SqlServer;

/// <summary>A row of <c>saga.MaintenanceLeases</c>: one per maintenance task, created by its first lease.</summary>
internal sealed class MaintenanceLeaseRow
{
  /// <summary>The maintenance task's name; the key.</summary>
  public string TaskName { get; set; } = "";

  /// <summary>The instance that holds the lease, if any.</summary>
  public string? Owner { get; set; }

  /// <summary>The current lease's token, if any.</summary>
  public Guid? Token { get; set; }

  /// <summary>When the current lease expires, if any.</summary>
  public DateTimeOffset? ExpiresAtUtc { get; set; }

  /// <summary>The latest occurrence that was completed.</summary>
  public DateTimeOffset? LastCompletedOccurrenceUtc { get; set; }

  /// <summary>When it was completed.</summary>
  public DateTimeOffset? LastCompletedAtUtc { get; set; }
}
