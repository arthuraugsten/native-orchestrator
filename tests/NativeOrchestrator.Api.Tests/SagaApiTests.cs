using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace NativeOrchestrator.Api.Tests;

/// <summary>The endpoints over HTTP, with the in-memory store and no worker, so sagas stay as they were started.</summary>
public sealed class SagaApiTests
{
  private const string Missing = "00000000-0000-0000-0000-000000000000";

  private static CancellationToken Token => TestContext.Current.CancellationToken;

  [Fact]
  public async Task A_start_answers_202_with_the_status_url()
  {
    await using var app = await StartAppAsync();
    var client = app.GetTestClient();

    var response = await StartAsync(client, "/sagas/order", "first");
    var body = await ReadAsync(response);
    var id = body.GetProperty("sagaId").GetGuid();

    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    Assert.True(body.GetProperty("created").GetBoolean());
    Assert.Equal("Created", body.GetProperty("outcome").GetString());
    Assert.Equal($"/sagas/{id}", body.GetProperty("statusUrl").GetString());
    Assert.Equal($"/sagas/{id}", response.Headers.Location?.OriginalString);
  }

  [Fact]
  public async Task A_repeated_correlation_ID_returns_the_existing_saga()
  {
    await using var app = await StartAppAsync();
    var client = app.GetTestClient();
    var first = await ReadAsync(await StartAsync(client, "/sagas/order", "first", "c1"));

    var response = await StartAsync(client, "/sagas/order", "first", "c1");
    var body = await ReadAsync(response);

    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    Assert.Equal("Duplicate", body.GetProperty("outcome").GetString());
    Assert.Equal(first.GetProperty("sagaId").GetGuid(), body.GetProperty("sagaId").GetGuid());
  }

  [Fact]
  public async Task A_second_single_instance_start_answers_409()
  {
    await using var app = await StartAppAsync(singleInstance: true);
    var client = app.GetTestClient();
    await StartAsync(client, "/sagas/order", "first");

    var response = await StartAsync(client, "/sagas/order", "second");

    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    Assert.Equal("AlreadyRunning", (await ReadAsync(response)).GetProperty("outcome").GetString());
  }

  [Theory]
  [InlineData("/sagas/order", "", HttpStatusCode.BadRequest, "Invalid saga data")]
  [InlineData("/sagas/unknown", "first", HttpStatusCode.NotFound, "Unknown saga type")]
  public async Task A_start_that_cannot_be_made_answers_a_problem(string url, string name, HttpStatusCode status, string title)
  {
    await using var app = await StartAppAsync();

    var response = await StartAsync(app.GetTestClient(), url, name);

    Assert.Equal(status, response.StatusCode);
    Assert.Equal(title, (await ReadAsync(response)).GetProperty("title").GetString());
  }

  [Fact]
  public async Task A_saga_and_its_history_can_be_read_with_enums_as_strings()
  {
    await using var app = await StartAppAsync();
    var client = app.GetTestClient();
    var url = (await ReadAsync(await StartAsync(client, "/sagas/order", "first"))).GetProperty("statusUrl").GetString();

    var saga = await client.GetFromJsonAsync<JsonElement>(url, Token);
    var history = await client.GetFromJsonAsync<JsonElement>($"{url}/history", Token);

    Assert.Equal("Pending", saga.GetProperty("status").GetString());
    Assert.Equal("first", saga.GetProperty("data").GetProperty("name").GetString());
    Assert.Equal("Created", history[0].GetProperty("eventType").GetString());
  }

  [Fact]
  public async Task A_cancellation_answers_202_and_can_be_repeated()
  {
    await using var app = await StartAppAsync();
    var client = app.GetTestClient();
    var url = (await ReadAsync(await StartAsync(client, "/sagas/order", "first"))).GetProperty("statusUrl").GetString();

    var first = await client.PostAsync($"{url}/cancel", null, Token);
    var second = await client.PostAsync($"{url}/cancel", null, Token);

    Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
    Assert.Equal(url, first.Headers.Location?.OriginalString);
    Assert.Equal("Requested", (await ReadAsync(first)).GetProperty("result").GetString());
    Assert.Equal("AlreadyRequested", (await ReadAsync(second)).GetProperty("result").GetString());
  }

  [Theory]
  [InlineData("GET", $"/sagas/{Missing}")]
  [InlineData("GET", $"/sagas/{Missing}/history")]
  [InlineData("POST", $"/sagas/{Missing}/cancel")]
  public async Task A_missing_saga_answers_404(string method, string url)
  {
    await using var app = await StartAppAsync();
    using var request = new HttpRequestMessage(new HttpMethod(method), url);

    var response = await app.GetTestClient().SendAsync(request, Token);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }

  [Fact]
  public async Task The_status_url_includes_the_path_base()
  {
    await using var app = await StartAppAsync(pathBase: "/orchestrator");
    var client = app.GetTestClient();

    var start = await StartAsync(client, "/orchestrator/sagas/order", "first");
    var body = await ReadAsync(start);
    var url = $"/orchestrator/sagas/{body.GetProperty("sagaId").GetGuid()}";
    var cancel = await client.PostAsync($"{url}/cancel", null, Token);

    Assert.Equal(url, body.GetProperty("statusUrl").GetString());
    Assert.Equal(url, start.Headers.Location?.OriginalString);
    Assert.Equal(url, cancel.Headers.Location?.OriginalString);
    Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url, Token)).StatusCode);
  }

  [Fact]
  public async Task Conventions_on_the_returned_group_apply_to_every_endpoint()
  {
    await using var app = await StartAppAsync(configureGroup: group => group.AddEndpointFilter((_, _) =>
      ValueTask.FromResult<object?>(Results.StatusCode(StatusCodes.Status403Forbidden))));
    var client = app.GetTestClient();

    Assert.Equal(HttpStatusCode.Forbidden, (await StartAsync(client, "/sagas/order", "first")).StatusCode);
    Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/sagas/{Missing}", Token)).StatusCode);
    Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/sagas/{Missing}/history", Token)).StatusCode);
    Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/sagas/{Missing}/cancel", null, Token)).StatusCode);
  }

  [Fact]
  public async Task Mapping_without_AddApi_fails_with_how_to_fix_it()
  {
    var builder = WebApplication.CreateSlimBuilder();
    builder.Services.AddSagaOrchestrator();
    await using var app = builder.Build();

    var error = Assert.Throws<InvalidOperationException>(() => app.MapSagaEndpoints());

    Assert.Contains("AddApi()", error.Message);
  }

  private static async Task<WebApplication> StartAppAsync(
    bool singleInstance = false,
    string? pathBase = null,
    Action<RouteGroupBuilder>? configureGroup = null)
  {
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseTestServer();
    builder.Services.AddSagaOrchestrator(options => options.WorkerEnabled = false)
      .AddSaga<OrderSaga, OrderData>("order", saga => saga.SingleInstance = singleInstance)
      .UseInMemoryStore()
      .AddApi();

    var app = builder.Build();

    if (pathBase is not null)
    {
      app.UsePathBase(pathBase);
      app.UseRouting();
    }

    var group = app.MapSagaEndpoints();
    configureGroup?.Invoke(group);
    await app.StartAsync(Token);

    return app;
  }

  private static Task<HttpResponseMessage> StartAsync(HttpClient client, string url, string name, string? correlationId = null) =>
    client.PostAsJsonAsync(url, new { data = new { name }, correlationId }, Token);

  private static Task<JsonElement> ReadAsync(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>(Token);
}
