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
[JsonSerializable(typeof(EmptyRequestDto))]
[JsonSerializable(typeof(SyncTasksResponseDto))]
[JsonSerializable(typeof(PromoteTaskRequestDto))]
[JsonSerializable(typeof(PromoteBatchRequestDto))]
[JsonSerializable(typeof(PromoteResponseDto))]
[JsonSerializable(typeof(ReasonRequestDto))]
[JsonSerializable(typeof(DemoteTaskRequestDto))]
[JsonSerializable(typeof(DemoteTaskResponseDto))]
[JsonSerializable(typeof(AnswerEntryDto))]
[JsonSerializable(typeof(List<AnswerEntryDto>))]
[JsonSerializable(typeof(AnswerTaskRequestDto))]
[JsonSerializable(typeof(RequestChangesRequestDto))]
[JsonSerializable(typeof(ApproveTaskRequestDto))]
[JsonSerializable(typeof(ApproveTaskResponseDto))]
[JsonSerializable(typeof(RetryStageRequestDto))]
[JsonSerializable(typeof(RestartTaskRequestDto))]
[JsonSerializable(typeof(TaskMutationResponseDto))]
[JsonSerializable(typeof(PurgeGitLocksRequestDto))]
[JsonSerializable(typeof(PurgeGitLocksResponseDto))]
[JsonSerializable(typeof(RecreateContainerRequestDto))]
[JsonSerializable(typeof(RecreateContainerResponseDto))]
[JsonSerializable(typeof(ResetRouterAffinityRequestDto))]
[JsonSerializable(typeof(ResetRouterAffinityResponseDto))]
[JsonSerializable(typeof(OperationsRequestDto))]
[JsonSerializable(typeof(OperationsResponseDto))]
[JsonSerializable(typeof(WorkspaceProbeRequestDto))]
[JsonSerializable(typeof(WorkspaceProbeResponseDto))]
[JsonSerializable(typeof(CreateWorkspaceRequestDto))]
[JsonSerializable(typeof(UpdateWorkspaceRequestDto))]
[JsonSerializable(typeof(RemoveWorkspaceResponseDto))]
[JsonSerializable(typeof(SettingsResponseDto))]
[JsonSerializable(typeof(MemoryEntryDto))]
[JsonSerializable(typeof(MemoryBudgetDto))]
[JsonSerializable(typeof(MemoryListResponseDto))]
[JsonSerializable(typeof(MemoryFileResponseDto))]
[JsonSerializable(typeof(SetMemoryRequestDto))]
[JsonSerializable(typeof(SetMemoryResponseDto))]
[JsonSerializable(typeof(DeleteMemoryResponseDto))]
internal sealed partial class ControlPlaneJsonContext : JsonSerializerContext
{
}
