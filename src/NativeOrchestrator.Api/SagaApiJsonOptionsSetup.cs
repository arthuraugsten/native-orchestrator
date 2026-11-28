using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace NativeOrchestrator.Api;

/// <summary>Adds the API bodies' JSON to the host's HTTP JSON options. Its registration also shows that <c>AddApi</c> ran.</summary>
internal sealed class SagaApiJsonOptionsSetup : IConfigureOptions<JsonOptions>
{
  public void Configure(JsonOptions options) => options.SerializerOptions.TypeInfoResolverChain.Insert(0, SagaApiJsonContext.Default);
}
