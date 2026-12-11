namespace NativeOrchestrator.Tests;

/// <summary>
/// The maintenance contract (<see cref="ISagaMaintenanceStore"/>) every store that supports it must follow: the task
/// lease and the purge. Each store's test project derives from this class with its own store.
/// </summary>
public abstract class SagaMaintenanceStoreContractTests
{
  private const string TaskName = "purge";

  private static readonly DateTimeOffset Now = new(2026, 3, 1, 3, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset Cutoff = Now.AddDays(-30);
  private static readonly SagaStatus[] Finished = [SagaStatus.Completed, SagaStatus.Compensated, SagaStatus.Skipped];

  /// <summary>Creates an empty store.</summary>
  protected abstract Task<Store> CreateStoreAsync();

  [Fact]
  public async Task Only_one_instance_leases_an_occurrence_and_a_completed_one_isnt_leased_again()
  {
    var store = await CreateStoreAsync();

    var first = await store.Maintenance.TryAcquireLeaseAsync(Lease("a", Now), Token);
    Assert.Equal(MaintenanceLeaseOutcome.Acquired, first.Outcome);
    Assert.Equal(new MaintenanceLease(TaskName, Now, first.Lease!.Token, "a"), first.Lease);
    Assert.Equal(MaintenanceLeaseResult.Held, await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now), Token));

    Assert.True(await store.Maintenance.CompleteAsync(first.Lease, Now.AddMinutes(1), Token));
    Assert.Equal(MaintenanceLeaseResult.AlreadyCompleted, await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now, at: Now.AddMinutes(2)), Token));
    Assert.Equal(MaintenanceLeaseResult.AlreadyCompleted, await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now.AddDays(-1), at: Now.AddMinutes(2)), Token));

    // The next occurrence is free, and other tasks have their own lease.
    var next = await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now.AddDays(1), at: Now.AddDays(1)), Token);
    Assert.Equal(MaintenanceLeaseOutcome.Acquired, next.Outcome);
    Assert.Equal(MaintenanceLeaseOutcome.Acquired, (await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now, task: "other"), Token)).Outcome);
  }

  [Fact]
  public async Task An_expired_lease_is_taken_over_and_the_old_one_can_no_longer_renew_or_complete()
  {
    var store = await CreateStoreAsync();
    var first = (await store.Maintenance.TryAcquireLeaseAsync(Lease("a", Now, leaseFor: TimeSpan.FromMinutes(5)), Token)).Lease!;

    Assert.True(await store.Maintenance.RenewLeaseAsync(first, Now.AddMinutes(10), Token));
    Assert.Equal(MaintenanceLeaseResult.Held, await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now, at: Now.AddMinutes(9)), Token));

    var second = await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now, at: Now.AddMinutes(11)), Token);
    Assert.Equal(MaintenanceLeaseOutcome.Acquired, second.Outcome);
    Assert.NotEqual(first.Token, second.Lease!.Token);

    Assert.False(await store.Maintenance.RenewLeaseAsync(first, Now.AddMinutes(20), Token));
    Assert.False(await store.Maintenance.CompleteAsync(first, Now.AddMinutes(12), Token));
    await store.Maintenance.ReleaseLeaseAsync(first, Token);
    Assert.Equal(MaintenanceLeaseResult.Held, await store.Maintenance.TryAcquireLeaseAsync(Lease("c", Now, at: Now.AddMinutes(12)), Token));
    Assert.True(await store.Maintenance.CompleteAsync(second.Lease, Now.AddMinutes(12), Token));
  }

  [Fact]
  public async Task A_released_lease_lets_the_same_occurrence_run_again()
  {
    var store = await CreateStoreAsync();
    var first = (await store.Maintenance.TryAcquireLeaseAsync(Lease("a", Now), Token)).Lease!;

    await store.Maintenance.ReleaseLeaseAsync(first, Token);

    var again = await store.Maintenance.TryAcquireLeaseAsync(Lease("b", Now), Token);
    Assert.Equal(MaintenanceLeaseOutcome.Acquired, again.Outcome);
    Assert.Equal("b", again.Lease!.Owner);
  }

  [Fact]
  public async Task Purging_deletes_old_finished_sagas_with_their_steps_and_history_and_keeps_everything_else()
  {
    var store = await CreateStoreAsync();
    var completed = await CreateAsync(store, SagaStatus.Completed, Cutoff.AddDays(-1), correlationId: "order-1");
    var compensated = await CreateAsync(store, SagaStatus.Compensated, Cutoff.AddDays(-2));
    var skipped = await CreateAsync(store, SagaStatus.Skipped, Cutoff.AddDays(-3));
    var recent = await CreateAsync(store, SagaStatus.Completed, Cutoff.AddMinutes(1));
    var failed = await CreateAsync(store, SagaStatus.Failed, Cutoff.AddDays(-1));
    var active = await CreateAsync(store, SagaStatus.Waiting, null, createdAt: Cutoff.AddDays(-60));
    var leased = await CreateLeasedFinishedAsync(store, Cutoff.AddDays(-1));

    var purged = await store.Maintenance.PurgeFinishedSagasAsync(Purge(), Token);

    Assert.Equal(3, purged);
    foreach (var id in new[] { completed.Id, compensated.Id, skipped.Id })
    {
      Assert.Null(await store.Repository.GetAsync(id, Token));
      Assert.Empty(await store.Repository.GetHistoryAsync(id, Token));
    }

    foreach (var id in new[] { recent.Id, failed.Id, active.Id, leased.Id })
    {
      Assert.NotNull(await store.Repository.GetAsync(id, Token));
      Assert.NotEmpty(await store.Repository.GetHistoryAsync(id, Token));
    }

    Assert.Single((await store.Repository.GetAsync(recent.Id, Token))!.Steps);
    Assert.Equal(0, await store.Maintenance.PurgeFinishedSagasAsync(Purge(), Token));

    // The correlation ID of a purged saga can be used again.
    var reused = NewSaga(SagaStatus.Pending, null, Now, correlationId: "order-1");
    await store.Repository.CreateAsync(reused, Created(reused), Token);

    // Once its lease has expired, the finished saga that was leased is purged too.
    Assert.Equal(1, await store.Maintenance.PurgeFinishedSagasAsync(Purge(at: Now.AddHours(1)), Token));
    Assert.Null(await store.Repository.GetAsync(leased.Id, Token));
  }

  [Fact]
  public async Task Failed_sagas_are_purged_only_when_asked_and_never_while_they_hold_their_instance_key()
  {
    var store = await CreateStoreAsync();
    var failed = await CreateAsync(store, SagaStatus.Failed, Cutoff.AddDays(-1));
    var blocking = await CreateAsync(store, SagaStatus.Failed, Cutoff.AddDays(-1), activeInstanceKey: "client");

    Assert.Equal(0, await store.Maintenance.PurgeFinishedSagasAsync(Purge(), Token));
    Assert.Equal(1, await store.Maintenance.PurgeFinishedSagasAsync(Purge(statuses: [.. Finished, SagaStatus.Failed]), Token));

    Assert.Null(await store.Repository.GetAsync(failed.Id, Token));
    Assert.Equal("client", (await store.Repository.GetAsync(blocking.Id, Token))?.ActiveInstanceKey);
  }

  [Fact]
  public async Task Purging_deletes_at_most_the_requested_count_oldest_first()
  {
    var store = await CreateStoreAsync();
    var sagas = new List<SagaRecord>();
    for (var i = 0; i < 5; i++)
      sagas.Add(await CreateAsync(store, SagaStatus.Completed, Cutoff.AddDays(-10 + i)));

    Assert.Equal(2, await store.Maintenance.PurgeFinishedSagasAsync(Purge(maxCount: 2), Token));

    Assert.Null(await store.Repository.GetAsync(sagas[0].Id, Token));
    Assert.Null(await store.Repository.GetAsync(sagas[1].Id, Token));
    Assert.NotNull(await store.Repository.GetAsync(sagas[2].Id, Token));
    Assert.Equal(3, await store.Maintenance.PurgeFinishedSagasAsync(Purge(maxCount: 10), Token));
  }

  protected static CancellationToken Token => TestContext.Current.CancellationToken;

  private static MaintenanceLeaseRequest Lease(string owner, DateTimeOffset occurrence, DateTimeOffset? at = null, TimeSpan? leaseFor = null, string task = TaskName)
  {
    var now = at ?? occurrence;
    return new MaintenanceLeaseRequest(task, occurrence, owner, now, now + (leaseFor ?? TimeSpan.FromMinutes(5)));
  }

  private static SagaPurgeRequest Purge(int maxCount = 100, IReadOnlyList<SagaStatus>? statuses = null, DateTimeOffset? at = null) =>
    new(Cutoff, statuses ?? Finished, maxCount, at ?? Now);

  /// <summary>Stores a saga with one step and its Created history entry.</summary>
  private static async Task<SagaRecord> CreateAsync(
    Store store,
    SagaStatus status,
    DateTimeOffset? completedAt,
    string? correlationId = null,
    string? activeInstanceKey = null,
    DateTimeOffset? createdAt = null)
  {
    var saga = NewSaga(status, completedAt, createdAt ?? completedAt?.AddHours(-1) ?? Now, correlationId, activeInstanceKey);
    await store.Repository.CreateAsync(saga, Created(saga), Token);
    return saga;
  }

  /// <summary>A saga that finished long ago, but whose lease is still held (until <c>Now</c> plus 30 minutes).</summary>
  private static async Task<SagaRecord> CreateLeasedFinishedAsync(Store store, DateTimeOffset completedAt)
  {
    var created = NewSaga(SagaStatus.Pending, null, completedAt.AddHours(-1));
    await store.Repository.CreateAsync(created, Created(created), Token);
    var (saga, lease) = Assert.Single(await store.Queue.ClaimDueAsync(new SagaClaimRequest("worker", 10, Now, Now.AddMinutes(30)), Token));
    saga.Finish(SagaStatus.Completed, completedAt, failedBlocksNewStarts: true);
    await store.Queue.SaveAsync(lease, saga, [], releaseLease: false, Token);
    return saga;
  }

  private static SagaRecord NewSaga(
    SagaStatus status,
    DateTimeOffset? completedAt,
    DateTimeOffset createdAt,
    string? correlationId = null,
    string? activeInstanceKey = null)
  {
    var finished = status.IsFinished();
    return SagaRecord.Restore(
      Guid.CreateVersion7(),
      "contract",
      correlationId,
      activeInstanceKey,
      status,
      currentStepIndex: 0,
      dataJson: """{"trace":[]}""",
      createdAtUtc: createdAt,
      updatedAtUtc: completedAt ?? createdAt,
      startedAtUtc: createdAt,
      completedAtUtc: completedAt,
      // Active sagas in these tests are due only later, so the claim in CreateLeasedFinishedAsync doesn't take them.
      nextRunAtUtc: finished ? null : status == SagaStatus.Pending ? createdAt : Now.AddDays(1),
      cancellationRequested: false,
      failureKind: null,
      failureStep: null,
      error: null,
      version: 0,
      steps: [StepRecord.Restore(0, "A", StepStatus.Succeeded, 1, 0, 0, null, createdAt, completedAt, null)]);
  }

  private static SagaHistoryEntry Created(SagaRecord saga) => new(saga.Id, saga.SagaType, saga.CreatedAtUtc, SagaEventType.Created, null, null);

  /// <summary>A store under test, as its three interfaces.</summary>
  protected sealed record Store(ISagaRepository Repository, ISagaWorkQueue Queue, ISagaMaintenanceStore Maintenance);
}
