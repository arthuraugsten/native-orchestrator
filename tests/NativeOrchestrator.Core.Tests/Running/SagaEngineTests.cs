using Microsoft.Extensions.DependencyInjection;

namespace NativeOrchestrator.Tests;

public sealed class SagaEngineTests
{
  private const string HangingSagaType = "hanging";

  private static CancellationToken Token => TestContext.Current.CancellationToken;

  [Fact]
  public async Task A_step_that_hangs_past_its_execution_timeout_is_cancelled_and_retried()
  {
    var gate = new Gate();
    await using var host = CreateHost(gate, saga => saga.ExecutionTimeout = TimeSpan.FromSeconds(30));
    var id = await StartHangingAsync(host);

    var run = host.RunDueAsync();
    await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
    host.Time.Advance(TimeSpan.FromSeconds(30));
    await run.WaitAsync(TimeSpan.FromSeconds(10), Token);

    var waiting = await host.Client.GetAsync(id, Token);
    Assert.True(gate.Cancelled);
    Assert.Equal(SagaStatus.Waiting, waiting?.Status);
    var step = Assert.Single(waiting!.Steps);
    Assert.Equal(StepStatus.InProgress, step.Status);
    Assert.Equal(1, step.Attempt);
    Assert.Contains("execution timeout of 00:00:30", step.Error, StringComparison.Ordinal);
    // Retried after the backoff, counted from when the timeout fired.
    Assert.Equal(SagaTestHost.Start + TimeSpan.FromSeconds(40), waiting.NextRunAtUtc);
    Assert.Contains(await host.Client.GetHistoryAsync(id, Token), h => h.EventType == SagaEventType.StepRetryScheduled);

    gate.Hang = false;
    var saga = await host.RunUntilFinishedAsync(id);

    Assert.Equal(SagaStatus.Completed, saga.Status);
    Assert.Equal([1, 2], gate.Attempts);
  }

  [Fact]
  public async Task A_run_whose_lease_is_lost_cancels_its_step_saves_nothing_and_leaves_the_lease_to_the_new_owner()
  {
    var gate = new Gate();
    await using var host = CreateHost(gate);
    var id = await StartHangingAsync(host);

    var run = host.RunDueAsync();
    await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
    // Another instance claims the saga, as if this run's lease had expired.
    var now = host.Time.GetUtcNow();
    var stolen = Assert.Single(await host.Queue.ClaimDueAsync(new SagaClaimRequest("other", 1, now + TimeSpan.FromMinutes(10), now + TimeSpan.FromMinutes(20)), Token));
    // The next renewal fails, so the lease keeper cancels the run.
    host.Time.Advance(TimeSpan.FromMinutes(1));
    await run.WaitAsync(TimeSpan.FromSeconds(10), Token);

    Assert.True(gate.Cancelled);
    var saga = await host.Client.GetAsync(id, Token);
    Assert.Equal(SagaStatus.Pending, saga?.Status);
    Assert.Empty(saga!.Steps);
    Assert.Null(saga.StartedAtUtc);
    Assert.Equal([SagaEventType.Created], (await host.Client.GetHistoryAsync(id, Token)).Select(h => h.EventType));
    // The run didn't release the new owner's lease.
    Assert.True(await host.Queue.RenewLeaseAsync(stolen.Lease, now + TimeSpan.FromMinutes(30), Token));
  }

  [Fact]
  public async Task A_saga_of_an_unknown_type_is_put_off_by_the_retry_delay_and_not_failed()
  {
    await using var host = SagaTestHost.Create(
      new SagaShape().Step("A"),
      configuration: new Dictionary<string, string?> { ["UnknownSagaTypeRetryDelay"] = "00:03:00" });
    var now = host.Time.GetUtcNow();
    var retired = SagaRecord.Create(Guid.CreateVersion7(), "retired", null, null, "{}", now);
    await host.Services.GetRequiredService<ISagaRepository>()
      .CreateAsync(retired, new SagaHistoryEntry(retired.Id, retired.SagaType, now, SagaEventType.Created, null, null), Token);

    Assert.Equal(1, await host.RunDueAsync());

    var saga = await host.Client.GetAsync(retired.Id, Token);
    Assert.Equal(SagaStatus.Pending, saga?.Status);
    Assert.Equal(now + TimeSpan.FromMinutes(3), saga?.NextRunAtUtc);
    Assert.Null(saga?.Failure);
    Assert.Equal([SagaEventType.Created], (await host.Client.GetHistoryAsync(retired.Id, Token)).Select(h => h.EventType));

    // Not due before the delay; then claimable again, because the lease was released.
    Assert.Equal(0, await host.RunDueAsync());
    host.Time.Advance(TimeSpan.FromMinutes(3));
    Assert.Equal(1, await host.RunDueAsync());
  }

  private static SagaTestHost CreateHost(Gate gate, Action<SagaOptions>? configure = null) =>
    SagaTestHost.Create(
      new SagaShape().Step("Unused"),
      configureServices: services => services.AddSingleton(gate),
      configureOrchestrator: builder => builder.AddSaga<HangingSaga, TestData>(HangingSagaType, options =>
      {
        options.Retry = new RetryOptions { InitialDelay = TimeSpan.FromSeconds(10), Multiplier = 2, MaxAttempts = 3, UseJitter = false };
        configure?.Invoke(options);
      }));

  private static async Task<Guid> StartHangingAsync(SagaTestHost host)
  {
    var started = await host.Client.StartAsync(HangingSagaType, new TestData(), cancellationToken: Token);
    return started.SagaId;
  }

  /// <summary>Controls <see cref="HangStep"/>: whether it hangs until cancelled, and what happened.</summary>
  private sealed class Gate
  {
    public bool Hang { get; set; } = true;

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Cancelled { get; set; }

    public List<int> Attempts { get; } = [];
  }

  private sealed class HangingSaga : Saga<TestData>
  {
    protected override void Configure(ISagaBuilder<TestData> saga) => saga.Step<HangStep>();
  }

  private sealed class HangStep : SagaStep<TestData>
  {
    private readonly Gate _gate;

    public HangStep(Gate gate)
    {
      _gate = gate;
    }

    public override async Task<StepResult> ExecuteAsync(StepContext<TestData> context, CancellationToken cancellationToken)
    {
      _gate.Attempts.Add(context.Attempt);
      if (!_gate.Hang)
        return StepResult.Success();

      _gate.Entered.TrySetResult();
      try
      {
        await Task.Delay(Timeout.Infinite, cancellationToken);
      }
      catch (OperationCanceledException)
      {
        _gate.Cancelled = true;
        throw;
      }

      return StepResult.Success();
    }
  }
}
