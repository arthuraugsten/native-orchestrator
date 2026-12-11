using Microsoft.Extensions.DependencyInjection;

namespace NativeOrchestrator.Tests;

/// <summary>The maintenance contract on SQL Server.</summary>
public sealed class SqlServerSagaMaintenanceStoreContractTests : SagaMaintenanceStoreContractTests, IAsyncDisposable
{
  private readonly SqlServerFixture _fixture;
  private ServiceProvider? _services;

  public SqlServerSagaMaintenanceStoreContractTests(SqlServerFixture fixture)
  {
    _fixture = fixture;
  }

  protected override async Task<Store> CreateStoreAsync()
  {
    var connectionString = await _fixture.CreateDatabaseAsync();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSagaOrchestrator().UseSqlServer(options => options.ConnectionString = connectionString);
    _services = services.BuildServiceProvider();
    return new Store(
      _services.GetRequiredService<ISagaRepository>(),
      _services.GetRequiredService<ISagaWorkQueue>(),
      _services.GetRequiredService<ISagaMaintenanceStore>());
  }

  public async ValueTask DisposeAsync()
  {
    if (_services is not null)
      await _services.DisposeAsync();
  }
}
