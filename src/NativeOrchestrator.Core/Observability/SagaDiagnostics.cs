using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace NativeOrchestrator;

/// <summary>The library's activity source and metric instruments.</summary>
internal sealed class SagaDiagnostics : IDisposable
{
  private static readonly ActivitySource Source = new(SagaOrchestratorDiagnostics.ActivitySourceName);

  private readonly Meter _meter;
  private readonly Counter<long> _steps;
  private readonly Histogram<double> _stepDuration;
  private readonly Counter<long> _finished;
  private readonly Counter<long> _occurrences;
  private readonly Counter<long> _purged;

  public SagaDiagnostics(IMeterFactory? meterFactory = null)
  {
    _meter = meterFactory?.Create(SagaOrchestratorDiagnostics.MeterName) ?? new Meter(SagaOrchestratorDiagnostics.MeterName);
    _steps = _meter.CreateCounter<long>("sagaorchestrator.steps", description: "Step runs, by outcome.");
    _stepDuration = _meter.CreateHistogram<double>("sagaorchestrator.step.duration", "ms", "How long one step run took.");
    _finished = _meter.CreateCounter<long>("sagaorchestrator.sagas.finished", description: "Sagas that finished, by status.");
    _occurrences = _meter.CreateCounter<long>("sagaorchestrator.schedule.occurrences", description: "Schedule occurrences, by outcome.");
    _purged = _meter.CreateCounter<long>("sagaorchestrator.maintenance.purged", description: "Finished sagas deleted by maintenance.");
  }

  public static Activity? StartRun(SagaRecord saga)
  {
    var activity = Source.StartActivity("saga.run");

    activity?.SetTag("saga.id", saga.Id);
    activity?.SetTag("saga.type", saga.SagaType);
    activity?.SetTag("saga.status", saga.Status.ToString());

    return activity;
  }

  public static Activity? StartMaintenance(string taskName, DateTimeOffset occurrenceUtc)
  {
    var activity = Source.StartActivity("saga.maintenance");

    activity?.SetTag("maintenance.task", taskName);
    activity?.SetTag("maintenance.occurrence", occurrenceUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    return activity;
  }

  public void RecordStep(string sagaType, string stepName, string outcome, TimeSpan duration)
  {
    var tags = new TagList
    {
      { "saga.type", sagaType },
      { "step.name", stepName },
      { "outcome", outcome },
    };

    _steps.Add(1, tags);
    _stepDuration.Record(duration.TotalMilliseconds, tags);
  }

  public void RecordFinished(string sagaType, SagaStatus status) =>
    _finished.Add(1, new TagList { { "saga.type", sagaType }, { "status", status.ToString() } });

  public void RecordOccurrences(string scheduleName, ScheduleOutcome outcome, int count = 1) =>
    _occurrences.Add(count, new TagList { { "schedule.name", scheduleName }, { "outcome", outcome.ToString() } });

  public void RecordPurged(int count)
  {
    if (count > 0)
      _purged.Add(count);
  }

  public void Dispose() => _meter.Dispose();
}
