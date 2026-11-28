using System.Text.Json;
using System.Text.Json.Serialization;
using NativeOrchestrator.App.Sagas.Client;

namespace NativeOrchestrator.App;

/// <summary>
/// Source-generated JSON for the app's saga data and step state (stored by the orchestrator). Add new types here.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClientSagaData))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
