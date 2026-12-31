using System.Text.Json.Serialization;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Source-generated <see cref="System.Text.Json"/> serializer context for control-plane HTTP DTOs.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ControlPlaneErrorDto))]
[JsonSerializable(typeof(StatusResponseDto))]
[JsonSerializable(typeof(WorkspacesResponseDto))]
[JsonSerializable(typeof(WorkspaceDetailDto))]
[JsonSerializable(typeof(TasksResponseDto))]
[JsonSerializable(typeof(TaskDetailDto))]
[JsonSerializable(typeof(TaskLogsResponseDto))]
[JsonSerializable(typeof(TaskDiffResponseDto))]
[JsonSerializable(typeof(TaskConversationsResponseDto))]
[JsonSerializable(typeof(DoctorResponseDto))]
internal sealed partial class ControlPlaneJsonContext : JsonSerializerContext
{
}
