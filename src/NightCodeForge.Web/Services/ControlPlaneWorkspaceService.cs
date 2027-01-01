using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Control-plane application service backing <c>POST /api/v1/workspaces/probe</c>,
/// <c>POST /api/v1/workspaces</c>, <c>PATCH /api/v1/workspaces/{id}</c>, and <c>DELETE /api/v1/workspaces/{id}</c>.
/// </summary>
public interface IControlPlaneWorkspaceService
{
    Task<ControlPlaneWorkspaceProbeResponse> ProbeAsync(ControlPlaneWorkspaceProbeRequest request, CancellationToken cancellationToken);
    Task<ControlPlaneWorkspaceDetailDto> CreateAsync(ControlPlaneCreateWorkspaceRequest request, CancellationToken cancellationToken);
    Task<ControlPlaneWorkspaceDetailDto> UpdateAsync(int workspaceId, ControlPlaneUpdateWorkspaceRequest request, CancellationToken cancellationToken);
    Task<ControlPlaneRemoveWorkspaceResponse> RemoveAsync(int workspaceId, CancellationToken cancellationToken);
}

public sealed class ControlPlaneWorkspaceService : IControlPlaneWorkspaceService
{
    private readonly IWorkspaceProvisioningService _provisioningService;
    private readonly IWorkspaceLifecycleService _lifecycleService;
    private readonly IControlPlaneQueryService _queryService;
    private readonly ISecretRedactor _secretRedactor;
    private readonly ControlPlaneGitHubSettingsFacade _gitHubFacade;

    public ControlPlaneWorkspaceService(
        IWorkspaceProvisioningService provisioningService,
        IWorkspaceLifecycleService lifecycleService,
        IControlPlaneQueryService queryService,
        ISecretRedactor secretRedactor,
        ControlPlaneGitHubSettingsFacade gitHubFacade)
    {
        _provisioningService = provisioningService ?? throw new ArgumentNullException(nameof(provisioningService));
        _lifecycleService = lifecycleService ?? throw new ArgumentNullException(nameof(lifecycleService));
        _queryService = queryService ?? throw new ArgumentNullException(nameof(queryService));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _gitHubFacade = gitHubFacade ?? throw new ArgumentNullException(nameof(gitHubFacade));
    }

    public async Task<ControlPlaneWorkspaceProbeResponse> ProbeAsync(
        ControlPlaneWorkspaceProbeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var canonicalPath = WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(request.Path);

        var result = await _provisioningService.ProbeRepositoryAsync(canonicalPath, cancellationToken);
        var sanitizedRemotes = (result.RemoteUrls ?? Array.Empty<string>())
            .Select(u => _secretRedactor.Redact(GitCredentialRedactor.Redact(u)) ?? string.Empty)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new ControlPlaneWorkspaceProbeResponse(
            Exists: result.Exists,
            IsGitRepository: result.IsGitRepository,
            CanonicalPath: result.CanonicalPath ?? canonicalPath,
            SuggestedName: result.SuggestedName,
            AvailableBranches: result.AvailableBranches,
            DetectedBaseBranch: result.DetectedBaseBranch,
            DetectedTechStack: result.DetectedTechStack,
            RemoteUrls: sanitizedRemotes,
            HasAgentsMarkdown: result.HasAgentsMarkdown,
            HasUnbornHead: result.HasUnbornHead,
            WarningMessage: RedactDiagnostic(result.WarningMessage),
            LineEndingRecommendation: RedactDiagnostic(result.LineEndingRecommendation),
            HasSubmodules: result.HasSubmodules,
            SubmoduleCount: result.SubmoduleCount,
            UninitializedSubmoduleCount: result.UninitializedSubmoduleCount,
            DirtySubmoduleCount: result.DirtySubmoduleCount,
            SubmoduleWarning: RedactDiagnostic(result.SubmoduleWarning),
            OriginRemoteUrl: RedactDiagnostic(result.OriginRemoteUrl));
    }

    private string? RedactDiagnostic(string? value) =>
        value == null ? null : _secretRedactor.Redact(GitCredentialRedactor.Redact(value));

    public async Task<ControlPlaneWorkspaceDetailDto> CreateAsync(
        ControlPlaneCreateWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Validate optional GitHub payload BEFORE ProvisionWorkspaceAsync so invalid settings return 400 with no orphan workspace.
        GitHubIntegrationSettings? validatedGitHub = null;
        if (request.GitHub.HasValue &&
            request.GitHub.Value.ValueKind is not System.Text.Json.JsonValueKind.Null and not System.Text.Json.JsonValueKind.Undefined)
        {
            validatedGitHub = _gitHubFacade.ValidateForCreate(request.GitHub.Value);
        }

        var canonicalPath = WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(request.Path);
        if (!Directory.Exists(canonicalPath))
        {
            throw new ArgumentException($"Repository directory '{canonicalPath}' does not exist.", nameof(request));
        }

        var probe = await _provisioningService.ProbeRepositoryAsync(canonicalPath, cancellationToken);
        if (!probe.IsGitRepository)
        {
            if (!request.InitGit)
            {
                throw new ArgumentException(
                    $"Directory '{canonicalPath}' is not a Git repository. Pass initGit: true to initialize one.",
                    nameof(request));
            }

            var initialized = await _provisioningService.InitializeGitRepositoryAsync(canonicalPath, cancellationToken);
            if (!initialized)
            {
                throw new InvalidOperationException($"Failed to initialize a Git repository at '{canonicalPath}'.");
            }

            probe = await _provisioningService.ProbeRepositoryAsync(canonicalPath, cancellationToken);
        }
        else if (probe.HasUnbornHead && request.InitGit)
        {
            var initialized = await _provisioningService.InitializeGitRepositoryAsync(canonicalPath, cancellationToken);
            if (!initialized)
            {
                throw new InvalidOperationException($"Failed to create an initial commit in '{canonicalPath}'.");
            }

            probe = await _provisioningService.ProbeRepositoryAsync(canonicalPath, cancellationToken);
        }

        var name = !string.IsNullOrWhiteSpace(request.Name)
            ? request.Name.Trim()
            : (probe.SuggestedName ?? Path.GetFileName(canonicalPath));

        if (string.IsNullOrWhiteSpace(name) ||
            name.Length < WorkspaceCreationModel.MinNameLength ||
            name.Length > WorkspaceCreationModel.MaxNameLength)
        {
            throw new ArgumentException(
                $"Workspace name must be between {WorkspaceCreationModel.MinNameLength} and {WorkspaceCreationModel.MaxNameLength} characters.",
                nameof(request));
        }

        var executionMode = ParseExecutionMode(request.ExecutionMode) ?? ExecutionMode.ContainerSandbox;
        var buildTimeout = request.BuildTimeoutSeconds ?? WorkspaceCreationModel.DefaultTimeoutSeconds;
        var testTimeout = request.TestTimeoutSeconds ?? WorkspaceCreationModel.DefaultTimeoutSeconds;
        ValidateTimeout(buildTimeout, nameof(request.BuildTimeoutSeconds));
        ValidateTimeout(testTimeout, nameof(request.TestTimeoutSeconds));

        var baseBranch = !string.IsNullOrWhiteSpace(request.DefaultBaseBranch)
            ? request.DefaultBaseBranch.Trim()
            : (string.IsNullOrWhiteSpace(probe.DetectedBaseBranch) ? "main" : probe.DetectedBaseBranch);

        var hasCapabilityOverrides =
            request.IncludePlaywrightDeps.HasValue ||
            request.IncludeAndroidSdk.HasValue ||
            request.DotnetWorkloads is not null;

        var workloadsText = request.DotnetWorkloads is { Count: > 0 }
            ? string.Join(", ", request.DotnetWorkloads.Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()))
            : string.Empty;

        var model = new WorkspaceCreationModel
        {
            Name = name,
            Emoji = request.Emoji,
            ColorCode = request.ColorCode,
            RepositoryPath = canonicalPath,
            DefaultBaseBranch = baseBranch,
            ExecutionMode = executionMode,
            ContainerImage = request.ContainerImage,
            IncludePlaywrightDeps = request.IncludePlaywrightDeps ?? false,
            IncludeAndroidSdk = request.IncludeAndroidSdk ?? false,
            DotnetWorkloadsText = workloadsText,
            HasContainerCapabilityOverrides = hasCapabilityOverrides,
            WslDistribution = request.WslDistribution,
            BuildTimeoutSeconds = buildTimeout,
            TestTimeoutSeconds = testTimeout,
            UseDedicatedAgentProfiles = request.UseDedicatedAgentProfiles,
            DedicatedModelName = request.DedicatedModelName,
            ConfigureCrossPlatformHygiene = request.ConfigureCrossPlatformHygiene,
            GitHubSettings = validatedGitHub
        };

        var workspace = await _provisioningService.ProvisionWorkspaceAsync(model, progress: null, cancellationToken);
        if (workspace.GitHubSettings?.Enabled == true)
        {
            _gitHubFacade.SynchronizeWorkspaceRecurringJobs(workspace);
        }

        var detail = await _queryService.GetWorkspaceByIdAsync(workspace.Id, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspace.Id);
        return detail;
    }

    public async Task<ControlPlaneWorkspaceDetailDto> UpdateAsync(
        int workspaceId,
        ControlPlaneUpdateWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var parsedMode = ParseExecutionMode(request.ExecutionMode);
        var updateRequest = new WorkspaceUpdateRequest(
            Name: request.Name,
            Emoji: request.Emoji,
            ColorCode: request.ColorCode,
            RepositoryPath: request.Path,
            DefaultBaseBranch: request.DefaultBaseBranch,
            ExecutionMode: parsedMode,
            ContainerImage: request.ContainerImage,
            WslDistribution: request.WslDistribution,
            BuildTimeoutSeconds: request.BuildTimeoutSeconds,
            TestTimeoutSeconds: request.TestTimeoutSeconds);

        var updated = await _lifecycleService.UpdateWorkspaceAsync(workspaceId, updateRequest, cancellationToken);
        var detail = await _queryService.GetWorkspaceByIdAsync(updated.Id, cancellationToken)
            ?? throw new WorkspaceNotFoundException(updated.Id);
        return detail;
    }

    public async Task<ControlPlaneRemoveWorkspaceResponse> RemoveAsync(
        int workspaceId,
        CancellationToken cancellationToken)
    {
        await _lifecycleService.RemoveWorkspaceAsync(workspaceId, cancellationToken);
        return new ControlPlaneRemoveWorkspaceResponse(
            WorkspaceId: workspaceId,
            Removed: true,
            Message: $"Workspace #{workspaceId} removed from NightCodeForge. Host repository directory was not modified.");
    }

    private static ExecutionMode? ParseExecutionMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var normalized = raw.Trim().ToLowerInvariant();
        return normalized switch
        {
            "container" or "containersandbox" => ExecutionMode.ContainerSandbox,
            "wsl" or "wsldirect" => ExecutionMode.WslDirect,
            "host" or "barehost" => ExecutionMode.BareHost,
            _ => throw new ArgumentException($"Invalid executionMode '{raw}'. Expected 'container', 'wsl', or 'host'.")
        };
    }

    private static void ValidateTimeout(int seconds, string parameterName)
    {
        if (seconds < WorkspaceCreationModel.MinTimeoutSeconds ||
            seconds > WorkspaceCreationModel.MaxTimeoutSeconds)
        {
            throw new ArgumentException(
                $"{parameterName} must be between {WorkspaceCreationModel.MinTimeoutSeconds} and {WorkspaceCreationModel.MaxTimeoutSeconds} seconds.",
                parameterName);
        }
    }
}
