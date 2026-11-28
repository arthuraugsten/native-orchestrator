using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace NativeOrchestrator.Api;

/// <summary>The body of <c>POST /sagas/{sagaType}</c>.</summary>
/// <param name="Data">The saga's input data.</param>
/// <param name="CorrelationId">Optional. Starting again with the same value returns the existing saga instead of a new one.</param>
public sealed record StartSagaRequest(JsonElement Data, string? CorrelationId);

/// <summary>The answer to <c>POST /sagas/{sagaType}</c>.</summary>
/// <param name="SagaId">The saga's identifier, or the existing saga's if none was created.</param>
/// <param name="Created">Whether a new saga was created.</param>
/// <param name="Outcome">
/// <see cref="SagaStartOutcome.Duplicate"/> if the correlation ID was already used; <see cref="SagaStartOutcome.AlreadyRunning"/>
/// if the saga type is single-instance and one is active.
/// </param>
/// <param name="StatusUrl">Where to read the saga's status.</param>
public sealed record StartSagaResponse(Guid SagaId, bool Created, SagaStartOutcome Outcome, string StatusUrl);

/// <summary>The answer to <c>POST /sagas/{id}/cancel</c>.</summary>
/// <param name="SagaId">The saga's identifier.</param>
/// <param name="Result">What happened.</param>
public sealed record CancelSagaResponse(Guid SagaId, CancellationRequestResult Result);

/// <summary>The handlers that start, read and cancel sagas. Callers poll the status URL until the saga finishes.</summary>
internal static class SagaEndpoints
{
  private const string Route = "/sagas";

  public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints)
  {
    var sagas = endpoints.MapGroup(Route).WithTags("Sagas");

    sagas.MapPost("/{sagaType}", StartAsync).WithName("StartSaga");
    sagas.MapGet("/{id:guid}", GetAsync).WithName("GetSaga");
    sagas.MapGet("/{id:guid}/history", GetHistoryAsync).WithName("GetSagaHistory");
    sagas.MapPost("/{id:guid}/cancel", CancelAsync).WithName("CancelSaga");

    return sagas;
  }

  private static async Task<Results<Accepted<StartSagaResponse>, Conflict<StartSagaResponse>, ProblemHttpResult>> StartAsync(
    string sagaType,
    StartSagaRequest request,
    ISagaClient client,
    HttpRequest httpRequest,
    CancellationToken cancellationToken)
  {
    try
    {
      var result = await client.StartAsync(sagaType, request.Data, request.CorrelationId, cancellationToken).ConfigureAwait(false);
      var statusUrl = StatusUrl(httpRequest, result.SagaId);
      var response = new StartSagaResponse(result.SagaId, result.Created, result.Outcome, statusUrl);

      // A single-instance saga is already running: nothing was started with this request's data.
      if (result.Outcome == SagaStartOutcome.AlreadyRunning)
        return TypedResults.Conflict(response);

      return TypedResults.Accepted(statusUrl, response);
    }
    catch (UnknownSagaTypeException ex)
    {
      return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound, title: "Unknown saga type");
    }
    catch (ArgumentException ex)
    {
      return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest, title: "Invalid saga data");
    }
  }

  private static async Task<Results<Ok<SagaSnapshot>, NotFound>> GetAsync(Guid id, ISagaClient client, CancellationToken cancellationToken)
  {
    var saga = await client.GetAsync(id, cancellationToken).ConfigureAwait(false);

    return saga is null ? TypedResults.NotFound() : TypedResults.Ok(saga);
  }

  private static async Task<Results<Ok<IReadOnlyList<SagaHistoryEntry>>, NotFound>> GetHistoryAsync(
    Guid id,
    ISagaClient client,
    CancellationToken cancellationToken)
  {
    var history = await client.GetHistoryAsync(id, cancellationToken).ConfigureAwait(false);

    return history.Count == 0 ? TypedResults.NotFound() : TypedResults.Ok(history);
  }

  private static async Task<Results<Accepted<CancelSagaResponse>, Conflict<CancelSagaResponse>, NotFound>> CancelAsync(
    Guid id,
    ISagaClient client,
    HttpRequest httpRequest,
    CancellationToken cancellationToken)
  {
    var result = await client.CancelAsync(id, cancellationToken).ConfigureAwait(false);
    var response = new CancelSagaResponse(id, result);

    return result switch
    {
      CancellationRequestResult.NotFound => TypedResults.NotFound(),
      CancellationRequestResult.NotCancellable => TypedResults.Conflict(response),
      _ => TypedResults.Accepted(StatusUrl(httpRequest, id), response),
    };
  }

  // The path base is where the host serves the app, for example "/orchestrator"; it is empty at the root.
  private static string StatusUrl(HttpRequest httpRequest, Guid id) => httpRequest.PathBase.Add($"{Route}/{id}");
}
