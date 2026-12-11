using NativeOrchestrator;
using NativeOrchestrator.SampleApp;
using NativeOrchestrator.SampleApp.ApiManagement;
using NativeOrchestrator.SampleApp.Observability;
using NativeOrchestrator.SampleApp.Sagas.Client;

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
builder.Services.AddHealthChecks().AddSqlServerSagaStore();

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapSagaEndpoints();
app.MapHealthChecks("/health");

app.Run();
