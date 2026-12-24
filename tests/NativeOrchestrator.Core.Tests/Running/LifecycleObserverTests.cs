using Microsoft.Extensions.DependencyInjection;

namespace NativeOrchestrator.Tests;

public sealed class LifecycleObserverTests
{
  private static CancellationToken Token => TestContext.Current.CancellationToken;

  [Fact]
  public async Task Each_observer_receives_every_entry_the_engine_saved_once_and_in_order()
  {
    var observed = new ObservedEntries();
    await using var host = CreateHost(new SagaShape().Step("A").PollingStep("B"), observed, builder => builder.AddObserver<RecordingObserver>());
    host.Script.Check["B"] = context => context.CheckCount >= 1 ? PollResult.Succeeded() : PollResult.Pending();
    var id = await host.StartAsync();

    var saga = await host.RunUntilFinishedAsync(id);

    Assert.Equal(SagaStatus.Completed, saga.Status);
    Assert.Equal(await SavedByTheEngineAsync(host, id), observed.Entries);
  }

  [Fact]
  public async Task A_failing_observer_doesnt_affect_the_saga_or_the_other_observers()
  {
    var observed = new ObservedEntries();
    await using var host = CreateHost(
      new SagaShape().Step("A").Step("B"),
      observed,
      builder => builder.AddObserver<ThrowingObserver>().AddObserver<RecordingObserver>());
    var id = await host.StartAsync();

    var saga = await host.RunUntilFinishedAsync(id);

    Assert.Equal(SagaStatus.Completed, saga.Status);
    var saved = await SavedByTheEngineAsync(host, id);
    Assert.Equal(saved, observed.Entries);
    // The throwing observer was called for every entry too.
    Assert.Equal(saved.Count, observed.Throws);
  }

  [Fact]
  public async Task Entries_of_a_run_whose_save_is_rejected_are_never_published()
  {
    var observed = new ObservedEntries();
    await using var host = CreateHost(new SagaShape().Step("A").Step("B"), observed, builder => builder.AddObserver<RecordingObserver>());
    host.Script.Execute["B"] = context =>
    {
      // A cancellation while B runs: the run's save is rejected, so B's success is never stored.
      host.Client.CancelAsync(context.SagaId).GetAwaiter().GetResult();
      return StepResult.Success();
    };
    var id = await host.StartAsync();

    var saga = await host.RunUntilFinishedAsync(id);

    Assert.Equal(SagaStatus.Compensated, saga.Status);
    Assert.Equal(await SavedByTheEngineAsync(host, id), observed.Entries);
    Assert.DoesNotContain(observed.Entries, e => e.EventType == SagaEventType.StepSucceeded && e.StepName == "B");
  }

  private static SagaTestHost CreateHost(SagaShape shape, ObservedEntries observed, Action<SagaOrchestratorBuilder> addObservers) =>
    SagaTestHost.Create(shape, configureServices: services => services.AddSingleton(observed), configureOrchestrator: addObservers);

  /// <summary>The saga's history without <see cref="SagaEventType.Created"/>, which the client saves when it starts the saga.</summary>
  private static async Task<List<SagaHistoryEntry>> SavedByTheEngineAsync(SagaTestHost host, Guid id) =>
    [.. (await host.Client.GetHistoryAsync(id, Token)).Where(e => e.EventType != SagaEventType.Created)];

  private sealed class ObservedEntries
  {
    public List<SagaHistoryEntry> Entries { get; } = [];

    public int Throws { get; set; }
  }

  private sealed class RecordingObserver : ISagaLifecycleObserver
  {
    private readonly ObservedEntries _observed;

    public RecordingObserver(ObservedEntries observed)
    {
      _observed = observed;
    }

    public ValueTask OnEventAsync(SagaHistoryEntry entry, CancellationToken cancellationToken)
    {
      _observed.Entries.Add(entry);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class ThrowingObserver : ISagaLifecycleObserver
  {
    private readonly ObservedEntries _observed;

    public ThrowingObserver(ObservedEntries observed)
    {
      _observed = observed;
    }

    public ValueTask OnEventAsync(SagaHistoryEntry entry, CancellationToken cancellationToken)
    {
      _observed.Throws++;
      throw new InvalidOperationException("The event bus is down.");
    }
  }
}
