namespace NativeOrchestrator;

/// <summary>Names to subscribe to for traces and metrics, for example with OpenTelemetry.</summary>
public static class SagaOrchestratorDiagnostics
{
  /// <summary>
  /// The <see cref="System.Diagnostics.ActivitySource"/> name. Each run of a saga is one activity (<c>saga.run</c>), and
  /// so is each run of a maintenance task (<c>saga.maintenance</c>).
  /// </summary>
  public const string ActivitySourceName = "SagaOrchestrator";

  /// <summary>
  /// The <see cref="System.Diagnostics.Metrics.Meter"/> name. Instruments: <c>sagaorchestrator.steps</c> (count, by
  /// saga type, step and outcome), <c>sagaorchestrator.step.duration</c> (milliseconds),
  /// <c>sagaorchestrator.sagas.finished</c> (count, by saga type and status),
  /// <c>sagaorchestrator.schedule.occurrences</c> (count, by schedule and outcome) and
  /// <c>sagaorchestrator.maintenance.purged</c> (count of finished sagas deleted by maintenance).
  /// </summary>
  public const string MeterName = "SagaOrchestrator";
}
