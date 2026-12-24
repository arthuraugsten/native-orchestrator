using DotNet.Testcontainers.Builders;
using Microsoft.Data.SqlClient;
using NativeOrchestrator.SampleApp.Tests;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace NativeOrchestrator.SampleApp.Tests;

/// <summary>
/// One SQL Server container for the test run, started with Testcontainers. Each test gets its own database, set up with
/// <c>Scripts/saga.sql</c> as a deployment would. If Docker isn't available, the tests that need it are skipped.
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
      _skipReason = $"Docker isn't available, so the app tests that need SQL Server can't run: {ex.Message}";
    }
  }

  /// <summary>Creates a database, sets it up with <c>Scripts/saga.sql</c>, and returns its connection string.</summary>
  public async Task<string> CreateDatabaseAsync()
  {
    Assert.SkipWhen(_skipReason is not null, _skipReason ?? "");
    var server = _container!.GetConnectionString();
    var database = $"app_{Guid.NewGuid():N}";
    await ExecuteAsync(server, $"CREATE DATABASE [{database}]");

    var connectionString = new SqlConnectionStringBuilder(server) { InitialCatalog = database }.ConnectionString;
    var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "saga.sql"), TestContext.Current.CancellationToken);
    await ExecuteAsync(connectionString, script);

    return connectionString;
  }

  public async ValueTask DisposeAsync()
  {
    if (_container is not null)
      await _container.DisposeAsync();
  }

  private static async Task ExecuteAsync(string connectionString, string sql)
  {
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync(TestContext.Current.CancellationToken);
    await using var command = new SqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
  }
}
