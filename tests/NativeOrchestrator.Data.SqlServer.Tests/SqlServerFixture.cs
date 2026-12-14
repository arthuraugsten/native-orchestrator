using DotNet.Testcontainers.Builders;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NativeOrchestrator.Data.SqlServer;
using NativeOrchestrator.Tests;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace NativeOrchestrator.Tests;

/// <summary>
/// One SQL Server container for the test run, started with Testcontainers. Each test gets its own database,
/// set up with <c>Scripts/saga.sql</c>. If Docker isn't available, the tests are skipped with the reason.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
  private const string Image = "mcr.microsoft.com/mssql/server:2025-latest";

  private MsSqlContainer? _container;
  private string? _skipReason;

  public async ValueTask InitializeAsync()
  {
    try
    {
      _container = new MsSqlBuilder(Image).Build();
      await _container.StartAsync();
    }
    catch (DockerUnavailableException ex)
    {
      _skipReason = $"Docker isn't available, so the SQL Server tests can't run: {ex.Message}";
    }
  }

  /// <summary>Creates a database, sets it up with <c>Scripts/saga.sql</c>, and returns its connection string.</summary>
  public async Task<string> CreateDatabaseAsync()
  {
    var connectionString = await CreateEmptyDatabaseAsync();
    await RunSchemaScriptAsync(connectionString);
    return connectionString;
  }

  /// <summary>Creates a database with no objects, and returns its connection string.</summary>
  public async Task<string> CreateEmptyDatabaseAsync()
  {
    Assert.SkipWhen(_skipReason is not null, _skipReason ?? "");
    var server = _container!.GetConnectionString();
    var database = $"saga_{Guid.NewGuid():N}";
    await ExecuteAsync(server, $"CREATE DATABASE [{database}]");
    return new SqlConnectionStringBuilder(server) { InitialCatalog = database }.ConnectionString;
  }

  /// <summary>Runs <c>Scripts/saga.sql</c> in a database.</summary>
  public static async Task RunSchemaScriptAsync(string connectionString)
  {
    var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "saga.sql"), TestContext.Current.CancellationToken);
    await ExecuteAsync(connectionString, script);
  }

  internal static SagaDbContext CreateContext(string connectionString)
  {
    var builder = new DbContextOptionsBuilder<SagaDbContext>();
    SagaSqlServerDbContextOptions.Configure(builder, new SqlServerSagaStoreOptions { ConnectionString = connectionString });
    return new SagaDbContext(builder.Options);
  }

  private static async Task ExecuteAsync(string connectionString, string sql)
  {
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync(TestContext.Current.CancellationToken);
    await using var command = new SqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
  }

  public async ValueTask DisposeAsync()
  {
    if (_container is not null)
      await _container.DisposeAsync();
  }
}
