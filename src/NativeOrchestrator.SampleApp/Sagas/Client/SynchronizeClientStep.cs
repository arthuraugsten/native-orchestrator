using NativeOrchestrator.SampleApp.ApiManagement;

namespace NativeOrchestrator.SampleApp.Sagas.Client;

/// <summary>
/// Starts synchronizing the provisioned client, polls until it finishes, and keeps the synchronization's ID. The
/// operation ID is the step state. Compensation reverts the synchronization.
/// </summary>
/// <remarks>
/// The compensation runs when a step declared after this one fails. When this step times out, or the saga is cancelled
/// or times out while it polls, the operation is cancelled instead (<see cref="CancelOperationAsync"/>). When the
/// operation reports a failure, nothing is reverted.
/// </remarks>
public sealed class SynchronizeClientStep : PollingSagaStep<ClientSagaData, string>
{
  private readonly IApiManagementService _apiManagement;

  public SynchronizeClientStep(IApiManagementService apiManagement)
  {
    _apiManagement = apiManagement;
  }

  protected override Task<string> StartAsync(StepContext<ClientSagaData> context, CancellationToken cancellationToken)
  {
    var provisioningId = context.Data.ProvisioningId
      ?? throw new StepFailedException("The client has no provisioning ID: ProvisionClient must run first.");

    return _apiManagement.StartSynchronizationAsync(context.Data.RunName, provisioningId, context.IdempotencyKey, cancellationToken);
  }

  protected override async Task<PollResult> CheckAsync(StepContext<ClientSagaData> context, string operation, CancellationToken cancellationToken)
  {
    var status = await _apiManagement.GetStatusAsync(operation, cancellationToken);

    if (status.State == ApiOperationState.Succeeded)
      context.Data.SynchronizationId = status.ResourceId;

    return status.ToPollResult();
  }

  // Interrupted while the operation ran (the saga was cancelled or timed out, or this step timed out): revert it, as
  // it may still finish in the external system.
  protected override Task CancelOperationAsync(StepContext<ClientSagaData> context, string operation, CancellationToken cancellationToken) =>
    _apiManagement.RevertAsync(operation, cancellationToken);

  public override async Task CompensateAsync(StepContext<ClientSagaData> context, CancellationToken cancellationToken)
  {
    // The polling step saved the operation ID as its state.
    if (!context.TryGetState<string>(out var operation))
      return;

    await _apiManagement.RevertAsync(operation, cancellationToken);
  }
}
