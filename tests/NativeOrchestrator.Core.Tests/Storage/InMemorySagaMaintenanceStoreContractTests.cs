namespace NativeOrchestrator.Tests;

public sealed class InMemorySagaMaintenanceStoreContractTests : SagaMaintenanceStoreContractTests
{
  protected override Task<Store> CreateStoreAsync()
  {
    var store = new InMemorySagaStore();
    return Task.FromResult(new Store(store, store, store));
  }
}
