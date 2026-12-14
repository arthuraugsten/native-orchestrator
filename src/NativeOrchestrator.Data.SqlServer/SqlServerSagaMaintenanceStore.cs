using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace NativeOrchestrator.Data.SqlServer;

/// <summary>
/// Maintenance on SQL Server. A task's lease is one row of <c>saga.MaintenanceLeases</c>, taken with a single
/// conditional <c>UPDATE</c>, so racing instances can't both win and can't deadlock. The purge deletes in small
/// batches, each in its own short transaction, and stays out of the workers' way: it takes only finished, unleased
/// sagas, skips rows another session has locked (<c>READPAST</c>), locks the saga rows before their steps and history
/// (the order a save uses), never escalates to a table lock, and is the deadlock victim if one ever happens.
/// </summary>
internal sealed class SqlServerSagaMaintenanceStore : ISagaMaintenanceStore
{
  // Each DELETE removes at most this many child rows, below the 5000 locks per statement that trigger lock escalation.
  private const int ChildDeleteChunk = 4000;

  // How long a purge statement waits for a lock (milliseconds) before it fails and the batch is tried again later.
  private const int LockTimeoutMilliseconds = 10_000;

  private readonly IDbContextFactory<SagaDbContext> _contexts;

  /// <summary>Creates the store.</summary>
  /// <param name="contexts">Creates contexts.</param>
  public SqlServerSagaMaintenanceStore(IDbContextFactory<SagaDbContext> contexts)
  {
    ArgumentNullException.ThrowIfNull(contexts);
    _contexts = contexts;
  }

  /// <inheritdoc />
  public async Task<MaintenanceLeaseResult> TryAcquireLeaseAsync(MaintenanceLeaseRequest request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);

    var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
    await using var contextDisposal = context.ConfigureAwait(false);

    var token = Guid.NewGuid();
    var lease = new MaintenanceLease(request.TaskName, request.OccurrenceUtc, token, request.Owner);

    var updated = await context.MaintenanceLeases
      .Where(l => l.TaskName == request.TaskName
        && (l.LastCompletedOccurrenceUtc == null || l.LastCompletedOccurrenceUtc < request.OccurrenceUtc)
        && (l.ExpiresAtUtc == null || l.ExpiresAtUtc < request.NowUtc))
      .ExecuteUpdateAsync(
        set => set
          .SetProperty(l => l.Owner, request.Owner)
          .SetProperty(l => l.Token, token)
          .SetProperty(l => l.ExpiresAtUtc, request.ExpiresAtUtc),
        cancellationToken)
      .ConfigureAwait(false);

    if (updated == 1)
      return MaintenanceLeaseResult.Acquired(lease);

    if (await FindAsync(context, request, cancellationToken).ConfigureAwait(false) is { } existing)
      return existing;

    // The task's first lease: create its row. If another instance creates it first, the key rejects this one.
    context.MaintenanceLeases.Add(new MaintenanceLeaseRow
    {
      TaskName = request.TaskName,
      Owner = request.Owner,
      Token = token,
      ExpiresAtUtc = request.ExpiresAtUtc,
    });

    try
    {
      await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

      return MaintenanceLeaseResult.Acquired(lease);
    }
    catch (DbUpdateException)
    {
      var retry = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
      await using var retryDisposal = retry.ConfigureAwait(false);

      return await FindAsync(retry, request, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException(
        $"The lease row of maintenance task '{request.TaskName}' could be neither updated nor created.");
    }
  }

  /// <summary>Why the lease wasn't acquired, or <see langword="null"/> if the task has no row yet.</summary>
  private static async Task<MaintenanceLeaseResult?> FindAsync(SagaDbContext context, MaintenanceLeaseRequest request, CancellationToken cancellationToken)
  {
    var row = await context.MaintenanceLeases
      .AsNoTracking()
      .Where(l => l.TaskName == request.TaskName)
      .Select(l => new { l.LastCompletedOccurrenceUtc })
      .SingleOrDefaultAsync(cancellationToken)
      .ConfigureAwait(false);

    if (row is null)
      return null;

    return row.LastCompletedOccurrenceUtc >= request.OccurrenceUtc ? MaintenanceLeaseResult.AlreadyCompleted : MaintenanceLeaseResult.Held;
  }

  /// <inheritdoc />
  public async Task<bool> RenewLeaseAsync(MaintenanceLease lease, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
    await using var contextDisposal = context.ConfigureAwait(false);

    var updated = await Held(context, lease)
      .ExecuteUpdateAsync(set => set.SetProperty(l => l.ExpiresAtUtc, expiresAtUtc), cancellationToken)
      .ConfigureAwait(false);

    return updated == 1;
  }

  /// <inheritdoc />
  public async Task<bool> CompleteAsync(MaintenanceLease lease, DateTimeOffset completedAtUtc, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
    await using var contextDisposal = context.ConfigureAwait(false);

    var updated = await Held(context, lease)
      .ExecuteUpdateAsync(
        set => set
          .SetProperty(l => l.LastCompletedOccurrenceUtc, lease.OccurrenceUtc)
          .SetProperty(l => l.LastCompletedAtUtc, completedAtUtc)
          .SetProperty(l => l.Owner, (string?)null)
          .SetProperty(l => l.Token, (Guid?)null)
          .SetProperty(l => l.ExpiresAtUtc, (DateTimeOffset?)null),
        cancellationToken)
      .ConfigureAwait(false);

    return updated == 1;
  }

  /// <inheritdoc />
  public async Task ReleaseLeaseAsync(MaintenanceLease lease, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(lease);

    var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
    await using var contextDisposal = context.ConfigureAwait(false);

    await Held(context, lease)
      .ExecuteUpdateAsync(
        set => set
          .SetProperty(l => l.Owner, (string?)null)
          .SetProperty(l => l.Token, (Guid?)null)
          .SetProperty(l => l.ExpiresAtUtc, (DateTimeOffset?)null),
        cancellationToken)
      .ConfigureAwait(false);
  }

  private static IQueryable<MaintenanceLeaseRow> Held(SagaDbContext context, MaintenanceLease lease) =>
    context.MaintenanceLeases.Where(l => l.TaskName == lease.TaskName && l.Token == lease.Token);

  /// <inheritdoc />
  public async Task<int> PurgeFinishedSagasAsync(SagaPurgeRequest request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);
    ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxCount, 1);

    if (request.Statuses.Count == 0)
      return 0;

    var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
    await using var contextDisposal = context.ConfigureAwait(false);

    var deleted = new SqlParameter("@deleted", SqlDbType.Int) { Direction = ParameterDirection.Output };

    // The batch is one command: the store's retry strategy can repeat it whole after a transient error (a deadlock
    // included), and an error or a cancellation rolls it back.
    await context.Database.ExecuteSqlRawAsync(
      BuildPurgeSql(request.Statuses),
      [
        new SqlParameter("@maxCount", request.MaxCount),
        new SqlParameter("@cutoff", request.CompletedBeforeUtc),
        new SqlParameter("@now", request.NowUtc),
        deleted,
      ],
      cancellationToken)
      .ConfigureAwait(false);

    return deleted.Value is int count ? count : 0;
  }

  private static string BuildPurgeSql(IReadOnlyList<SagaStatus> statuses)
  {
    foreach (var status in statuses)
    {
      if (!Enum.IsDefined(status))
        throw new ArgumentException($"'{status}' isn't a saga status.", nameof(statuses));
    }

    // Status values are enum names stored as strings, checked above, so they are safe to inline.
    var finished = string.Join(", ", statuses.Select(status => $"N'{status}'"));
    var sagas = $"[{SagaModel.Schema}].[{SagaModel.SagasTable}]";
    var steps = $"[{SagaModel.Schema}].[{SagaModel.StepsTable}]";
    var history = $"[{SagaModel.Schema}].[{SagaModel.HistoryTable}]";

    return $"""
      SET NOCOUNT ON;
      SET XACT_ABORT ON;
      SET DEADLOCK_PRIORITY LOW;
      SET LOCK_TIMEOUT {LockTimeoutMilliseconds};
      DECLARE @ids TABLE ([Id] uniqueidentifier NOT NULL PRIMARY KEY);
      BEGIN TRY
        BEGIN TRANSACTION;

        INSERT INTO @ids ([Id])
        SELECT TOP (@maxCount) [{nameof(SagaRecord.Id)}]
        FROM {sagas} WITH (UPDLOCK, READPAST, ROWLOCK)
        WHERE [{nameof(SagaRecord.Status)}] IN ({finished})
          AND [{nameof(SagaRecord.ActiveInstanceKey)}] IS NULL
          AND [{nameof(SagaRecord.CompletedAtUtc)}] < @cutoff
          AND ([{SagaModel.LeaseExpiresAtUtc}] IS NULL OR [{SagaModel.LeaseExpiresAtUtc}] < @now)
        ORDER BY [{nameof(SagaRecord.CompletedAtUtc)}];

        WHILE 1 = 1
        BEGIN
          DELETE TOP ({ChildDeleteChunk}) FROM {history} WHERE [{nameof(SagaHistoryEntry.SagaId)}] IN (SELECT [Id] FROM @ids);
          IF @@ROWCOUNT < {ChildDeleteChunk} BREAK;
        END;

        WHILE 1 = 1
        BEGIN
          DELETE TOP ({ChildDeleteChunk}) FROM {steps} WHERE [{SagaModel.StepSagaId}] IN (SELECT [Id] FROM @ids);
          IF @@ROWCOUNT < {ChildDeleteChunk} BREAK;
        END;

        DELETE FROM {sagas} WHERE [{nameof(SagaRecord.Id)}] IN (SELECT [Id] FROM @ids);
        SET @deleted = @@ROWCOUNT;

        COMMIT TRANSACTION;
      END TRY
      BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        SET DEADLOCK_PRIORITY NORMAL;
        SET LOCK_TIMEOUT -1;
        SET XACT_ABORT OFF;
        THROW;
      END CATCH;
      SET DEADLOCK_PRIORITY NORMAL;
      SET LOCK_TIMEOUT -1;
      SET XACT_ABORT OFF;
      """;
  }
}
