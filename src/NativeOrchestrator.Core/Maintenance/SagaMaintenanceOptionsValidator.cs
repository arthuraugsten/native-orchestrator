using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace NativeOrchestrator;

internal sealed class SagaMaintenanceOptionsValidator : IValidateOptions<SagaMaintenanceOptions>
{
  /// <summary>Below SQL Server's lock-escalation threshold (5000 locks taken by one statement on one table).</summary>
  public const int MaxBatchSize = 4000;

  private const string Prefix = "SagaOrchestrator:Maintenance";

  private readonly TimeProvider _timeProvider;
  private readonly IServiceProviderIsService _services;
  private readonly IEnumerable<SagaScheduleRegistration> _schedules;
  private readonly IOptionsMonitor<SagaScheduleOptions> _scheduleOptions;

  public SagaMaintenanceOptionsValidator(
    TimeProvider timeProvider,
    IServiceProviderIsService services,
    IEnumerable<SagaScheduleRegistration> schedules,
    IOptionsMonitor<SagaScheduleOptions> scheduleOptions)
  {
    _timeProvider = timeProvider;
    _services = services;
    _schedules = schedules;
    _scheduleOptions = scheduleOptions;
  }

  public ValidateOptionsResult Validate(string? name, SagaMaintenanceOptions options)
  {
    var errors = new List<string>();
    var zone = SagaSchedule.FindTimeZone(options.TimeZone);

    if (!_services.IsService(typeof(ISagaMaintenanceStore)))
      errors.Add($"Maintenance needs a store that implements {nameof(ISagaMaintenanceStore)}, and the configured one doesn't. Use UseSqlServer or UseInMemoryStore, or implement it in your store.");

    if (options.RetentionDays < 1)
      errors.Add($"{Prefix}:RetentionDays must be at least 1.");

    if (zone is null)
      errors.Add($"{Prefix}:TimeZone '{options.TimeZone}' isn't a known time zone. Use an IANA (such as 'Europe/Lisbon') or Windows identifier, or 'UTC'.");

    if (!CronExpression.TryParse(options.Cron, out var cron, out var cronError))
      errors.Add($"{Prefix}:Cron is invalid: {cronError}");
    else if (zone is not null && cron!.GetNextOccurrence(_timeProvider.GetUtcNow(), zone) is null)
      errors.Add($"{Prefix}:Cron '{options.Cron}' never occurs (no occurrence in the next five years).");

    if (options.MisfireThreshold < TimeSpan.Zero)
      errors.Add($"{Prefix}:MisfireThreshold must not be negative.");

    if (options.BatchSize is < 1 or > MaxBatchSize)
      errors.Add($"{Prefix}:BatchSize must be 1 to {MaxBatchSize}.");

    if (options.BatchDelay < TimeSpan.Zero)
      errors.Add($"{Prefix}:BatchDelay must not be negative.");

    if (options.LeaseDuration <= TimeSpan.Zero)
      errors.Add($"{Prefix}:LeaseDuration must be positive.");

    if (options.RetentionDays >= 1)
    {
      // A purged occurrence (its Completed or Skipped saga) could otherwise be started again by a late instance.
      var retention = TimeSpan.FromDays(options.RetentionDays);

      foreach (var schedule in _schedules)
      {
        var threshold = _scheduleOptions.Get(schedule.Name).MisfireThreshold;
        if (threshold >= retention)
          errors.Add($"{Prefix}:RetentionDays ({options.RetentionDays}) must be longer than the MisfireThreshold of schedule '{schedule.Name}' ({threshold}), or a purged occurrence could start again. Raise RetentionDays or lower Schedules:{schedule.Name}:MisfireThreshold.");
      }
    }

    return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
  }
}
