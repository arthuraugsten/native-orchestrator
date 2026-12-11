namespace NativeOrchestrator;

/// <summary>A lease on a maintenance task for one occurrence: while it holds, no other instance runs the task.</summary>
/// <param name="TaskName">The maintenance task.</param>
/// <param name="OccurrenceUtc">The occurrence the lease is for.</param>
/// <param name="Token">A value unique to this lease. A store renews or completes it only while the task still has this token.</param>
/// <param name="Owner">The instance that holds the lease.</param>
public sealed record MaintenanceLease(string TaskName, DateTimeOffset OccurrenceUtc, Guid Token, string Owner);
