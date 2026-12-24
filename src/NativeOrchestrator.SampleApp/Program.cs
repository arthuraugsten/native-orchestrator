using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using NativeOrchestrator;
using NativeOrchestrator.SampleApp;
using NativeOrchestrator.SampleApp.ApiManagement;
using NativeOrchestrator.SampleApp.Observability;
using NativeOrchestrator.SampleApp.Sagas.Client;

const string ReadyTag = "ready";

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;

builder.Services.AddProblemDetails();

builder.Services.AddSagaOrchestrator(configuration.GetSection("SagaOrchestrator"))
  .AddSaga<ClientSaga, ClientSagaData>(ClientSaga.Name, saga =>
  {
    saga.SingleInstance = true;
    saga.FailedBlocksNewStarts = false;
  })
  .AddSchedule(ClientSaga.ScheduleName, ClientSaga.Name, "*/5 * * * *", occurrence => new ClientSagaData
  {
    RunName = $"client-{occurrence.ScheduledAtUtc:yyyyMMdd-HHmm}",
    ScheduledAtUtc = occurrence.ScheduledAtUtc,
  })
  .UseSqlServer(
    configuration.GetSection("SagaOrchestrator:SqlServer"),
    sql => sql.ConnectionString = configuration.GetConnectionString("Sagas") ?? "")
  .AddMaintenance(retentionDays: 30)
  .ConfigureSerializer(json => json.TypeInfoResolverChain.Insert(0, AppJsonContext.Default))
  .AddObserver<LoggingSagaObserver>()
  .AddApi();

builder.Services.AddApiManagement(configuration.GetSection("ApiManagement"));
// Readiness checks the saga database; liveness checks nothing, so a database outage takes instances out of the load
// balancer without restarting them.
builder.Services.AddHealthChecks().AddSqlServerSagaStore(tags: [ReadyTag]);

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapSagaEndpoints();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadyTag) });

app.Run();
