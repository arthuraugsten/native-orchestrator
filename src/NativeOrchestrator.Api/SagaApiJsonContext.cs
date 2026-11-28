using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeOrchestrator.Api;

/// <summary>Source-generated JSON for the API bodies. Enums are written as strings.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(StartSagaRequest))]
[JsonSerializable(typeof(StartSagaResponse))]
[JsonSerializable(typeof(CancelSagaResponse))]
[JsonSerializable(typeof(SagaSnapshot))]
[JsonSerializable(typeof(IReadOnlyList<SagaHistoryEntry>))]
internal sealed partial class SagaApiJsonContext : JsonSerializerContext;
