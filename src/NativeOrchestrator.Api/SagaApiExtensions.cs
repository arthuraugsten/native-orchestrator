using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NativeOrchestrator.Api;

namespace NativeOrchestrator;

/// <summary>Adds the HTTP API that manages sagas: its services on the builder, its endpoints on the application.</summary>
public static class SagaApiExtensions
{
  /// <summary>Adds what the saga endpoints need. Map them on the built application with <see cref="MapSagaEndpoints"/>.</summary>
  /// <param name="builder">The builder returned by <c>AddSagaOrchestrator</c>.</param>
  public static SagaOrchestratorBuilder AddApi(this SagaOrchestratorBuilder builder)
  {
    ArgumentNullException.ThrowIfNull(builder);

    builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<JsonOptions>, SagaApiJsonOptionsSetup>());

    return builder;
  }

  /// <summary>
  /// Maps the endpoints that start (<c>POST /{sagaType}</c>), read (<c>GET /{id}</c>, <c>GET /{id}/history</c>) and
  /// cancel (<c>POST /{id}/cancel</c>) sagas, under <c>/sagas</c>. Call it once.
  /// </summary>
  /// <param name="endpoints">
  /// The application. Status URLs are the request's path base plus <c>/sagas/{id}</c>, so don't map inside another group.
  /// </param>
  /// <returns>
  /// The endpoints' group, to add conventions to all of them. They are open to anyone by default: secure them with
  /// <c>RequireAuthorization</c>, for example.
  /// </returns>
  /// <exception cref="InvalidOperationException"><see cref="AddApi"/> wasn't called.</exception>
  public static RouteGroupBuilder MapSagaEndpoints(this IEndpointRouteBuilder endpoints)
  {
    ArgumentNullException.ThrowIfNull(endpoints);

    if (!endpoints.ServiceProvider.GetServices<IConfigureOptions<JsonOptions>>().OfType<SagaApiJsonOptionsSetup>().Any())
      throw new InvalidOperationException("The saga API's services are missing. Call AddApi() on the builder returned by AddSagaOrchestrator.");

    return SagaEndpoints.Map(endpoints);
  }
}
