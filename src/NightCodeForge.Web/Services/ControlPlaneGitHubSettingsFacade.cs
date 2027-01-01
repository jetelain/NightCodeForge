using System.Text.Json;
using System.Text.Json.Serialization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Cohesive facade grouping workspace GitHub integration settings read/write, connection status,
/// repository access probing, and creation-time validation/job sync so
/// <see cref="ControlPlaneSettingsService"/> and <see cref="WorkspaceProvisioningService"/>
/// remain within the 10-parameter constructor ceiling.
/// </summary>
public sealed class ControlPlaneGitHubSettingsFacade
{
    private const string OriginRemoteIncompleteMessage =
        "GitHub repository owner and name are not configured for this workspace.";

    private static readonly JsonSerializerOptions EnumJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private readonly GitHubSettingsUiService _gitHubSettingsUiService;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ISecretRedactor _secretRedactor;

    public ControlPlaneGitHubSettingsFacade(
        GitHubSettingsUiService gitHubSettingsUiService,
        IWorkspaceRepository workspaceRepository,
        ISecretRedactor secretRedactor)
    {
        _gitHubSettingsUiService = gitHubSettingsUiService ?? throw new ArgumentNullException(nameof(gitHubSettingsUiService));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
    }

    public async Task<ControlPlaneSettingsResponse> GetWorkspaceGitHubAsync(
        int workspaceId,
        CancellationToken cancellationToken)
    {
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.GitHub,
            WorkspaceId: workspaceId,
            Settings: ToDto(workspace.GitHubSettings ?? new GitHubIntegrationSettings()));
    }

    public async Task<ControlPlaneSettingsResponse> PatchWorkspaceGitHubAsync(
        int workspaceId,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var updated = MergeAndValidate(workspace.GitHubSettings, patch);
        await _gitHubSettingsUiService.SaveSettingsAsync(workspaceId, updated, cancellationToken);

        var refreshed = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.GitHub,
            WorkspaceId: workspaceId,
            Settings: ToDto(refreshed.GitHubSettings ?? updated));
    }

    public GitHubIntegrationSettings ValidateForCreate(JsonElement payload) =>
        MergeAndValidate(baseline: null, payload);

    public void SynchronizeWorkspaceRecurringJobs(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _gitHubSettingsUiService.SynchronizeWorkspaceRecurringJobs(workspace);
    }

    public async Task<ControlPlaneGitHubStatusResponse> GetConnectionStatusAsync(CancellationToken cancellationToken)
    {
        var state = await _gitHubSettingsUiService.GetConnectionStateAsync(cancellationToken);
        return new ControlPlaneGitHubStatusResponse(
            IsConnected: state.IsConnected,
            AuthenticatedUserLogin: state.AuthenticatedUser?.Login,
            ErrorMessage: RedactDiagnostic(state.ErrorMessage));
    }

    public async Task<ControlPlaneGitHubTestResponse> TestWorkspaceAccessAsync(
        int workspaceId,
        CancellationToken cancellationToken)
    {
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var settings = workspace.GitHubSettings ?? new GitHubIntegrationSettings();
        if (string.IsNullOrWhiteSpace(settings.RepositoryOwner) || string.IsNullOrWhiteSpace(settings.RepositoryName))
        {
            return new ControlPlaneGitHubTestResponse(
                Success: false,
                RepositoryFullName: null,
                HasPushAccess: false,
                HasAdminAccess: false,
                ErrorMessage: OriginRemoteIncompleteMessage);
        }

        var owner = settings.RepositoryOwner.Trim();
        var repo = settings.RepositoryName.Trim();
        var result = await _gitHubSettingsUiService.TestRepositoryAccessAsync(owner, repo, cancellationToken);
        var fullName = result.Repository?.FullName ?? $"{owner}/{repo}";

        return new ControlPlaneGitHubTestResponse(
            Success: result.Success,
            RepositoryFullName: fullName,
            HasPushAccess: result.HasPushAccess,
            HasAdminAccess: result.HasAdminAccess,
            ErrorMessage: RedactDiagnostic(result.ErrorMessage));
    }

    internal static GitHubIntegrationSettings MergeAndValidate(
        GitHubIntegrationSettings? baseline,
        JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("GitHub settings payload must be a JSON object.");
        }

        var working = baseline?.Clone() ?? new GitHubIntegrationSettings();

        if (TryProp(patch, "enabled", out var enabledEl))
            working.Enabled = ReadBool(enabledEl, "enabled");

        if (TryProp(patch, "clientId", out var clientIdEl))
        {
            var rawClientId = ReadNullableTrimmedString(clientIdEl, "clientId");
            working.ClientId = string.IsNullOrWhiteSpace(rawClientId)
                ? GitHubIntegrationSettings.DefaultClientId
                : rawClientId;
        }

        if (TryProp(patch, "repositoryOwner", out var ownerEl))
            working.RepositoryOwner = ReadNullableTrimmedString(ownerEl, "repositoryOwner");

        if (TryProp(patch, "repositoryName", out var nameEl))
            working.RepositoryName = ReadNullableTrimmedString(nameEl, "repositoryName");

        if (TryProp(patch, "issueTriageEnabled", out var triageEl))
            working.IssueTriageEnabled = ReadBool(triageEl, "issueTriageEnabled");

        if (TryProp(patch, "issueTriageScope", out var scopeEl))
            working.IssueTriageScope = ReadIssueTriageScope(scopeEl);

        if (TryProp(patch, "issueFilterLabel", out var labelEl))
            working.IssueFilterLabel = ReadNullableTrimmedString(labelEl, "issueFilterLabel");

        if (TryProp(patch, "pollingIntervalMinutes", out var intervalEl))
            working.PollingIntervalMinutes = ReadInt(intervalEl, "pollingIntervalMinutes");

        // Incoming triagedIssueNumbers is intentionally ignored on partial PATCH/create so watermarks cannot be overwritten.

        if (TryProp(patch, "pullRequestDeliveryEnabled", out var prEl))
            working.PullRequestDeliveryEnabled = ReadBool(prEl, "pullRequestDeliveryEnabled");

        if (TryProp(patch, "createAsDraft", out var draftEl))
            working.CreateAsDraft = ReadBool(draftEl, "createAsDraft");

        if (TryProp(patch, "closeTaskOnPrMerge", out var closeEl))
            working.CloseTaskOnPrMerge = ReadBool(closeEl, "closeTaskOnPrMerge");

        if (TryProp(patch, "taskMirroringEnabled", out var mirrorEl))
            working.TaskMirroringEnabled = ReadBool(mirrorEl, "taskMirroringEnabled");

        if (TryProp(patch, "createGitHubIssuesForLocalTasks", out var createIssuesEl))
            working.CreateGitHubIssuesForLocalTasks = ReadBool(createIssuesEl, "createGitHubIssuesForLocalTasks");

        if (TryProp(patch, "autoAssignIssueOnStart", out var assignEl))
            working.AutoAssignIssueOnStart = ReadBool(assignEl, "autoAssignIssueOnStart");

        if (TryProp(patch, "syncStatusLabels", out var labelsEl))
            working.SyncStatusLabels = ReadBool(labelsEl, "syncStatusLabels");

        if (TryProp(patch, "postMilestoneComments", out var commentsEl))
            working.PostMilestoneComments = ReadBool(commentsEl, "postMilestoneComments");

        working.ClientId = string.IsNullOrWhiteSpace(working.ClientId)
            ? GitHubIntegrationSettings.DefaultClientId
            : working.ClientId.Trim();
        working.RepositoryOwner = string.IsNullOrWhiteSpace(working.RepositoryOwner)
            ? null
            : working.RepositoryOwner.Trim();
        working.RepositoryName = string.IsNullOrWhiteSpace(working.RepositoryName)
            ? null
            : working.RepositoryName.Trim();
        working.IssueFilterLabel = string.IsNullOrWhiteSpace(working.IssueFilterLabel)
            ? null
            : working.IssueFilterLabel.Trim();

        if (working.PollingIntervalMinutes < GitHubSettingsUiService.MinPollingIntervalMinutes ||
            working.PollingIntervalMinutes > GitHubSettingsUiService.MaxPollingIntervalMinutes)
        {
            throw new ArgumentException(
                $"pollingIntervalMinutes must be between {GitHubSettingsUiService.MinPollingIntervalMinutes} and {GitHubSettingsUiService.MaxPollingIntervalMinutes}.");
        }

        if (working.Enabled &&
            (string.IsNullOrWhiteSpace(working.RepositoryOwner) || string.IsNullOrWhiteSpace(working.RepositoryName)))
        {
            throw new ArgumentException(
                "repositoryOwner and repositoryName are required when GitHub integration is enabled.");
        }

        return working;
    }

    private static ControlPlaneGitHubSettingsDto ToDto(GitHubIntegrationSettings settings) =>
        new(
            Enabled: settings.Enabled,
            ClientId: string.IsNullOrWhiteSpace(settings.ClientId)
                ? GitHubIntegrationSettings.DefaultClientId
                : settings.ClientId,
            RepositoryOwner: settings.RepositoryOwner,
            RepositoryName: settings.RepositoryName,
            IssueTriageEnabled: settings.IssueTriageEnabled,
            IssueTriageScope: settings.IssueTriageScope.ToString(),
            IssueFilterLabel: settings.IssueFilterLabel,
            PollingIntervalMinutes: settings.PollingIntervalMinutes,
            TriagedIssueNumbers: [.. (settings.TriagedIssueNumbers ?? [])],
            PullRequestDeliveryEnabled: settings.PullRequestDeliveryEnabled,
            CreateAsDraft: settings.CreateAsDraft,
            CloseTaskOnPrMerge: settings.CloseTaskOnPrMerge,
            TaskMirroringEnabled: settings.TaskMirroringEnabled,
            CreateGitHubIssuesForLocalTasks: settings.CreateGitHubIssuesForLocalTasks,
            AutoAssignIssueOnStart: settings.AutoAssignIssueOnStart,
            SyncStatusLabels: settings.SyncStatusLabels,
            PostMilestoneComments: settings.PostMilestoneComments);

    private string? RedactDiagnostic(string? value) =>
        value == null ? null : _secretRedactor.Redact(GitCredentialRedactor.Redact(value));

    private static bool TryProp(JsonElement obj, string name, out JsonElement value) =>
        ControlPlaneSecuritySettingsFacade.TryGetPropertyIgnoreCase(obj, name, out value);

    private static bool ReadBool(JsonElement el, string path) =>
        el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException($"'{path}' must be a boolean.")
        };

    private static int ReadInt(JsonElement el, string path) =>
        el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value)
            ? value
            : throw new ArgumentException($"'{path}' must be an integer.");

    private static string? ReadNullableTrimmedString(JsonElement el, string path)
    {
        if (el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"'{path}' must be a string or null.");
        }

        var value = el.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static GitHubIssueTriageScope ReadIssueTriageScope(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(
                "'issueTriageScope' must be a string enum value (AssignedToMeOrUnassigned, AssignedToMeOnly, or AllOpenIssues).");
        }

        try
        {
            var raw = el.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException("'issueTriageScope' cannot be empty.");
            }

            // Use strict JsonStringEnumConverter with allowIntegerValues: false.
            var trimmed = raw.Trim();
            var json = JsonSerializer.Serialize(trimmed);
            var parsed = JsonSerializer.Deserialize<GitHubIssueTriageScope>(json, EnumJsonOptions);
            if (!Enum.IsDefined(parsed))
            {
                throw new ArgumentException($"Invalid issueTriageScope value '{trimmed}'.");
            }

            return parsed;
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                $"Invalid issueTriageScope value '{el.GetString()}'. Expected AssignedToMeOrUnassigned, AssignedToMeOnly, or AllOpenIssues.",
                ex);
        }
    }
}
