using Microsoft.Extensions.Logging;

namespace NativeOrchestrator;

/// <summary>
/// Deletes sagas that finished more than <see cref="SagaMaintenanceOptions.RetentionDays"/> ago, with their steps and
/// history, in batches of <see cref="SagaMaintenanceOptions.BatchSize"/>. Active sagas are never deleted.
/// </summary>
internal sealed class PurgeFinishedSagasTask : ISagaMaintenanceTask
{
  public const string TaskName = "purge-finished-sagas";

  private static readonly SagaStatus[] Finished = [SagaStatus.Completed, SagaStatus.Compensated, SagaStatus.Skipped];
  private static readonly SagaStatus[] FinishedOrFailed = [.. Finished, SagaStatus.Failed];

  private readonly ISagaMaintenanceStore _store;
  private readonly TimeProvider _timeProvider;
  private readonly SagaDiagnostics _diagnostics;
  private readonly ILogger<PurgeFinishedSagasTask> _logger;

  public PurgeFinishedSagasTask(
    ISagaMaintenanceStore store,
    TimeProvider timeProvider,
    SagaDiagnostics diagnostics,
    ILogger<PurgeFinishedSagasTask> logger)
  {
    _store = store;
    _timeProvider = timeProvider;
    _diagnostics = diagnostics;
    _logger = logger;
  }

  public string Name => TaskName;

  public async Task<bool> RunAsync(MaintenanceRun run, CancellationToken cancellationToken)
  {
    var options = run.Options;
    var cutoff = _timeProvider.GetUtcNow() - TimeSpan.FromDays(options.RetentionDays);
    var statuses = options.IncludeFailed ? FinishedOrFailed : Finished;
    var total = 0;

    while (true)
    {
      var request = new SagaPurgeRequest(cutoff, statuses, options.BatchSize, _timeProvider.GetUtcNow());
      var purged = await _store.PurgeFinishedSagasAsync(request, cancellationToken).ConfigureAwait(false);

      total += purged;
      _diagnostics.RecordPurged(purged);

      // A short batch means nothing older is left (or what is left is locked, and waits for the next occurrence).
      if (purged < options.BatchSize)
        break;

      if (!await run.RenewLeaseAsync(cancellationToken).ConfigureAwait(false))
      {
        SagaLog.SagasPurged(_logger, total, cutoff);
        return false;
      }

      if (options.BatchDelay > TimeSpan.Zero)
        await Task.Delay(options.BatchDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
    }

    SagaLog.SagasPurged(_logger, total, cutoff);

    return true;
  }
}
