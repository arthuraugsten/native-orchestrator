namespace NativeOrchestrator;

/// <summary>An occurrence that a single-instance saga blocked, to be recorded by <see cref="SkippedOccurrenceRecorder"/>.</summary>
internal sealed record SkippedOccurrence(
  string SagaType,
  string CorrelationId,
  DateTimeOffset ScheduledAtUtc,
  object Data,
  Guid BlockingSagaId);
