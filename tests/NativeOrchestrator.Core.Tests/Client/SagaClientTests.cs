using System.Text.Json;

namespace NativeOrchestrator.Tests;

public sealed class SagaClientTests
{
  [Fact]
  public async Task Starting_twice_with_the_same_correlation_id_returns_the_existing_saga()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A"));

    var first = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), "order-42", TestContext.Current.CancellationToken);
    var second = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), "order-42", TestContext.Current.CancellationToken);

    Assert.True(first.Created);
    Assert.False(second.Created);
    Assert.Equal(SagaStartOutcome.Duplicate, second.Outcome);
    Assert.Equal(first.SagaId, second.SagaId);
  }

  [Fact]
  public async Task A_single_instance_saga_cannot_start_while_one_is_active_and_can_once_it_finishes()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A").PollingStep("B"), options => options.SingleInstance = true);

    var first = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    await host.RunUntilWaitingAsync(first.SagaId);
    var whileWaiting = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), "another-caller", TestContext.Current.CancellationToken);

    Assert.Equal(SagaStartOutcome.Created, first.Outcome);
    Assert.Equal(SagaStartOutcome.AlreadyRunning, whileWaiting.Outcome);
    Assert.False(whileWaiting.Created);
    Assert.Equal(first.SagaId, whileWaiting.SagaId);

    host.Script.Check["B"] = _ => PollResult.Succeeded();
    var finished = await host.RunUntilFinishedAsync(first.SagaId);
    Assert.Equal(SagaStatus.Completed, finished.Status);

    var next = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    Assert.Equal(SagaStartOutcome.Created, next.Outcome);
    Assert.NotEqual(first.SagaId, next.SagaId);
  }

  [Fact]
  public async Task A_single_instance_saga_is_released_when_it_compensates()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A").Step("B"), options => options.SingleInstance = true);
    host.Script.Execute["B"] = _ => StepResult.Failure("No.");

    var first = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    Assert.Equal(SagaStatus.Compensated, (await host.RunUntilFinishedAsync(first.SagaId)).Status);

    Assert.Equal(SagaStartOutcome.Created, (await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken)).Outcome);
  }

  [Fact]
  public async Task A_failed_single_instance_saga_keeps_blocking_new_starts()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A").Step("B"), options => options.SingleInstance = true);
    host.Script.Execute["B"] = _ => StepResult.Failure("No.");
    host.Script.Compensate["A"] = _ => throw new TimeoutException("undo service down");

    var first = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    Assert.Equal(SagaStatus.Failed, (await host.RunUntilFinishedAsync(first.SagaId)).Status);

    var next = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    Assert.Equal(SagaStartOutcome.AlreadyRunning, next.Outcome);
    Assert.Equal(first.SagaId, next.SagaId);
  }

  [Theory]
  [InlineData("code")]
  [InlineData("configuration")]
  public async Task A_failed_single_instance_saga_releases_new_starts_when_failed_blocking_is_turned_off(string where)
  {
    await using var host = SagaTestHost.Create(
      new SagaShape().Step("A").Step("B"),
      options =>
      {
        options.SingleInstance = true;
        options.FailedBlocksNewStarts = where != "code";
      },
      configuration: where == "configuration"
        ? new Dictionary<string, string?> { [$"Sagas:{SagaTestHost.SagaType}:FailedBlocksNewStarts"] = "false" }
        : null);
    host.Script.Execute["B"] = _ => StepResult.Failure("No.");
    host.Script.Compensate["A"] = _ => throw new TimeoutException("undo service down");

    var first = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    Assert.Equal(SagaStatus.Failed, (await host.RunUntilFinishedAsync(first.SagaId)).Status);

    var next = await host.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    Assert.Equal(SagaStartOutcome.Created, next.Outcome);
    Assert.NotEqual(first.SagaId, next.SagaId);
  }

  [Fact]
  public async Task Single_instance_can_be_turned_on_in_configuration_and_is_off_by_default()
  {
    await using var configured = SagaTestHost.Create(
      new SagaShape().Step("A"),
      configuration: new Dictionary<string, string?> { [$"Sagas:{SagaTestHost.SagaType}:SingleInstance"] = "true" });
    await using var unconfigured = SagaTestHost.Create(new SagaShape().Step("A"));

    await configured.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);
    await unconfigured.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken);

    Assert.Equal(SagaStartOutcome.AlreadyRunning, (await configured.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken)).Outcome);
    Assert.Equal(SagaStartOutcome.Created, (await unconfigured.Client.StartAsync(SagaTestHost.SagaType, new TestData(), cancellationToken: TestContext.Current.CancellationToken)).Outcome);
  }

  [Fact]
  public async Task Starting_with_json_data_validates_it_against_the_saga_data_type()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A"));
    using var valid = JsonDocument.Parse("""{"trace":["given"]}""");
    using var invalid = JsonDocument.Parse("""{"trace":42}""");
    using var rejected = JsonDocument.Parse("""{"reject":"Customer is blocked."}""");

    var started = await host.Client.StartAsync(SagaTestHost.SagaType, valid.RootElement, cancellationToken: TestContext.Current.CancellationToken);
    var saga = await host.Client.GetAsync(started.SagaId, TestContext.Current.CancellationToken);

    Assert.Equal(SagaStatus.Pending, saga?.Status);
    Assert.Equal("A", saga?.CurrentStep);
    Assert.Equal("given", saga?.Data.GetProperty("trace")[0].GetString());
    await Assert.ThrowsAsync<ArgumentException>(() => host.Client.StartAsync(SagaTestHost.SagaType, invalid.RootElement, cancellationToken: TestContext.Current.CancellationToken));
    var error = await Assert.ThrowsAsync<ArgumentException>(() => host.Client.StartAsync(SagaTestHost.SagaType, rejected.RootElement, cancellationToken: TestContext.Current.CancellationToken));
    Assert.StartsWith("Customer is blocked.", error.Message, StringComparison.Ordinal);
  }

  [Fact]
  public async Task Starting_an_unknown_saga_type_throws()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A"));

    var error = await Assert.ThrowsAsync<UnknownSagaTypeException>(() => host.Client.StartAsync("missing", new TestData(), cancellationToken: TestContext.Current.CancellationToken));
    Assert.Equal("missing", error.SagaType);
  }

  [Fact]
  public async Task Cancelling_a_waiting_saga_cancels_the_operation_of_its_polling_step_then_compensates_its_succeeded_steps()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A").PollingStep("B"));
    var id = await host.StartAsync();
    var waiting = await host.RunUntilWaitingAsync(id);
    Assert.Equal(SagaStatus.Waiting, waiting.Status);
    Assert.Equal("B", waiting.CurrentStep);

    Assert.Equal(CancellationRequestResult.Requested, await host.Client.CancelAsync(id, TestContext.Current.CancellationToken));
    // Due now, not when the next check was due.
    await host.RunDueAsync();
    var saga = await host.Client.GetAsync(id, TestContext.Current.CancellationToken);

    Assert.Equal(SagaStatus.Compensated, saga?.Status);
    Assert.Equal(SagaFailureKind.Cancelled, saga?.Failure?.Kind);
    Assert.True(saga?.CancellationRequested);
    Assert.Equal([StepStatus.Compensated, StepStatus.Compensated], saga?.Steps.Select(s => s.Status));
    Assert.Equal("Cancellation was requested.", saga?.Steps[1].Error);
    Assert.Equal(["A@1", "start:B", "cancel:B@1", "undo:A@1"], host.Script.Journal);
    Assert.Equal(CancellationRequestResult.NotCancellable, await host.Client.CancelAsync(id, TestContext.Current.CancellationToken));
    Assert.Equal(CancellationRequestResult.NotFound, await host.Client.CancelAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task A_cancellation_while_a_step_runs_drops_the_run_and_the_next_run_compensates_the_step_as_interrupted()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A").Step("B"));
    var id = await host.StartAsync();
    host.Script.Execute["B"] = context =>
    {
      // Another caller cancels while B runs: the run's save is rejected, so B's success isn't stored.
      host.Client.CancelAsync(context.SagaId).GetAwaiter().GetResult();
      return StepResult.Success();
    };
    StepStatus[]? storedWhileCompensating = null;
    host.Script.Interrupt["B"] = context =>
    {
      // The saga is saved when compensation starts, before the interrupted step is compensated.
      var stored = host.Client.GetAsync(context.SagaId).GetAwaiter().GetResult();
      storedWhileCompensating = [.. stored!.Steps.Select(s => s.Status)];
    };

    await host.RunDueAsync();
    var afterConflict = await host.Client.GetAsync(id, TestContext.Current.CancellationToken);
    Assert.Equal(StepStatus.Succeeded, afterConflict?.Steps[0].Status);
    Assert.Single(afterConflict!.Steps);

    await host.RunDueAsync();
    var saga = await host.Client.GetAsync(id, TestContext.Current.CancellationToken);
    Assert.Equal(SagaStatus.Compensated, saga?.Status);
    Assert.Equal(SagaFailureKind.Cancelled, saga?.Failure?.Kind);
    // B ran, but its success was never saved: it is compensated as interrupted, before A.
    Assert.Equal(["A@1", "B@1", "interrupt:B@1", "undo:A@1"], host.Script.Journal);
    Assert.Equal([StepStatus.Compensated, StepStatus.Compensated], saga?.Steps.Select(s => s.Status));
    Assert.Equal([StepStatus.Succeeded, StepStatus.Interrupted], storedWhileCompensating);
  }

  [Fact]
  public async Task Cancelling_a_saga_before_its_polling_step_saved_an_operation_skips_cancelling_the_operation()
  {
    await using var host = SagaTestHost.Create(new SagaShape().Step("A").PollingStep("B"));
    var id = await host.StartAsync();
    host.Script.Execute["A"] = context =>
    {
      host.Client.CancelAsync(context.SagaId).GetAwaiter().GetResult();
      return StepResult.Success();
    };

    await host.RunDueAsync();
    var saga = await host.RunUntilFinishedAsync(id);

    Assert.Equal(SagaStatus.Compensated, saga.Status);
    // A's success was dropped with the run, so A is the interrupted step; B never started.
    Assert.Equal(["A@1", "interrupt:A@1"], host.Script.Journal);
    Assert.Equal([StepStatus.Compensated], saga.Steps.Select(s => s.Status));
  }

  [Fact]
  public async Task A_failing_compensation_of_an_interrupted_step_is_retried_then_marked_failed_and_the_others_still_run()
  {
    await using var host = SagaTestHost.Create(
      new SagaShape().Step("A").PollingStep("B"),
      configureSaga: o => o.CompensationRetry.MaxAttempts = 2);
    var id = await host.StartAsync();
    host.Script.Interrupt["B"] = _ => throw new InvalidOperationException("The operation can't be cancelled right now.");
    await host.RunUntilWaitingAsync(id);

    await host.Client.CancelAsync(id, TestContext.Current.CancellationToken);
    var saga = await host.RunUntilFinishedAsync(id);

    Assert.Equal(SagaStatus.Failed, saga.Status);
    Assert.Equal(SagaFailureKind.Cancelled, saga.Failure?.Kind);
    Assert.Equal([StepStatus.Compensated, StepStatus.CompensationFailed], saga.Steps.Select(s => s.Status));
    Assert.Equal(["A@1", "start:B", "cancel:B@1", "cancel:B@2", "undo:A@1"], host.Script.Journal);
  }
}
