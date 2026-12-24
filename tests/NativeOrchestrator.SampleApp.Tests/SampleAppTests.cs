using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using NativeOrchestrator.SampleApp.ApiManagement;

namespace NativeOrchestrator.SampleApp.Tests;

/// <summary>
/// The app as it is deployed: its own <c>Program</c>, the HTTP API, the worker and SQL Server, with the simulated
/// <see cref="ApiManagementService"/> and short delays so a saga finishes in seconds.
/// </summary>
public sealed class SampleAppTests
{
  private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(60);

  private readonly SqlServerFixture _sqlServer;

  public SampleAppTests(SqlServerFixture sqlServer)
  {
    _sqlServer = sqlServer;
  }

  private static CancellationToken Token => TestContext.Current.CancellationToken;

  [Fact]
  public async Task A_client_saga_started_over_http_provisions_and_synchronizes_through_the_simulated_service()
  {
    await using var app = CreateApp(await _sqlServer.CreateDatabaseAsync());
    var client = app.CreateClient();

    var statusUrl = await StartClientSagaAsync(client, "app-test");
    var saga = await WaitUntilFinishedAsync(client, statusUrl);

    Assert.Equal("Completed", saga.GetProperty("status").GetString());
    Assert.Equal(["Succeeded", "Succeeded"], StepStatuses(saga));
    var data = saga.GetProperty("data");
    Assert.StartsWith("prov-", data.GetProperty("provisioningId").GetString(), StringComparison.Ordinal);
    Assert.StartsWith("sync-", data.GetProperty("synchronizationId").GetString(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task A_failed_synchronization_reverts_the_provisioning()
  {
    await using var app = CreateApp(await _sqlServer.CreateDatabaseAsync());
    var client = app.CreateClient();

    var statusUrl = await StartClientSagaAsync(client, $"app-test-{ApiManagementService.FailSynchronization}");
    var saga = await WaitUntilFinishedAsync(client, statusUrl);

    Assert.Equal("Compensated", saga.GetProperty("status").GetString());
    Assert.Equal("StepFailed", saga.GetProperty("failure").GetProperty("kind").GetString());
    Assert.Equal(["Compensated", "Failed"], StepStatuses(saga));
  }

  [Fact]
  public async Task An_unreachable_database_fails_readiness_but_not_liveness()
  {
    // Nothing listens on port 1, so connecting fails at once; no retries, so the check answers quickly.
    await using var app = CreateApp(
      "Server=127.0.0.1,1;Database=unused;Connect Timeout=2;TrustServerCertificate=true",
      ("SagaOrchestrator:SqlServer:MaxRetryCount", "0"));
    var client = app.CreateClient();

    var live = await client.GetAsync("/health/live", Token);
    var ready = await client.GetAsync("/health/ready", Token);

    Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    Assert.Equal("Healthy", await live.Content.ReadAsStringAsync(Token));
    Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
    Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync(Token));
  }

  [Fact]
  public async Task A_reachable_database_makes_the_app_ready_and_the_old_health_endpoint_is_gone()
  {
    await using var app = CreateApp(await _sqlServer.CreateDatabaseAsync());
    var client = app.CreateClient();

    var live = await client.GetAsync("/health/live", Token);
    var ready = await client.GetAsync("/health/ready", Token);
    var old = await client.GetAsync("/health", Token);

    Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    Assert.Equal("Healthy", await ready.Content.ReadAsStringAsync(Token));
    Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
  }

  [Theory]
  [InlineData("SagaOrchestrator:LeaseRenewalInterval", "00:10:00", "SagaOrchestrator:LeaseRenewalInterval must be positive and shorter than LeaseDuration.")]
  [InlineData("SagaOrchestrator:Sagas:client:MaxDuration", "00:00:00", "Sagas:client:MaxDuration must be positive.")]
  public async Task Invalid_configuration_stops_the_app_at_startup_with_a_message_that_names_the_setting(string key, string value, string message)
  {
    // No database is needed: validation runs before the worker connects.
    await using var app = CreateApp("Server=unused;Database=unused", (key, value));

    var error = Record.Exception(() => app.CreateClient());

    Assert.NotNull(error);
    Assert.Contains(message, Flatten(error), StringComparison.Ordinal);
  }

  private static WebApplicationFactory<Program> CreateApp(string connectionString, params (string Key, string Value)[] overrides)
  {
    Dictionary<string, string> settings = new()
    {
      ["ConnectionStrings:Sagas"] = connectionString,
      ["SagaOrchestrator:ScanInterval"] = "00:00:00.200",
      ["SagaOrchestrator:Maintenance:Enabled"] = "false",
      ["SagaOrchestrator:Schedules:client-every-5-minutes:Enabled"] = "false",
      ["SagaOrchestrator:Sagas:client:Polling:InitialDelay"] = "00:00:00.500",
      ["SagaOrchestrator:Sagas:client:Polling:MaxDelay"] = "00:00:01",
      ["SagaOrchestrator:SagaDefaults:CompensationRetry:InitialDelay"] = "00:00:00.500",
      ["ApiManagement:MaxDuration"] = "00:00:02",
    };

    foreach (var (key, value) in overrides)
      settings[key] = value;

    return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
    {
      host.UseEnvironment("Testing");

      foreach (var (key, value) in settings)
        host.UseSetting(key, value);
    });
  }

  private static async Task<string> StartClientSagaAsync(HttpClient client, string runName)
  {
    var response = await client.PostAsJsonAsync("/sagas/client", new { data = new { runName } }, Token);

    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

    return response.Headers.Location!.OriginalString;
  }

  private static async Task<JsonElement> WaitUntilFinishedAsync(HttpClient client, string statusUrl)
  {
    var deadline = DateTimeOffset.UtcNow + FinishTimeout;
    while (true)
    {
      var saga = await client.GetFromJsonAsync<JsonElement>(statusUrl, Token);
      if (saga.GetProperty("status").GetString() is "Completed" or "Compensated" or "Failed")
        return saga;

      if (DateTimeOffset.UtcNow > deadline)
        Assert.Fail($"The saga didn't finish within {FinishTimeout}: {saga}");

      await Task.Delay(TimeSpan.FromMilliseconds(250), Token);
    }
  }

  private static string?[] StepStatuses(JsonElement saga) =>
    [.. saga.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("status").GetString())];

  private static string Flatten(Exception error) =>
    error is AggregateException aggregate
      ? string.Join(Environment.NewLine, aggregate.Flatten().InnerExceptions.Select(Flatten))
      : $"{error.Message}{Environment.NewLine}{(error.InnerException is null ? "" : Flatten(error.InnerException))}";
}
