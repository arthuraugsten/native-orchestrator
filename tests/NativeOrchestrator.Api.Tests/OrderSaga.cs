namespace NativeOrchestrator.Api.Tests;

public sealed class OrderSaga : Saga<OrderData>
{
  protected override void Configure(ISagaBuilder<OrderData> saga) => saga.Step<ShipStep>();

  protected override string? Validate(OrderData data) => string.IsNullOrWhiteSpace(data.Name) ? "name is required." : null;

  private sealed class ShipStep : SagaStep<OrderData>
  {
    public override Task<StepResult> ExecuteAsync(StepContext<OrderData> context, CancellationToken cancellationToken) =>
      Task.FromResult(StepResult.Success());
  }
}
