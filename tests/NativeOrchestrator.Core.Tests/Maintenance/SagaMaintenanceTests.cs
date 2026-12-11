using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace NativeOrchestrator.Tests;

public sealed class SagaMaintenanceTests
{
  private const int Retention = 30;

  // The first maintenance occurrence after the sagas finished at SagaTestHost.Start is past the retention.
  private static readonly DateTimeOffset Due = SagaTestHost.Start.AddDays(Retention + 1).AddHours(3);

  [Fact]
  public async Task Sagas_that_finished_longer_ago_than_the_retention_are_purged_at_the_scheduled_time()
  {
    await using var host = Create();
    var old = await FinishAsync(host);
    var active = await host.StartAsync(new TestData { Trace = ["wait"] });
    await host.RunDueAsync();
    host.Time.SetUtcNow(Due.AddDays(-Retention).AddMinutes(1));
    var recent = await FinishAsync(host);

    host.Time.SetUtcNow(Due.AddMinutes(-1));
    Assert.Equal(Due, await host.RunMaintenanceAsync());
    Assert.NotNull(await host.Client.GetAsync(old, Token));

    host.Time.SetUtcNow(Due);
    await host.RunMaintenanceAsync();

    Assert.Null(await host.Client.GetAsync(old, Token));
    Assert.Empty(await host.Client.GetHistoryAsync(old, Token));
    Assert.Equal(SagaStatus.Completed, (await host.Client.GetAsync(recent, Token))?.Status);
    Assert.Equal(SagaStatus.Waiting, (await host.Client.GetAsync(active, Token))?.Status);
  }

  [Fact]
  public async Task Instances_that_share_a_store_run_each_occurrence_once()
  {
    var store = new InMemorySagaStore();
    var spy = new MaintenanceStoreSpy();
    await using var first = Create(store: store, spy: spy);
    await using var second = Create(store: store, spy: spy);
    await FinishAsync(first);
    first.Time.SetUtcNow(Due);
    second.Time.SetUtcNow(Due);

    await first.RunMaintenanceAsync();
    await second.RunMaintenanceAsync();
    second.Time.SetUtcNow(Due.AddMinutes(30));
    await second.RunMaintenanceAsync();

    Assert.Equal(1, spy.Acquired);
    Assert.Equal(1, spy.Purges);
    Assert.Equal(1, spy.Completed);

    // The next day's occurrence runs again, on whichever instance gets there first.
    second.Time.SetUtcNow(Due.AddDays(1));
    first.Time.SetUtcNow(Due.AddDays(1));
    await second.RunMaintenanceAsync();
    await first.RunMaintenanceAsync();

    Assert.Equal(2, spy.Acquired);
    Assert.Equal(2, spy.Completed);
  }

  [Fact]
  public async Task An_occurrence_leased_by_an_instance_that_stopped_is_taken_over_once_the_lease_expires()
  {
    var store = new InMemorySagaStore();
    await using var host = Create(store: store);
    var old = await FinishAsync(host);
    host.Time.SetUtcNow(Due);
    var crashed = await store.TryAcquireLeaseAsync(new MaintenanceLeaseRequest(PurgeFinishedSagasTask.TaskName, Due, "crashed", Due, Due.AddMinutes(5)), Token);
    Assert.Equal(MaintenanceLeaseOutcome.Acquired, crashed.Outcome);

    await host.RunMaintenanceAsync();
    Assert.NotNull(await host.Client.GetAsync(old, Token));

    host.Time.SetUtcNow(Due.AddMinutes(6));
    await host.RunMaintenanceAsync();
    Assert.Null(await host.Client.GetAsync(old, Token));
  }

  [Fact]
  public async Task A_failed_purge_frees_the_lease_and_is_tried_again_at_the_next_check()
  {
    var spy = new MaintenanceStoreSpy { FailPurges = true };
    await using var host = Create(spy: spy);
    var old = await FinishAsync(host);
    host.Time.SetUtcNow(Due);

    Assert.Equal(Due.AddMinutes(1), await host.RunMaintenanceAsync());
    Assert.NotNull(await host.Client.GetAsync(old, Token));
    Assert.Equal(0, spy.Completed);

    spy.FailPurges = false;
    host.Time.SetUtcNow(Due.AddMinutes(1));
    await host.RunMaintenanceAsync();

    Assert.Null(await host.Client.GetAsync(old, Token));
    Assert.Equal(2, spy.Acquired);
    Assert.Equal(1, spy.Completed);
  }

  [Fact]
  public async Task Every_batch_is_purged_and_the_lease_is_renewed_between_them()
  {
    var spy = new MaintenanceStoreSpy();
    await using var host = Create(o => { o.BatchSize = 2; o.BatchDelay = TimeSpan.Zero; }, spy: spy);
    var sagas = new List<Guid>();
    for (var i = 0; i < 5; i++)
      sagas.Add(await FinishAsync(host));
    host.Time.SetUtcNow(Due);

    await host.RunMaintenanceAsync();

    Assert.Equal(3, spy.Purges);
    foreach (var id in sagas)
      Assert.Null(await host.Client.GetAsync(id, Token));
  }

  [Fact]
  public async Task A_lost_lease_stops_the_purge_and_another_run_finishes_the_occurrence()
  {
    var spy = new MaintenanceStoreSpy { LoseLeases = true };
    await using var host = Create(o => { o.BatchSize = 1; o.BatchDelay = TimeSpan.Zero; }, spy: spy);
    var sagas = new List<Guid>();
    for (var i = 0; i < 3; i++)
      sagas.Add(await FinishAsync(host));
    host.Time.SetUtcNow(Due);

    await host.RunMaintenanceAsync();
    Assert.Equal(1, spy.Purges);
    Assert.Equal(0, spy.Completed);

    // The lease is held until it expires; then the occurrence runs again.
    spy.LoseLeases = false;
    host.Time.SetUtcNow(Due.AddMinutes(1));
    await host.RunMaintenanceAsync();
    Assert.Equal(1, spy.Purges);
    host.Time.SetUtcNow(Due.AddMinutes(6));
    await host.RunMaintenanceAsync();

    Assert.Equal(1, spy.Completed);
    foreach (var id in sagas)
      Assert.Null(await host.Client.GetAsync(id, Token));
  }

  [Fact]
  public async Task After_downtime_a_missed_occurrence_runs_only_within_the_misfire_threshold()
  {
    var spy = new MaintenanceStoreSpy();
    await using var late = Create(o => o.MisfireThreshold = TimeSpan.FromMinutes(10), spy: spy);
    late.Time.SetUtcNow(Due.AddMinutes(20));
    await late.RunMaintenanceAsync();
    Assert.Equal(0, spy.Acquired);

    await using var host = Create();
    var old = await FinishAsync(host);
    host.Time.SetUtcNow(Due.AddMinutes(50));
    await host.RunMaintenanceAsync();
    Assert.Null(await host.Client.GetAsync(old, Token));
  }

  [Fact]
  public async Task Disabled_maintenance_purges_nothing()
  {
    var spy = new MaintenanceStoreSpy();
    await using var host = Create(configuration: new() { ["Maintenance:Enabled"] = "false" }, spy: spy);
    host.Time.SetUtcNow(Due);

    await host.RunMaintenanceAsync();

    Assert.Equal(0, spy.Acquired);
  }

  [Fact]
  public async Task Maintenance_doesnt_run_on_an_instance_without_the_worker()
  {
    var spy = new MaintenanceStoreSpy();
    await using var host = Create(configuration: new() { ["WorkerEnabled"] = "false" }, spy: spy);
    host.Time.SetUtcNow(Due);
    var service = host.Services.GetServices<IHostedService>().OfType<SagaMaintenanceService>().Single();

    await service.StartAsync(Token);

    // ExecuteAsync runs in the background; without the worker, it returns at once.
    await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token);
    await service.StopAsync(Token);
    Assert.Equal(0, spy.Acquired);
  }

  [Theory]
  [InlineData(false, new[] { SagaStatus.Completed, SagaStatus.Compensated, SagaStatus.Skipped })]
  [InlineData(true, new[] { SagaStatus.Completed, SagaStatus.Compensated, SagaStatus.Skipped, SagaStatus.Failed })]
  public async Task The_purge_takes_failed_sagas_only_when_IncludeFailed_is_on(bool includeFailed, SagaStatus[] statuses)
  {
    var spy = new MaintenanceStoreSpy();
    await using var host = Create(o => o.IncludeFailed = includeFailed, spy: spy);
    host.Time.SetUtcNow(Due);

    await host.RunMaintenanceAsync();

    var request = Assert.Single(spy.PurgeRequests);
    Assert.Equal(statuses, request.Statuses);
    Assert.Equal(Due.AddDays(-Retention), request.CompletedBeforeUtc);
    Assert.Equal(500, request.MaxCount);
  }

  [Fact]
  public async Task Configuration_overrides_the_options_set_in_code()
  {
    await using var host = Create(
      o => o.BatchSize = 100,
      configuration: new() { ["Maintenance:RetentionDays"] = "7", ["Maintenance:Cron"] = "0 4 * * SUN", ["Maintenance:BatchSize"] = "50" });

    var options = host.Services.GetRequiredService<IOptions<SagaMaintenanceOptions>>().Value;

    Assert.Equal(7, options.RetentionDays);
    Assert.Equal("0 4 * * SUN", options.Cron);
    Assert.Equal(50, options.BatchSize);
    Assert.False(options.IncludeFailed);
    Assert.Equal(TimeSpan.FromMinutes(5), options.LeaseDuration);
  }

  [Theory]
  [InlineData("RetentionDays", "0", "SagaOrchestrator:Maintenance:RetentionDays must be at least 1")]
  [InlineData("Cron", "61 * * * *", "SagaOrchestrator:Maintenance:Cron is invalid")]
  [InlineData("Cron", "0 0 30 2 *", "never occurs")]
  [InlineData("TimeZone", "Mars/Olympus", "SagaOrchestrator:Maintenance:TimeZone 'Mars/Olympus' isn't a known time zone")]
  [InlineData("MisfireThreshold", "-00:01:00", "SagaOrchestrator:Maintenance:MisfireThreshold must not be negative")]
  [InlineData("BatchSize", "0", "SagaOrchestrator:Maintenance:BatchSize must be 1 to 4000")]
  [InlineData("BatchSize", "4001", "SagaOrchestrator:Maintenance:BatchSize must be 1 to 4000")]
  [InlineData("BatchDelay", "-00:00:01", "SagaOrchestrator:Maintenance:BatchDelay must not be negative")]
  [InlineData("LeaseDuration", "00:00:00", "SagaOrchestrator:Maintenance:LeaseDuration must be positive")]
  public async Task Invalid_maintenance_options_fail_validation(string key, string value, string message)
  {
    await using var host = Create(configuration: new() { [$"Maintenance:{key}"] = value });

    AssertInvalid(host, message);
  }

  [Fact]
  public async Task A_retention_not_longer_than_a_schedules_misfire_threshold_fails_validation()
  {
    await using var host = SagaTestHost.Create(
      new SagaShape().Step("A"),
      configureOrchestrator: b => b
        .AddSchedule("weekly", SagaTestHost.SagaType, "@weekly", _ => new TestData(), o => o.MisfireThreshold = TimeSpan.FromDays(2))
        .AddMaintenance(retentionDays: 2));

    AssertInvalid(host, "RetentionDays (2) must be longer than the MisfireThreshold of schedule 'weekly' (2.00:00:00)");
  }

  [Fact]
  public async Task A_store_without_maintenance_support_fails_validation()
  {
    await using var host = Create(services: s => s.RemoveAll<ISagaMaintenanceStore>());

    AssertInvalid(host, "Maintenance needs a store that implements ISagaMaintenanceStore");
  }

  [Fact]
  public void Maintenance_is_added_once_with_a_retention_of_at_least_one_day()
  {
    var builder = new ServiceCollection().AddSagaOrchestrator();

    Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddMaintenance(0));
    builder.AddMaintenance(30);
    Assert.Throws<InvalidOperationException>(() => builder.AddMaintenance(7));
  }

  private static CancellationToken Token => TestContext.Current.CancellationToken;

  /// <summary>
  /// A host with maintenance (30 days, every day at 03:00) and a polling saga that finishes at its first check, unless
  /// its data's trace holds "wait".
  /// </summary>
  private static SagaTestHost Create(
    Action<SagaMaintenanceOptions>? configure = null,
    Dictionary<string, string?>? configuration = null,
    InMemorySagaStore? store = null,
    MaintenanceStoreSpy? spy = null,
    Action<IServiceCollection>? services = null)
  {
    var host = SagaTestHost.Create(
      new SagaShape().PollingStep("A"),
      // Long enough that a waiting saga stays active across the retention.
      configureSaga: o =>
      {
        o.MaxDuration = TimeSpan.FromDays(90);
        o.StepTimeout = TimeSpan.FromDays(90);
      },
      configuration: configuration,
      useStore: store is null ? null : b =>
      {
        b.Services.AddSingleton(store);
        b.UseInMemoryStore();
      },
      configureServices: s =>
      {
        spy?.Install(s);
        services?.Invoke(s);
      },
      configureOrchestrator: b => b.AddMaintenance(Retention, configure: configure));
    host.Script.Check["A"] = context => context.Data.Trace.Contains("wait") ? PollResult.Pending() : PollResult.Succeeded();
    return host;
  }

  /// <summary>Starts a saga and runs it until it finishes, at the current time.</summary>
  private static async Task<Guid> FinishAsync(SagaTestHost host)
  {
    var id = await host.StartAsync();
    var saga = await host.RunUntilFinishedAsync(id);
    Assert.Equal(SagaStatus.Completed, saga.Status);
    return id;
  }

  private static void AssertInvalid(SagaTestHost host, string message)
  {
    var error = Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<SagaMaintenanceOptions>>().Value);
    Assert.Contains(error.Failures, f => f.Contains(message, StringComparison.Ordinal));
  }
}
