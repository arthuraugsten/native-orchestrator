namespace NativeOrchestrator.Data.InMemory;

/// <summary>
/// A store that keeps sagas in memory, for tests and local experiments. It follows the same contract as a database
/// store (leases, versions, correlation IDs) but works within one process only, and nothing survives a restart.
/// </summary>
public sealed class InMemorySagaStore : ISagaRepository, ISagaWorkQueue, ISagaMaintenanceStore
{
  private readonly Lock _lock = new();
  private readonly Dictionary<Guid, Entry> _sagas = [];
  private readonly Dictionary<(string SagaType, string CorrelationId), Guid> _correlations = [];
  private readonly Dictionary<string, Guid> _activeInstances = [];
  private readonly List<SagaHistoryEntry> _history = [];
  private readonly Dictionary<string, MaintenanceEntry> _maintenance = [with(StringComparer.Ordinal)];

  /// <inheritdoc />
  public Task CreateAsync(SagaRecord saga, SagaHistoryEntry created, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(saga);
    ArgumentNullException.ThrowIfNull(created);

    lock (_lock)
    {
      if (_sagas.ContainsKey(saga.Id))
        throw new InvalidOperationException($"A saga with ID {saga.Id} already exists.");

      if (saga.CorrelationId is not null)
      {
        if (_correlations.TryGetValue((saga.SagaType, saga.CorrelationId), out var existing))
          throw new DuplicateSagaException(existing);
      }

      if (saga.ActiveInstanceKey is not null && _activeInstances.TryGetValue(saga.ActiveInstanceKey, out var active))
        throw new DuplicateSagaException(active, DuplicateSagaReason.ActiveInstance);

      if (saga.CorrelationId is not null)
        _correlations.Add((saga.SagaType, saga.CorrelationId), saga.Id);

      if (saga.ActiveInstanceKey is not null)
        _activeInstances.Add(saga.ActiveInstanceKey, saga.Id);

      _sagas.Add(saga.Id, new Entry(saga.Clone()));
      _history.Add(created);
    }

    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<SagaRecord?> GetAsync(Guid sagaId, CancellationToken cancellationToken)
  {
    lock (_lock)
      return Task.FromResult(_sagas.TryGetValue(sagaId, out var entry) ? entry.Saga.Clone() : null);
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<SagaHistoryEntry>> GetHistoryAsync(Guid sagaId, CancellationToken cancellationToken)
  {
    lock (_lock)
      return Task.FromResult<IReadOnlyList<SagaHistoryEntry>>([.. _history.Where(h => h.SagaId == sagaId)]);
  }

  /// <inheritdoc />
  public Task<CancellationRequestResult> RequestCancellationAsync(Guid sagaId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
  {
    lock (_lock)
    {
      if (!_sagas.TryGetValue(sagaId, out var entry))
        return Task.FromResult(CancellationRequestResult.NotFound);

      return Task.FromResult(entry.Saga.RequestCancellation(nowUtc));
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<ClaimedSaga>> ClaimDueAsync(SagaClaimRequest request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);

    lock (_lock)
    {
      var due = _sagas.Values
        .Where(e => SagaStatuses.Active.Contains(e.Saga.Status)
          && e.Saga.NextRunAtUtc <= request.NowUtc
          && (e.LeaseExpiresAtUtc is null || e.LeaseExpiresAtUtc < request.NowUtc))
        .OrderBy(e => e.Saga.NextRunAtUtc)
        .Take(request.MaxCount)
        .ToArray();

      var claimed = new List<ClaimedSaga>(due.Length);
      foreach (var entry in due)
      {
        entry.LeaseToken = Guid.NewGuid();
        entry.LeaseExpiresAtUtc = request.LeaseExpiresAtUtc;
        claimed.Add(new ClaimedSaga(entry.Saga.Clone(), new SagaLease(entry.Saga.Id, entry.LeaseToken.Value, request.Owner)));
      }

      return Task.FromResult<IReadOnlyList<ClaimedSaga>>(claimed);
    }
  }

  /// <inheritdoc />
  public Task<bool> RenewLeaseAsync(SagaLease lease, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    lock (_lock)
    {
      if (!_sagas.TryGetValue(lease.SagaId, out var entry) || entry.LeaseToken != lease.Token)
        return Task.FromResult(false);

      entry.LeaseExpiresAtUtc = expiresAtUtc;

      return Task.FromResult(true);
    }
  }

  /// <inheritdoc />
  public Task SaveAsync(SagaLease lease, SagaRecord saga, IReadOnlyList<SagaHistoryEntry> history, bool releaseLease, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);
    ArgumentNullException.ThrowIfNull(saga);
    ArgumentNullException.ThrowIfNull(history);

    lock (_lock)
    {
      if (!_sagas.TryGetValue(saga.Id, out var entry) || entry.LeaseToken != lease.Token)
        throw new SagaConcurrencyException(saga.Id, $"The lease on saga {saga.Id} was lost.");

      if (entry.Saga.Version != saga.Version)
        throw new SagaConcurrencyException(saga.Id, $"Saga {saga.Id} changed since it was read (version {saga.Version}, now {entry.Saga.Version}).");

      var newKey = saga.ActiveInstanceKey;

      if (newKey is not null && _activeInstances.TryGetValue(newKey, out var holder) && holder != saga.Id)
        throw new InvalidOperationException($"Another saga ({holder}) is active with the key '{newKey}'.");

      if (entry.Saga.ActiveInstanceKey is { } oldKey && oldKey != newKey)
        _activeInstances.Remove(oldKey);

      if (newKey is not null)
        _activeInstances[newKey] = saga.Id;

      saga.IncrementVersion();
      entry.Saga = saga.Clone();
      _history.AddRange(history);

      if (releaseLease)
      {
        entry.LeaseToken = null;
        entry.LeaseExpiresAtUtc = null;
      }
    }

    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task ReleaseLeaseAsync(SagaLease lease, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    lock (_lock)
    {
      if (_sagas.TryGetValue(lease.SagaId, out var entry) && entry.LeaseToken == lease.Token)
      {
        entry.LeaseToken = null;
        entry.LeaseExpiresAtUtc = null;
      }
    }

    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<MaintenanceLeaseResult> TryAcquireLeaseAsync(MaintenanceLeaseRequest request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);

    lock (_lock)
    {
      if (!_maintenance.TryGetValue(request.TaskName, out var entry))
      {
        entry = new MaintenanceEntry();
        _maintenance.Add(request.TaskName, entry);
      }

      if (entry.LastCompletedOccurrenceUtc >= request.OccurrenceUtc)
        return Task.FromResult(MaintenanceLeaseResult.AlreadyCompleted);

      if (entry.ExpiresAtUtc >= request.NowUtc)
        return Task.FromResult(MaintenanceLeaseResult.Held);

      entry.Token = Guid.NewGuid();
      entry.Owner = request.Owner;
      entry.ExpiresAtUtc = request.ExpiresAtUtc;

      return Task.FromResult(MaintenanceLeaseResult.Acquired(new MaintenanceLease(request.TaskName, request.OccurrenceUtc, entry.Token.Value, request.Owner)));
    }
  }

  /// <inheritdoc />
  public Task<bool> RenewLeaseAsync(MaintenanceLease lease, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    lock (_lock)
    {
      if (!TryGetHeld(lease, out var entry))
        return Task.FromResult(false);

      entry.ExpiresAtUtc = expiresAtUtc;

      return Task.FromResult(true);
    }
  }

  /// <inheritdoc />
  public Task<bool> CompleteAsync(MaintenanceLease lease, DateTimeOffset completedAtUtc, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    lock (_lock)
    {
      if (!TryGetHeld(lease, out var entry))
        return Task.FromResult(false);

      entry.LastCompletedOccurrenceUtc = lease.OccurrenceUtc;
      entry.Free();

      return Task.FromResult(true);
    }
  }

  /// <inheritdoc />
  public Task ReleaseLeaseAsync(MaintenanceLease lease, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    lock (_lock)
    {
      if (TryGetHeld(lease, out var entry))
        entry.Free();
    }

    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<int> PurgeFinishedSagasAsync(SagaPurgeRequest request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);

    lock (_lock)
    {
      var purged = _sagas.Values
        .Where(e => request.Statuses.Contains(e.Saga.Status)
          && e.Saga.ActiveInstanceKey is null
          && e.Saga.CompletedAtUtc < request.CompletedBeforeUtc
          && (e.LeaseExpiresAtUtc is null || e.LeaseExpiresAtUtc < request.NowUtc))
        .OrderBy(e => e.Saga.CompletedAtUtc)
        .Take(request.MaxCount)
        .Select(e => e.Saga)
        .ToArray();

      var ids = new HashSet<Guid>(purged.Length);

      foreach (var saga in purged)
      {
        ids.Add(saga.Id);
        _sagas.Remove(saga.Id);

        if (saga.CorrelationId is not null)
          _correlations.Remove((saga.SagaType, saga.CorrelationId));
      }

      _history.RemoveAll(h => ids.Contains(h.SagaId));

      return Task.FromResult(purged.Length);
    }
  }

  private bool TryGetHeld(MaintenanceLease lease, out MaintenanceEntry entry) =>
    _maintenance.TryGetValue(lease.TaskName, out entry!) && entry.Token == lease.Token;

  private sealed class MaintenanceEntry
  {
    public Guid? Token { get; set; }

    public string? Owner { get; set; }

    public DateTimeOffset? ExpiresAtUtc { get; set; }

    public DateTimeOffset? LastCompletedOccurrenceUtc { get; set; }

    public void Free()
    {
      Token = null;
      Owner = null;
      ExpiresAtUtc = null;
    }
  }

  private sealed class Entry
  {
    public Entry(SagaRecord saga)
    {
      Saga = saga;
    }

    public SagaRecord Saga { get; set; }

    public Guid? LeaseToken { get; set; }

    public DateTimeOffset? LeaseExpiresAtUtc { get; set; }
  }
}
