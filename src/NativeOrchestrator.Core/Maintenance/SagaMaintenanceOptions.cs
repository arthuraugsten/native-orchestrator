namespace NativeOrchestrator;

/// <summary>
/// Options for maintenance, added with <see cref="SagaOrchestratorBuilder.AddMaintenance"/>: when it runs and what the
/// purge of finished sagas deletes. Set in code, then overridden by the <c>Maintenance</c> section when the
/// orchestrator is added with a configuration section. Read at every occurrence, so configuration changes apply
/// without a restart.
/// </summary>
public sealed class SagaMaintenanceOptions
{
  /// <summary>The default schedule: every day at 03:00 (in <see cref="TimeZone"/>).</summary>
  public const string DefaultCron = "0 3 * * *";

  /// <summary>
  /// How many days a finished saga is kept, counted from when it finished (<see cref="SagaRecord.CompletedAtUtc"/>),
  /// not from when it started. At least 1.
  /// </summary>
  public int RetentionDays { get; set; }

  /// <summary>
  /// When maintenance runs: a CRON expression with five fields (<c>minute hour day-of-month month day-of-week</c>), or
  /// six with seconds first, or a macro such as <c>@daily</c>. Defaults to <see cref="DefaultCron"/>.
  /// </summary>
  public string? Cron { get; set; } = DefaultCron;

  /// <summary>
  /// The time zone the expression is read in: a system time-zone identifier (IANA, such as <c>Europe/Lisbon</c>, or
  /// Windows). Defaults to <c>UTC</c>.
  /// </summary>
  public string TimeZone { get; set; } = "UTC";

  /// <summary>Whether maintenance runs. Turn it off to pause it without a deployment. Defaults to <see langword="true"/>.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// Whether the purge also deletes <see cref="SagaStatus.Failed"/> sagas, which needed manual action. A failed saga
  /// that still holds its single-instance key (<see cref="SagaOptions.FailedBlocksNewStarts"/>) is never deleted.
  /// Defaults to <see langword="false"/>.
  /// </summary>
  public bool IncludeFailed { get; set; }

  /// <summary>
  /// How late an occurrence may still run, for example after every instance was down when it was due. Only the latest
  /// missed occurrence runs. Defaults to 1 hour.
  /// </summary>
  public TimeSpan MisfireThreshold { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// The most sagas deleted in one transaction. Small batches keep locks short and below SQL Server's lock-escalation
  /// threshold, so workers aren't blocked. 1 to 4000; defaults to 500.
  /// </summary>
  public int BatchSize { get; set; } = 500;

  /// <summary>The pause between batches, which lets other work through. Defaults to 100 milliseconds.</summary>
  public TimeSpan BatchDelay { get; set; } = TimeSpan.FromMilliseconds(100);

  /// <summary>
  /// How long the instance running maintenance holds its lease; it is renewed after every batch. If the instance stops,
  /// another one takes over the occurrence after this. Defaults to 5 minutes.
  /// </summary>
  public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);
}
