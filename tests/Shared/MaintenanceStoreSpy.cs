using Microsoft.Extensions.DependencyInjection;

namespace NativeOrchestrator.Tests;

/// <summary>
/// Wraps the registered <see cref="ISagaMaintenanceStore"/> to count what maintenance does, and to make it fail. One
/// spy can be installed in several hosts, to count across instances.
/// </summary>
public sealed class MaintenanceStoreSpy
{
  private int _acquired;
  private int _purges;
  private int _completed;

  /// <summary>Leases acquired.</summary>
  public int Acquired => Volatile.Read(ref _acquired);

  /// <summary>Calls to <see cref="ISagaMaintenanceStore.PurgeFinishedSagasAsync"/>.</summary>
  public int Purges => Volatile.Read(ref _purges);

  /// <summary>Occurrences completed.</summary>
  public int Completed => Volatile.Read(ref _completed);

  /// <summary>The requests the purge received.</summary>
  public List<SagaPurgeRequest> PurgeRequests { get; } = [];

  /// <summary>While set, purges throw, as when the database is down.</summary>
  public bool FailPurges { get; set; }

  /// <summary>While set, renewing a lease reports it lost.</summary>
  public bool LoseLeases { get; set; }

  /// <summary>Replaces the registered maintenance store with this spy around it.</summary>
  public void Install(IServiceCollection services)
  {
    var inner = services.Last(d => d.ServiceType == typeof(ISagaMaintenanceStore));
    services.Remove(inner);
    services.AddSingleton<ISagaMaintenanceStore>(provider => new SpyStore(Resolve(inner, provider), this));
  }

  private static ISagaMaintenanceStore Resolve(ServiceDescriptor descriptor, IServiceProvider provider) =>
    (ISagaMaintenanceStore)(descriptor.ImplementationInstance
      ?? descriptor.ImplementationFactory?.Invoke(provider)
      ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!));

  private sealed class SpyStore : ISagaMaintenanceStore
  {
    private readonly ISagaMaintenanceStore _inner;
    private readonly MaintenanceStoreSpy _spy;

    public SpyStore(ISagaMaintenanceStore inner, MaintenanceStoreSpy spy)
    {
      _inner = inner;
      _spy = spy;
    }

    public async Task<MaintenanceLeaseResult> TryAcquireLeaseAsync(MaintenanceLeaseRequest request, CancellationToken cancellationToken)
    {
      var result = await _inner.TryAcquireLeaseAsync(request, cancellationToken);
      if (result.Outcome == MaintenanceLeaseOutcome.Acquired)
        Interlocked.Increment(ref _spy._acquired);
      return result;
    }

    public Task<bool> RenewLeaseAsync(MaintenanceLease lease, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken) =>
      _spy.LoseLeases ? Task.FromResult(false) : _inner.RenewLeaseAsync(lease, expiresAtUtc, cancellationToken);

    public async Task<bool> CompleteAsync(MaintenanceLease lease, DateTimeOffset completedAtUtc, CancellationToken cancellationToken)
    {
      var completed = await _inner.CompleteAsync(lease, completedAtUtc, cancellationToken);
      if (completed)
        Interlocked.Increment(ref _spy._completed);
      return completed;
    }

    public Task ReleaseLeaseAsync(MaintenanceLease lease, CancellationToken cancellationToken) =>
      _inner.ReleaseLeaseAsync(lease, cancellationToken);

    public Task<int> PurgeFinishedSagasAsync(SagaPurgeRequest request, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref _spy._purges);
      lock (_spy.PurgeRequests)
        _spy.PurgeRequests.Add(request);
      return _spy.FailPurges ? throw new TimeoutException("The database is down.") : _inner.PurgeFinishedSagasAsync(request, cancellationToken);
    }
  }
}
