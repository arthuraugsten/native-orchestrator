using Microsoft.Extensions.DependencyInjection;

namespace NativeOrchestrator;

/// <summary>
/// Stores a skipped occurrence as a <see cref="SagaStatus.Skipped"/> saga with the occurrence's correlation ID, so the
/// store's correlation index stops every instance from starting it later.
/// </summary>
internal sealed class SkippedOccurrenceRecorder
{
  private readonly SagaRegistry _registry;
  private readonly ISagaRepository _repository;
  private readonly IServiceScopeFactory _scopes;
  private readonly TimeProvider _timeProvider;

  public SkippedOccurrenceRecorder(SagaRegistry registry, ISagaRepository repository, IServiceScopeFactory scopes, TimeProvider timeProvider)
  {
    _registry = registry;
    _repository = repository;
    _scopes = scopes;
    _timeProvider = timeProvider;
  }

  /// <summary>Records the occurrence. Does nothing if it was already started or recorded.</summary>
  public async Task RecordAsync(SkippedOccurrence occurrence, CancellationToken cancellationToken)
  {
    using var scope = _scopes.CreateScope();

    var dataJson = _registry.Get(occurrence.SagaType).PrepareData(occurrence.Data, scope.ServiceProvider);
    var now = _timeProvider.GetUtcNow();
    var saga = SagaRecord.CreateSkipped(Guid.CreateVersion7(now), occurrence.SagaType, occurrence.CorrelationId, dataJson, now);
    var details = $"Saga {occurrence.BlockingSagaId} was still active or failed.";
    var skipped = new SagaHistoryEntry(saga.Id, saga.SagaType, now, SagaEventType.Skipped, null, details);

    try
    {
      await _repository.CreateAsync(saga, skipped, cancellationToken).ConfigureAwait(false);
    }
    catch (DuplicateSagaException)
    {
      // Another instance decided this occurrence first.
    }
  }
}
