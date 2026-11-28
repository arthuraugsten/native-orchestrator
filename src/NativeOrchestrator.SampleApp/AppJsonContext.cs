using System.Text.Json;
using System.Text.Json.Serialization;
using NativeOrchestrator.SampleApp.Sagas.Client;

namespace NativeOrchestrator.SampleApp;

/// <summary>
/// Source-generated JSON for the app's saga data and step state (stored by the orchestrator). Add new types here.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClientSagaData))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
