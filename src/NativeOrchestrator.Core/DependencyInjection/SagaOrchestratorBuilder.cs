using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace NativeOrchestrator;

/// <summary>Adds sagas, a store and customisations to the orchestrator. Returned by <c>AddSagaOrchestrator</c>.</summary>
public sealed class SagaOrchestratorBuilder
{
  private const int MaxSagaNameLength = 100;

  private readonly IConfiguration? _configuration;
  private readonly HashSet<string> _sagaNames = [with(StringComparer.Ordinal)];
  private readonly HashSet<string> _scheduleNames = [with(StringComparer.Ordinal)];
  private bool _maintenanceAdded;

  internal SagaOrchestratorBuilder(IServiceCollection services, IConfiguration? configuration)
  {
    Services = services;
    _configuration = configuration;
  }

  /// <summary>The service collection, for store packages that extend the builder.</summary>
  public IServiceCollection Services { get; }

  /// <summary>Registers a saga type.</summary>
  /// <typeparam name="TSaga">The saga class.</typeparam>
  /// <typeparam name="TData">The saga's data.</typeparam>
  /// <param name="name">
  /// The saga type name: stored with every saga, used in the API and as the configuration key (<c>Sagas:{name}</c>).
  /// Keep it stable once sagas are running. Defaults to the class name without a <c>Saga</c> suffix.
  /// </param>
  /// <param name="configure">Sets the saga's options in code. Configuration overrides them.</param>
  public SagaOrchestratorBuilder AddSaga<TSaga, TData>(string? name = null, Action<SagaOptions>? configure = null)
    where TSaga : Saga<TData>
    where TData : class
  {
    name ??= DefaultName(typeof(TSaga));
    if (string.IsNullOrWhiteSpace(name) || name.Length > MaxSagaNameLength)
      throw new ArgumentException($"Saga names must be 1 to {MaxSagaNameLength} characters ('{name}').", nameof(name));

    if (!_sagaNames.Add(name))
      throw new InvalidOperationException($"A saga named '{name}' is already registered. Pass a different name to AddSaga.");

    var options = Services.AddOptions<SagaOptions>(name);
    if (configure is not null)
      options.Configure(configure);
    if (_configuration is not null)
      options.Bind(_configuration.GetSection("Sagas").GetSection(name));

    options.ValidateOnStart();

    Services.AddSingleton(new SagaRegistration(name, typeof(TSaga), services => new SagaRuntime<TSaga, TData>(name, services)));

    return this;
  }

  /// <summary>
  /// Starts a saga on a CRON schedule. Every instance with the worker enabled runs the schedule; each occurrence starts
  /// one saga, whichever instance gets there first. If the saga is <see cref="SagaOptions.SingleInstance"/> and one is
  /// still active, the occurrence is skipped and stored as a <see cref="SagaStatus.Skipped"/> saga.
  /// </summary>
  /// <typeparam name="TData">The saga's data type. It must match the saga's.</typeparam>
  /// <param name="name">
  /// The schedule's name: part of each occurrence's correlation ID and the configuration key (<c>Schedules:{name}</c>).
  /// Keep it stable, or a running occurrence can start twice.
  /// </param>
  /// <param name="sagaType">The registered saga type name to start.</param>
  /// <param name="cron">
  /// When to start it: five fields (<c>minute hour day-of-month month day-of-week</c>), six with seconds first, or a
  /// macro such as <c>@daily</c>. Read in UTC unless <see cref="SagaScheduleOptions.TimeZone"/> is set.
  /// </param>
  /// <param name="data">Creates the saga's data for an occurrence. It goes through the saga's <c>Validate</c>.</param>
  /// <param name="configure">Sets the schedule's options in code. Configuration overrides them.</param>
  public SagaOrchestratorBuilder AddSchedule<TData>(
    string name,
    string sagaType,
    string cron,
    Func<ScheduledOccurrence, TData> data,
    Action<SagaScheduleOptions>? configure = null)
    where TData : class
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaType);
    ArgumentException.ThrowIfNullOrWhiteSpace(cron);
    ArgumentNullException.ThrowIfNull(data);

    if (name.Length > MaxSagaNameLength)
      throw new ArgumentException($"Schedule names must be 1 to {MaxSagaNameLength} characters ('{name}').", nameof(name));

    if (!_scheduleNames.Add(name))
      throw new InvalidOperationException($"A schedule named '{name}' is already registered. Pass a different name to AddSchedule.");

    var options = Services.AddOptions<SagaScheduleOptions>(name).Configure(o => o.Cron = cron);

    if (configure is not null)
      options.Configure(configure);

    if (_configuration is not null)
      options.Bind(_configuration.GetSection("Schedules").GetSection(name));

    options.ValidateOnStart();

    Services.AddSingleton(new SagaScheduleRegistration(name, sagaType, typeof(TData), occurrence => data(occurrence)));

    return this;
  }

  /// <summary>
  /// Adds maintenance: on a CRON schedule, deletes sagas that finished more than <paramref name="retentionDays"/> days
  /// ago, with their steps and history. Every instance with the worker enabled runs the schedule, but each occurrence
  /// runs on one instance only, which leases it in the store. Active sagas are never deleted, nor failed ones unless
  /// <see cref="SagaMaintenanceOptions.IncludeFailed"/> is on. The store must implement <see cref="ISagaMaintenanceStore"/>.
  /// </summary>
  /// <param name="retentionDays">
  /// How many days a finished saga is kept, counted from when it finished. At least 1, and longer than every schedule's
  /// <see cref="SagaScheduleOptions.MisfireThreshold"/>.
  /// </param>
  /// <param name="cron">
  /// When to run: five fields (<c>minute hour day-of-month month day-of-week</c>), six with seconds first, or a macro
  /// such as <c>@daily</c>. Read in UTC unless <see cref="SagaMaintenanceOptions.TimeZone"/> is set. Defaults to every
  /// day at 03:00.
  /// </param>
  /// <param name="configure">Sets further options in code. Configuration (<c>Maintenance</c>) overrides them.</param>
  public SagaOrchestratorBuilder AddMaintenance(
    int retentionDays,
    string cron = SagaMaintenanceOptions.DefaultCron,
    Action<SagaMaintenanceOptions>? configure = null)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(retentionDays, 1);
    ArgumentException.ThrowIfNullOrWhiteSpace(cron);

    if (_maintenanceAdded)
      throw new InvalidOperationException("Maintenance is already added. Call AddMaintenance once, with every option.");

    _maintenanceAdded = true;

    var options = Services.AddOptions<SagaMaintenanceOptions>().Configure(o =>
    {
      o.RetentionDays = retentionDays;
      o.Cron = cron;
    });

    if (configure is not null)
      options.Configure(configure);

    if (_configuration is not null)
      options.Bind(_configuration.GetSection("Maintenance"));

    options.ValidateOnStart();

    Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SagaMaintenanceOptions>, SagaMaintenanceOptionsValidator>());
    Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaMaintenanceTask, PurgeFinishedSagasTask>());
    Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SagaMaintenanceService>());

    return this;
  }

  /// <summary>
  /// Uses a store that implements both <see cref="ISagaRepository"/> and <see cref="ISagaWorkQueue"/>, as a singleton.
  /// If it also implements <see cref="ISagaMaintenanceStore"/>, it is used for maintenance too.
  /// </summary>
  /// <typeparam name="TStore">The store.</typeparam>
  public SagaOrchestratorBuilder UseStore<TStore>()
    where TStore : class, ISagaRepository, ISagaWorkQueue
  {
    Services.RemoveAll<ISagaRepository>();
    Services.RemoveAll<ISagaWorkQueue>();
    Services.RemoveAll<ISagaMaintenanceStore>();
    Services.TryAddSingleton<TStore>();
    Services.AddSingleton<ISagaRepository>(services => services.GetRequiredService<TStore>());
    Services.AddSingleton<ISagaWorkQueue>(services => services.GetRequiredService<TStore>());

    if (typeof(ISagaMaintenanceStore).IsAssignableFrom(typeof(TStore)))
      Services.AddSingleton(services => (ISagaMaintenanceStore)services.GetRequiredService<TStore>());

    return this;
  }

  /// <summary>Adds a lifecycle observer, as a singleton.</summary>
  /// <typeparam name="TObserver">The observer.</typeparam>
  public SagaOrchestratorBuilder AddObserver<TObserver>()
    where TObserver : class, ISagaLifecycleObserver
  {
    Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaLifecycleObserver, TObserver>());
    return this;
  }

  /// <summary>Replaces the retry policy, as a singleton.</summary>
  /// <typeparam name="TPolicy">The policy.</typeparam>
  public SagaOrchestratorBuilder UseRetryPolicy<TPolicy>()
    where TPolicy : class, IRetryPolicy
  {
    Services.RemoveAll<IRetryPolicy>();
    Services.AddSingleton<IRetryPolicy, TPolicy>();

    return this;
  }

  /// <summary>Replaces the backoff strategy, as a singleton.</summary>
  /// <typeparam name="TStrategy">The strategy.</typeparam>
  public SagaOrchestratorBuilder UseBackoffStrategy<TStrategy>()
    where TStrategy : class, IBackoffStrategy
  {
    Services.RemoveAll<IBackoffStrategy>();
    Services.AddSingleton<IBackoffStrategy, TStrategy>();

    return this;
  }

  /// <summary>Replaces the serializer, as a singleton.</summary>
  /// <typeparam name="TSerializer">The serializer.</typeparam>
  public SagaOrchestratorBuilder UseSerializer<TSerializer>()
    where TSerializer : class, ISagaSerializer
  {
    Services.RemoveAll<ISagaSerializer>();
    Services.AddSingleton<ISagaSerializer, TSerializer>();

    return this;
  }

  /// <summary>
  /// Configures the default serializer's options, for example to add a source-generated context:
  /// <c>o => o.TypeInfoResolverChain.Insert(0, MyJsonContext.Default)</c>.
  /// </summary>
  /// <param name="configure">Changes the options.</param>
  public SagaOrchestratorBuilder ConfigureSerializer(Action<JsonSerializerOptions> configure)
  {
    ArgumentNullException.ThrowIfNull(configure);

    Services.Configure<SagaSerializerOptions>(options => configure(options.SerializerOptions));

    return this;
  }

  private static string DefaultName(Type sagaType)
  {
    const string suffix = "Saga";

    var name = sagaType.Name;

    return name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
  }
}
