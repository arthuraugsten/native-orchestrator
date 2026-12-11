using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace NativeOrchestrator.Tests;

/// <summary>Maintenance against a real SQL Server: one instance per occurrence, and a purge that doesn't block workers.</summary>
public sealed class SqlServerMaintenanceTests
{
  private readonly SqlServerFixture _fixture;

  public SqlServerMaintenanceTests(SqlServerFixture fixture)
  {
    _fixture = fixture;
  }

  [Fact]
  public async Task Instances_that_run_the_same_maintenance_occurrence_at_once_purge_it_once()
  {
    var connectionString = await _fixture.CreateDatabaseAsync();
    var spy = new MaintenanceStoreSpy();
    var hosts = new List<SagaTestHost>();
    var finished = new List<Guid>();
    var due = SagaTestHost.Start.AddDays(31).AddHours(3);
    try
    {
      for (var i = 0; i < 10; i++)
      {
        hosts.Add(SagaTestHost.Create(
          new SagaShape().Step("A"),
          useStore: builder => builder.UseSqlServer(o => o.ConnectionString = connectionString),
          configureServices: spy.Install,
          configureOrchestrator: builder => builder.AddMaintenance(30)));
      }

      for (var i = 0; i < 5; i++)
        finished.Add((await hosts[0].RunUntilFinishedAsync(await hosts[0].StartAsync())).Id);

      foreach (var host in hosts)
        host.Time.SetUtcNow(due);

      await Task.WhenAll(hosts.Select(h => h.RunMaintenanceAsync()));
      await Task.WhenAll(hosts.Select(h => h.RunMaintenanceAsync()));
    }
    finally
    {
      foreach (var host in hosts)
        await host.DisposeAsync();
    }

    Assert.Equal(1, spy.Acquired);
    Assert.Equal(1, spy.Completed);
    await using var context = SqlServerFixture.CreateContext(connectionString);
    Assert.Empty(await context.Sagas.Where(s => finished.Contains(s.Id)).ToListAsync(TestContext.Current.CancellationToken));
    var lease = await context.MaintenanceLeases.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
    Assert.Equal(due, lease.LastCompletedOccurrenceUtc);
    Assert.Null(lease.Token);
  }

  [Fact]
  public async Task Purging_while_workers_save_sagas_never_deadlocks_and_keeps_every_active_saga()
  {
    const int FinishedCount = 400;
    const int ActiveCount = 60;
    var token = TestContext.Current.CancellationToken;
    var connectionString = await _fixture.CreateDatabaseAsync();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSagaOrchestrator().UseSqlServer(o => o.ConnectionString = connectionString);
    await using var provider = services.BuildServiceProvider();
    var queue = provider.GetRequiredService<ISagaWorkQueue>();
    var maintenance = provider.GetRequiredService<ISagaMaintenanceStore>();
    var now = DateTimeOffset.UtcNow;

    // Enough history that a batch deletes it in several chunks.
    await using (var seed = SqlServerFixture.CreateContext(connectionString))
    {
      for (var i = 0; i < FinishedCount + ActiveCount; i++)
      {
        var active = i >= FinishedCount;
        var saga = NewSaga(active ? SagaStatus.Pending : SagaStatus.Completed, now.AddDays(-60), active ? null : now.AddDays(-40).AddSeconds(i));
        seed.Sagas.Add(saga);
        for (var h = 0; h < 12; h++)
          seed.History.Add(new SagaHistoryEntry(saga.Id, saga.SagaType, saga.CreatedAtUtc, SagaEventType.StepSucceeded, "A", null));
      }

      await seed.SaveChangesAsync(token);
    }

    var saves = 0;
    var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(
      async () =>
      {
        for (var round = 0; round < 25; round++)
        {
          var claimed = await queue.ClaimDueAsync(new SagaClaimRequest($"worker-{worker}", 5, now, now.AddMinutes(5)), token);
          foreach (var (saga, lease) in claimed)
          {
            saga.Start(now);
            saga.WaitUntil(now);
            await queue.SaveAsync(lease, saga, [new SagaHistoryEntry(saga.Id, saga.SagaType, now, SagaEventType.StepWaiting, "A", null)], releaseLease: true, token);
            Interlocked.Increment(ref saves);
          }
        }
      },
      token));
    var purge = Task.Run(
      async () =>
      {
        var total = 0;
        int purged;
        do
        {
          purged = await maintenance.PurgeFinishedSagasAsync(new SagaPurgeRequest(now.AddDays(-30), [SagaStatus.Completed], 50, now), token);
          total += purged;
        }
        while (purged > 0);

        return total;
      },
      token);

    await Task.WhenAll([.. workers, purge]);

    Assert.Equal(FinishedCount, await purge);
    Assert.True(saves > 0);
    await using var context = SqlServerFixture.CreateContext(connectionString);
    Assert.Equal(ActiveCount, await context.Sagas.CountAsync(token));
    Assert.Equal(ActiveCount * 12 + saves, await context.History.CountAsync(token));
    Assert.Equal(ActiveCount * 3, await context.Steps.CountAsync(token));
  }

  private static SagaRecord NewSaga(SagaStatus status, DateTimeOffset createdAt, DateTimeOffset? completedAt) =>
    SagaRecord.Restore(
      Guid.CreateVersion7(),
      "busy",
      correlationId: null,
      activeInstanceKey: null,
      status,
      currentStepIndex: 0,
      dataJson: "{}",
      createdAtUtc: createdAt,
      updatedAtUtc: completedAt ?? createdAt,
      startedAtUtc: createdAt,
      completedAtUtc: completedAt,
      nextRunAtUtc: completedAt is null ? createdAt : null,
      cancellationRequested: false,
      failureKind: null,
      failureStep: null,
      error: null,
      version: 0,
      steps: [.. Enumerable.Range(0, 3).Select(i => StepRecord.Restore(i, $"S{i}", StepStatus.Succeeded, 1, 0, 0, null, createdAt, completedAt, null))]);
}
