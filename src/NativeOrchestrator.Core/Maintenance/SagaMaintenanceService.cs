using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace NativeOrchestrator;

/// <summary>
/// The hosted service that runs maintenance tasks on a CRON schedule. Every instance with the worker enabled runs it,
/// but each occurrence of a task runs on one instance only: the instance that leases the task in the store
/// (<see cref="ISagaMaintenanceStore.TryAcquireLeaseAsync"/>). The store records the occurrence as completed, so an
/// instance that wakes later skips it; if the running instance stops, its lease expires and another one takes over the
/// occurrence while it is within <see cref="SagaMaintenanceOptions.MisfireThreshold"/>.
/// </summary>
internal sealed class SagaMaintenanceService : BackgroundService
{
  // Wakes at least this often, so configuration changes apply soon and a held or failed occurrence is tried again.
  private static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(1);

  private readonly IReadOnlyList<ISagaMaintenanceTask> _tasks;
  private readonly ISagaMaintenanceStore _store;
  private readonly IOptionsMonitor<SagaMaintenanceOptions> _options;
  private readonly SagaOrchestratorOptions _orchestratorOptions;
  private readonly TimeProvider _timeProvider;
  private readonly ILogger<SagaMaintenanceService> _logger;

  // Per task: the latest occurrence this instance knows is completed, so it doesn't ask the store again.
  private readonly Dictionary<string, DateTimeOffset> _completed = [with(StringComparer.Ordinal)];
  private CronExpression? _cron;

  public SagaMaintenanceService(
    IEnumerable<ISagaMaintenanceTask> tasks,
    ISagaMaintenanceStore store,
    IOptionsMonitor<SagaMaintenanceOptions> options,
    IOptions<SagaOrchestratorOptions> orchestratorOptions,
    TimeProvider timeProvider,
    ILogger<SagaMaintenanceService> logger)
  {
    _tasks = [.. tasks];
    _store = store;
    _options = options;
    _orchestratorOptions = orchestratorOptions.Value;
    _timeProvider = timeProvider;
    _logger = logger;
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (!_orchestratorOptions.WorkerEnabled)
    {
      SagaLog.MaintenanceDisabled(_logger);
      return;
    }

    SagaLog.MaintenanceStarted(_logger, _tasks.Count, _options.CurrentValue.Cron ?? "");

    try
    {
      while (!stoppingToken.IsCancellationRequested)
      {
        var wakeAt = await RunDueAsync(stoppingToken).ConfigureAwait(false);
        var delay = wakeAt - _timeProvider.GetUtcNow();

        if (delay > TimeSpan.Zero)
          await Task.Delay(delay, _timeProvider, stoppingToken).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
    {
      // Shutting down.
    }
  }

  /// <summary>Runs every task whose occurrence is due and not completed yet; returns when to check again.</summary>
  internal async Task<DateTimeOffset> RunDueAsync(CancellationToken cancellationToken)
  {
    var now = _timeProvider.GetUtcNow();
    var wakeAt = now + MaxSleep;
    var options = _options.CurrentValue;

    if (!options.Enabled)
      return wakeAt;

    var zone = SagaSchedule.FindTimeZone(options.TimeZone) ?? TimeZoneInfo.Utc;
    var cron = Parse(options.Cron!);

    if (cron.GetNextOccurrence(now, zone) is { } next && next < wakeAt)
      wakeAt = next;

    if (LatestDueOccurrence(cron, zone, now, options.MisfireThreshold) is not { } occurrence)
      return wakeAt;

    foreach (var task in _tasks)
    {
      if (_completed.TryGetValue(task.Name, out var completed) && completed >= occurrence)
        continue;

      await RunTaskAsync(task, occurrence, options, cancellationToken).ConfigureAwait(false);
    }

    return wakeAt;
  }

  private async Task RunTaskAsync(ISagaMaintenanceTask task, DateTimeOffset occurrence, SagaMaintenanceOptions options, CancellationToken cancellationToken)
  {
    var now = _timeProvider.GetUtcNow();
    var request = new MaintenanceLeaseRequest(task.Name, occurrence, _orchestratorOptions.InstanceName, now, now + options.LeaseDuration);
    MaintenanceLeaseResult result;

    try
    {
      result = await _store.TryAcquireLeaseAsync(request, cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
      // Most likely the store is unavailable: tried again at the next wake-up.
      SagaLog.MaintenanceFailed(_logger, ex, task.Name, occurrence);
      return;
    }

    if (result.Outcome == MaintenanceLeaseOutcome.AlreadyCompleted)
    {
      _completed[task.Name] = occurrence;
      return;
    }

    if (result.Lease is not { } lease)
    {
      SagaLog.MaintenanceHeld(_logger, task.Name, occurrence);
      return;
    }

    using var activity = SagaDiagnostics.StartMaintenance(task.Name, occurrence);
    bool finished;

    try
    {
      finished = await task.RunAsync(new MaintenanceRun(lease, options, _store, _timeProvider), cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      // Shutting down: free the lease, so another instance takes the occurrence over at once.
      await ReleaseAsync(lease).ConfigureAwait(false);
      throw;
    }
    catch (Exception ex)
    {
      SagaLog.MaintenanceFailed(_logger, ex, task.Name, occurrence);
      await ReleaseAsync(lease).ConfigureAwait(false);
      return;
    }

    if (!finished)
    {
      SagaLog.MaintenanceLeaseLost(_logger, task.Name, occurrence);
      return;
    }

    try
    {
      // Not cancelled by shutdown: the work is done, and recording it saves another instance from repeating it.
      if (await _store.CompleteAsync(lease, _timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false))
      {
        _completed[task.Name] = occurrence;
        SagaLog.MaintenanceCompleted(_logger, task.Name, occurrence);
      }
      else
      {
        SagaLog.MaintenanceLeaseLost(_logger, task.Name, occurrence);
      }
    }
    catch (Exception ex)
    {
      // The lease expires on its own; the task is idempotent, so running it again is harmless.
      SagaLog.MaintenanceNotCompleted(_logger, ex, task.Name, occurrence);
    }
  }

  private async Task ReleaseAsync(MaintenanceLease lease)
  {
    try
    {
      await _store.ReleaseLeaseAsync(lease, CancellationToken.None).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
      SagaLog.MaintenanceReleaseFailed(_logger, ex, lease.TaskName);
    }
  }

  /// <summary>The latest occurrence at or before <paramref name="now"/> and within the misfire threshold, if any.</summary>
  private static DateTimeOffset? LatestDueOccurrence(CronExpression cron, TimeZoneInfo zone, DateTimeOffset now, TimeSpan misfireThreshold)
  {
    DateTimeOffset? latest = null;

    for (var occurrence = cron.GetNextOccurrence(now - misfireThreshold - TimeSpan.FromTicks(1), zone); occurrence is { } at && at <= now; occurrence = cron.GetNextOccurrence(at, zone))
      latest = at;

    return latest;
  }

  private CronExpression Parse(string text)
  {
    if (_cron is not null && _cron.ToString() == text.Trim())
      return _cron;

    // Validated at startup and on configuration reload, so this doesn't throw.
    _cron = CronExpression.Parse(text);

    return _cron;
  }
}
