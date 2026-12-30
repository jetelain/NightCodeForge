using System.Text;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Orchestrates Global and Workspace sandbox customization UI flows with zero plaintext secret round-trips,
/// strict validation via <see cref="SandboxCustomizationValidator"/>, and automatic environment cache invalidation.
/// </summary>
public sealed class SandboxCustomizationUiService : ISandboxCustomizationUiService
{
    private const string KeyringUnavailableMessage =
        "The host OS keyring is unavailable. Secret values cannot be stored, rotated, or cleared until keyring access is restored.";

    private readonly ISandboxCustomizationRepository _repository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ISandboxSecretStore _secretStore;
    private readonly IMachineBindingsStore _machineBindingsStore;
    private readonly ISandboxCustomizationResolver _resolver;
    private readonly IExecutionEnvironmentProvider _environmentProvider;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ILogger<SandboxCustomizationUiService> _logger;

    public SandboxCustomizationUiService(
        ISandboxCustomizationRepository repository,
        IWorkspaceRepository workspaceRepository,
        ISandboxSecretStore secretStore,
        IMachineBindingsStore machineBindingsStore,
        ISandboxCustomizationResolver resolver,
        IExecutionEnvironmentProvider environmentProvider,
        IWorkspacePathResolver pathResolver,
        ILogger<SandboxCustomizationUiService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _machineBindingsStore = machineBindingsStore ?? throw new ArgumentNullException(nameof(machineBindingsStore));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _environmentProvider = environmentProvider ?? throw new ArgumentNullException(nameof(environmentProvider));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<GlobalSandboxCustomizationSnapshot> GetGlobalSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var keyringAvailable = _secretStore.IsKeyringAvailable();
        var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var workspacesByUid = workspaces.ToDictionary(w => w.Uid);

        var globalEnvVars = await _repository.GetGlobalEnvVarsAsync(cancellationToken).ConfigureAwait(false);
        var envRows = globalEnvVars
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => ToGlobalEnvVarRow(e, keyringAvailable))
            .ToList();

        var globalRefMounts = await _repository.GetGlobalReferenceMountsAsync(cancellationToken).ConfigureAwait(false);
        var mountRows = globalRefMounts
            .OrderBy(m => m.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(m => BuildGlobalRefMountRow(m, workspacesByUid))
            .ToList();

        var workspaceItems = workspaces
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .Select(BuildSiblingPickerItem)
            .ToList();

        return new GlobalSandboxCustomizationSnapshot(
            IsKeyringAvailable: keyringAvailable,
            EnvVars: envRows,
            ReferenceMounts: mountRows,
            Workspaces: workspaceItems);
    }

    public async Task<WorkspaceSandboxCustomizationSnapshot> GetWorkspaceSnapshotAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var keyringAvailable = _secretStore.IsKeyringAvailable();
        var allWorkspaces = await _workspaceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var workspacesByUid = allWorkspaces.ToDictionary(w => w.Uid);

        var globalEnvVars = await _repository.GetGlobalEnvVarsAsync(cancellationToken).ConfigureAwait(false);
        var wsEnvVars = await _repository.GetWorkspaceEnvVarsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var wsEnvBindings = await _repository.GetWorkspaceEnvVarBindingsAsync(workspaceId, cancellationToken).ConfigureAwait(false);

        var bindingsByGlobalId = wsEnvBindings.ToDictionary(b => b.EnvVarDefinitionId);
        var wsEnvByExactName = wsEnvVars.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var globalEnvNames = globalEnvVars.Select(g => g.Name).ToHashSet(StringComparer.Ordinal);

        var globalBindingRows = globalEnvVars
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var globalRow = ToGlobalEnvVarRow(g, keyringAvailable);
                var hasBinding = bindingsByGlobalId.TryGetValue(g.Id, out var binding);
                var isEnabled = hasBinding
                    ? binding!.IsEnabled
                    : g.ExposurePolicy == SandboxEnvExposurePolicy.AllWorkspaces;
                var hasOverride = wsEnvByExactName.TryGetValue(g.Name, out var wsOverride);

                SandboxEnvVarBindingStatus status;
                if (hasOverride)
                {
                    status = SandboxEnvVarBindingStatus.Overridden;
                }
                else if (!isEnabled)
                {
                    status = SandboxEnvVarBindingStatus.OptedOut;
                }
                else if (g.ExposurePolicy == SandboxEnvExposurePolicy.AllWorkspaces)
                {
                    status = SandboxEnvVarBindingStatus.Inherited;
                }
                else
                {
                    status = SandboxEnvVarBindingStatus.OptedIn;
                }

                return new WorkspaceGlobalEnvBindingRow(
                    GlobalDefinition: globalRow,
                    Status: status,
                    IsEnabledForWorkspace: isEnabled,
                    HasExplicitBinding: hasBinding,
                    IsOverriddenByWorkspaceLocal: hasOverride,
                    WorkspaceOverrideId: wsOverride?.Id);
            })
            .ToList();

        var localEnvRows = wsEnvVars
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => new WorkspaceLocalEnvVarRow(
                Id: e.Id,
                Uid: e.Uid,
                Name: e.Name,
                IsSecret: e.IsSecret,
                PlainValue: e.IsSecret ? null : e.PlainValue,
                IsSecretSet: e.IsSecret && keyringAvailable && _secretStore.HasWorkspaceSecret(workspace.Uid, e.Name),
                AllowInReadOnlyIdeation: e.IsSecret ? e.AllowInReadOnlyIdeation : true,
                ShadowsGlobal: globalEnvNames.Contains(e.Name),
                Description: e.Description,
                UpdatedAt: e.UpdatedAt))
            .ToList();

        var globalMounts = await _repository.GetGlobalReferenceMountsAsync(cancellationToken).ConfigureAwait(false);
        var wsMounts = await _repository.GetWorkspaceReferenceMountsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var wsRefBindings = await _repository.GetWorkspaceReferenceBindingsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var globalMountsById = globalMounts.ToDictionary(m => m.Id);
        var attachedGlobalIds = wsRefBindings.Select(b => b.ReferenceMountId).ToHashSet();

        var mountRows = new List<WorkspaceRefMountRow>();
        foreach (var binding in wsRefBindings)
        {
            if (!globalMountsById.TryGetValue(binding.ReferenceMountId, out var gm))
            {
                throw new SandboxCustomizationNotFoundException(
                    $"Global reference mount #{binding.ReferenceMountId} referenced by workspace #{workspaceId} binding was not found.");
            }

            var effectiveAlias = binding.AliasOverride ?? gm.Alias;
            var effectiveDescription = binding.DescriptionOverride ?? gm.Description;
            var (overridePath, effectiveHostPath, targetWorkspaceName, targetExists, statusLabel) =
                EvaluateReferenceTarget(gm, workspacesByUid);

            mountRows.Add(new WorkspaceRefMountRow(
                BindingId: binding.Id,
                MountId: gm.Id,
                MountUid: gm.Uid,
                Alias: effectiveAlias,
                BaseGlobalAlias: gm.Alias,
                VirtualMountPath: SandboxMountTable.BuildVirtualReferenceMountPath(effectiveAlias),
                SourceKind: gm.SourceKind,
                IsFromGlobal: true,
                TargetWorkspaceUid: gm.TargetWorkspaceUid,
                TargetWorkspaceName: targetWorkspaceName,
                HostDirectoryPath: gm.HostDirectoryPath,
                MachineBindingOverridePath: overridePath,
                EffectiveHostDirectoryPath: effectiveHostPath,
                TargetExists: targetExists,
                TargetStatusLabel: statusLabel,
                Description: effectiveDescription,
                UpdatedAt: binding.UpdatedAt));
        }

        foreach (var wm in wsMounts)
        {
            var (overridePath, effectiveHostPath, targetWorkspaceName, targetExists, statusLabel) =
                EvaluateReferenceTarget(wm, workspacesByUid);

            mountRows.Add(new WorkspaceRefMountRow(
                BindingId: null,
                MountId: wm.Id,
                MountUid: wm.Uid,
                Alias: wm.Alias,
                BaseGlobalAlias: null,
                VirtualMountPath: SandboxMountTable.BuildVirtualReferenceMountPath(wm.Alias),
                SourceKind: wm.SourceKind,
                IsFromGlobal: false,
                TargetWorkspaceUid: wm.TargetWorkspaceUid,
                TargetWorkspaceName: targetWorkspaceName,
                HostDirectoryPath: wm.HostDirectoryPath,
                MachineBindingOverridePath: overridePath,
                EffectiveHostDirectoryPath: effectiveHostPath,
                TargetExists: targetExists,
                TargetStatusLabel: statusLabel,
                Description: wm.Description,
                UpdatedAt: wm.UpdatedAt));
        }

        mountRows = mountRows.OrderBy(r => r.Alias, StringComparer.OrdinalIgnoreCase).ToList();

        var siblingItems = allWorkspaces
            .Where(w => w.Id != workspace.Id && w.Uid != workspace.Uid)
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .Select(BuildSiblingPickerItem)
            .ToList();

        var availableGlobals = globalMounts
            .Where(gm => gm.SourceKind != SandboxReferenceSourceKind.WorkspaceClone || gm.TargetWorkspaceUid != workspace.Uid)
            .OrderBy(gm => gm.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(gm =>
            {
                var (_, effectiveHostPath, targetWorkspaceName, targetExists, _) = EvaluateReferenceTarget(gm, workspacesByUid);
                var sourceSummary = gm.SourceKind == SandboxReferenceSourceKind.WorkspaceClone
                    ? $"Working Clone: {targetWorkspaceName ?? gm.TargetWorkspaceUid?.ToString() ?? "Unknown"}"
                    : $"Host Dir: {effectiveHostPath}";
                return new AvailableGlobalRefPickerItem(
                    MountId: gm.Id,
                    MountUid: gm.Uid,
                    Alias: gm.Alias,
                    SourceKind: gm.SourceKind,
                    SourceSummary: sourceSummary,
                    TargetExists: targetExists,
                    IsAlreadyAttached: attachedGlobalIds.Contains(gm.Id),
                    Description: gm.Description);
            })
            .ToList();

        var preview = await BuildEffectivePreviewAsync(workspace, cancellationToken).ConfigureAwait(false);

        return new WorkspaceSandboxCustomizationSnapshot(
            WorkspaceId: workspace.Id,
            WorkspaceUid: workspace.Uid,
            WorkspaceName: workspace.Name,
            ExecutionMode: workspace.ExecutionMode,
            IsKeyringAvailable: keyringAvailable,
            GlobalEnvBindings: globalBindingRows,
            LocalEnvVars: localEnvRows,
            ReferenceMounts: mountRows,
            SiblingWorkspaces: siblingItems,
            AvailableGlobalReferences: availableGlobals,
            Preview: preview);
    }

    public async Task<SandboxCustomizationActionResult> CreateGlobalEnvVarAsync(
        CreateSandboxEnvVarRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(request.Name);
            var existing = await _repository.GetGlobalEnvVarsAsync(cancellationToken).ConfigureAwait(false);
            if (existing.Any(e => string.Equals(e.Name, validatedName, StringComparison.OrdinalIgnoreCase)))
            {
                return SandboxCustomizationActionResult.Fail(
                    $"A global environment variable named '{validatedName}' already exists (case-insensitive check).");
            }

            if (request.IsSecret)
            {
                if (!_secretStore.IsKeyringAvailable())
                {
                    return SandboxCustomizationActionResult.Fail(KeyringUnavailableMessage);
                }

                var validatedSecret = SandboxCustomizationValidator.ValidateSecretValue(request.Value);
                var def = new SandboxEnvVarDefinition
                {
                    WorkspaceId = null,
                    Name = validatedName,
                    IsSecret = true,
                    PlainValue = null,
                    ExposurePolicy = request.ExposurePolicy,
                    AllowInReadOnlyIdeation = request.AllowInReadOnlyIdeation,
                    Description = request.Description
                };
                SandboxCustomizationValidator.ValidateEnvVarDefinition(def);

                _secretStore.SetGlobalSecret(def.Name, validatedSecret);
                try
                {
                    await _repository.AddEnvVarAsync(def, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    _secretStore.DeleteGlobalSecret(def.Name);
                    throw;
                }

                await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
                return SandboxCustomizationActionResult.Ok($"Global secret '{def.Name}' stored in OS keyring.");
            }
            else
            {
                var def = new SandboxEnvVarDefinition
                {
                    WorkspaceId = null,
                    Name = validatedName,
                    IsSecret = false,
                    PlainValue = request.Value ?? string.Empty,
                    ExposurePolicy = request.ExposurePolicy,
                    AllowInReadOnlyIdeation = true,
                    Description = request.Description
                };
                SandboxCustomizationValidator.ValidateEnvVarDefinition(def);

                await _repository.AddEnvVarAsync(def, cancellationToken).ConfigureAwait(false);
                await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
                return SandboxCustomizationActionResult.Ok($"Global environment variable '{def.Name}' added.");
            }
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> UpdateGlobalEnvVarAsync(
        UpdateSandboxEnvVarRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var existing = await _repository.GetEnvVarByIdAsync(request.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global environment variable #{request.Id} was not found.");

            if (existing.WorkspaceId.HasValue)
            {
                return SandboxCustomizationActionResult.Fail($"Environment variable #{request.Id} is workspace-scoped, not global.");
            }

            var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(request.Name);
            var siblings = await _repository.GetGlobalEnvVarsAsync(cancellationToken).ConfigureAwait(false);
            if (siblings.Any(e => e.Id != existing.Id && string.Equals(e.Name, validatedName, StringComparison.OrdinalIgnoreCase)))
            {
                return SandboxCustomizationActionResult.Fail(
                    $"Another global environment variable named '{validatedName}' already exists (case-insensitive check).");
            }

            var oldName = existing.Name;
            var isExactRename = !string.Equals(oldName, validatedName, StringComparison.Ordinal);
            var isDifferentCaseInsensitiveName = !string.Equals(oldName, validatedName, StringComparison.OrdinalIgnoreCase);

            if (existing.IsSecret)
            {
                var wroteNewSecret = false;
                if (isExactRename)
                {
                    if (!_secretStore.IsKeyringAvailable())
                    {
                        return SandboxCustomizationActionResult.Fail(
                            "Cannot rename a secret while the host OS keyring is unavailable.");
                    }

                    var oldSecret = _secretStore.GetGlobalSecret(oldName);
                    if (!string.IsNullOrEmpty(oldSecret))
                    {
                        _secretStore.SetGlobalSecret(validatedName, oldSecret);
                        wroteNewSecret = true;
                    }
                }

                existing.Name = validatedName;
                existing.PlainValue = null;
                existing.ExposurePolicy = request.ExposurePolicy;
                existing.AllowInReadOnlyIdeation = request.AllowInReadOnlyIdeation;
                existing.Description = request.Description;
                SandboxCustomizationValidator.ValidateEnvVarDefinition(existing);

                try
                {
                    await _repository.UpdateEnvVarAsync(existing, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    if (wroteNewSecret && isDifferentCaseInsensitiveName)
                    {
                        _secretStore.DeleteGlobalSecret(validatedName);
                    }
                    throw;
                }

                if (isDifferentCaseInsensitiveName && _secretStore.HasGlobalSecret(oldName))
                {
                    _secretStore.DeleteGlobalSecret(oldName);
                }
            }
            else
            {
                existing.Name = validatedName;
                existing.PlainValue = request.PlainValue ?? string.Empty;
                existing.ExposurePolicy = request.ExposurePolicy;
                existing.AllowInReadOnlyIdeation = true;
                existing.Description = request.Description;
                SandboxCustomizationValidator.ValidateEnvVarDefinition(existing);

                await _repository.UpdateEnvVarAsync(existing, cancellationToken).ConfigureAwait(false);
            }

            await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Global environment variable '{existing.Name}' updated.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> DeleteGlobalEnvVarAsync(
        int id,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            var existing = await _repository.GetEnvVarByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global environment variable #{id} was not found.");

            if (existing.WorkspaceId.HasValue)
            {
                return SandboxCustomizationActionResult.Fail($"Environment variable #{id} is workspace-scoped, not global.");
            }

            if (existing.IsSecret && !_secretStore.IsKeyringAvailable())
            {
                return SandboxCustomizationActionResult.Fail(
                    "Cannot delete secret metadata while the host OS keyring is unavailable because its stored keyring coordinate could not be removed.");
            }

            await _repository.DeleteEnvVarAsync(id, cancellationToken).ConfigureAwait(false);

            string? cleanupWarning = null;
            if (existing.IsSecret)
            {
                try
                {
                    _secretStore.DeleteGlobalSecret(existing.Name);
                }
                catch (SecretStoreException ex)
                {
                    _logger.LogWarning(ex, "Deleted global secret metadata '{SecretName}', but failed to delete its OS keyring entry.", existing.Name);
                    cleanupWarning = $" Warning: OS keyring cleanup failed ({ex.Message}); remove the stale entry manually.";
                }
            }

            await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Global environment variable '{existing.Name}' deleted.{cleanupWarning}");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> SetGlobalSecretAsync(
        int id,
        string secretValue,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            if (!_secretStore.IsKeyringAvailable())
            {
                return SandboxCustomizationActionResult.Fail(KeyringUnavailableMessage);
            }

            var existing = await _repository.GetEnvVarByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global environment variable #{id} was not found.");

            if (existing.WorkspaceId.HasValue || !existing.IsSecret)
            {
                return SandboxCustomizationActionResult.Fail($"'{existing.Name}' is not a global secret environment variable.");
            }

            var validatedSecret = SandboxCustomizationValidator.ValidateSecretValue(secretValue);
            _secretStore.SetGlobalSecret(existing.Name, validatedSecret);
            await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Global secret '{existing.Name}' updated in OS keyring.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> ClearGlobalSecretAsync(
        int id,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            if (!_secretStore.IsKeyringAvailable())
            {
                return SandboxCustomizationActionResult.Fail(KeyringUnavailableMessage);
            }

            var existing = await _repository.GetEnvVarByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global environment variable #{id} was not found.");

            if (existing.WorkspaceId.HasValue || !existing.IsSecret)
            {
                return SandboxCustomizationActionResult.Fail($"'{existing.Name}' is not a global secret environment variable.");
            }

            _secretStore.DeleteGlobalSecret(existing.Name);
            await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Global secret '{existing.Name}' cleared from OS keyring.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> CreateWorkspaceEnvVarAsync(
        int workspaceId,
        CreateSandboxEnvVarRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(request.Name);

            var collisionError = await ValidateWorkspaceEnvVarCollisionAsync(workspaceId, validatedName, excludeId: null, cancellationToken)
                .ConfigureAwait(false);
            if (collisionError is not null)
            {
                return SandboxCustomizationActionResult.Fail(collisionError);
            }

            if (request.IsSecret)
            {
                if (!_secretStore.IsKeyringAvailable())
                {
                    return SandboxCustomizationActionResult.Fail(KeyringUnavailableMessage);
                }

                var validatedSecret = SandboxCustomizationValidator.ValidateSecretValue(request.Value);
                var def = new SandboxEnvVarDefinition
                {
                    WorkspaceId = workspaceId,
                    Name = validatedName,
                    IsSecret = true,
                    PlainValue = null,
                    ExposurePolicy = SandboxEnvExposurePolicy.OptIn,
                    AllowInReadOnlyIdeation = request.AllowInReadOnlyIdeation,
                    Description = request.Description
                };
                SandboxCustomizationValidator.ValidateEnvVarDefinition(def);

                _secretStore.SetWorkspaceSecret(workspace.Uid, def.Name, validatedSecret);
                try
                {
                    await _repository.AddEnvVarAsync(def, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    _secretStore.DeleteWorkspaceSecret(workspace.Uid, def.Name);
                    throw;
                }

                await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
                return SandboxCustomizationActionResult.Ok($"Workspace secret '{def.Name}' stored in OS keyring.");
            }
            else
            {
                var def = new SandboxEnvVarDefinition
                {
                    WorkspaceId = workspaceId,
                    Name = validatedName,
                    IsSecret = false,
                    PlainValue = request.Value ?? string.Empty,
                    ExposurePolicy = SandboxEnvExposurePolicy.OptIn,
                    AllowInReadOnlyIdeation = true,
                    Description = request.Description
                };
                SandboxCustomizationValidator.ValidateEnvVarDefinition(def);

                await _repository.AddEnvVarAsync(def, cancellationToken).ConfigureAwait(false);
                await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
                return SandboxCustomizationActionResult.Ok($"Workspace environment variable '{def.Name}' added.");
            }
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> UpdateWorkspaceEnvVarAsync(
        int workspaceId,
        UpdateSandboxEnvVarRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var existing = await _repository.GetEnvVarByIdAsync(request.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace environment variable #{request.Id} was not found.");

            if (existing.WorkspaceId != workspaceId)
            {
                return SandboxCustomizationActionResult.Fail($"Environment variable #{request.Id} does not belong to workspace #{workspaceId}.");
            }

            var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(request.Name);
            var collisionError = await ValidateWorkspaceEnvVarCollisionAsync(workspaceId, validatedName, excludeId: existing.Id, cancellationToken)
                .ConfigureAwait(false);
            if (collisionError is not null)
            {
                return SandboxCustomizationActionResult.Fail(collisionError);
            }

            var oldName = existing.Name;
            var isExactRename = !string.Equals(oldName, validatedName, StringComparison.Ordinal);
            var isDifferentCaseInsensitiveName = !string.Equals(oldName, validatedName, StringComparison.OrdinalIgnoreCase);

            if (existing.IsSecret)
            {
                var wroteNewSecret = false;
                if (isExactRename)
                {
                    if (!_secretStore.IsKeyringAvailable())
                    {
                        return SandboxCustomizationActionResult.Fail(
                            "Cannot rename a secret while the host OS keyring is unavailable.");
                    }

                    var oldSecret = _secretStore.GetWorkspaceSecret(workspace.Uid, oldName);
                    if (!string.IsNullOrEmpty(oldSecret))
                    {
                        _secretStore.SetWorkspaceSecret(workspace.Uid, validatedName, oldSecret);
                        wroteNewSecret = true;
                    }
                }

                existing.Name = validatedName;
                existing.PlainValue = null;
                existing.AllowInReadOnlyIdeation = request.AllowInReadOnlyIdeation;
                existing.Description = request.Description;
                SandboxCustomizationValidator.ValidateEnvVarDefinition(existing);

                try
                {
                    await _repository.UpdateEnvVarAsync(existing, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    if (wroteNewSecret && isDifferentCaseInsensitiveName)
                    {
                        _secretStore.DeleteWorkspaceSecret(workspace.Uid, validatedName);
                    }
                    throw;
                }

                if (isDifferentCaseInsensitiveName && _secretStore.HasWorkspaceSecret(workspace.Uid, oldName))
                {
                    _secretStore.DeleteWorkspaceSecret(workspace.Uid, oldName);
                }
            }
            else
            {
                existing.Name = validatedName;
                existing.PlainValue = request.PlainValue ?? string.Empty;
                existing.AllowInReadOnlyIdeation = true;
                existing.Description = request.Description;
                SandboxCustomizationValidator.ValidateEnvVarDefinition(existing);

                await _repository.UpdateEnvVarAsync(existing, cancellationToken).ConfigureAwait(false);
            }

            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Workspace environment variable '{existing.Name}' updated.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> DeleteWorkspaceEnvVarAsync(
        int workspaceId,
        int id,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var existing = await _repository.GetEnvVarByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace environment variable #{id} was not found.");

            if (existing.WorkspaceId != workspaceId)
            {
                return SandboxCustomizationActionResult.Fail($"Environment variable #{id} does not belong to workspace #{workspaceId}.");
            }

            if (existing.IsSecret && !_secretStore.IsKeyringAvailable())
            {
                return SandboxCustomizationActionResult.Fail(
                    "Cannot delete secret metadata while the host OS keyring is unavailable because its stored keyring coordinate could not be removed.");
            }

            await _repository.DeleteEnvVarAsync(id, cancellationToken).ConfigureAwait(false);

            string? cleanupWarning = null;
            if (existing.IsSecret)
            {
                try
                {
                    _secretStore.DeleteWorkspaceSecret(workspace.Uid, existing.Name);
                }
                catch (SecretStoreException ex)
                {
                    _logger.LogWarning(ex, "Deleted workspace secret metadata '{SecretName}' for workspace {WorkspaceId}, but failed to delete its OS keyring entry.", existing.Name, workspaceId);
                    cleanupWarning = $" Warning: OS keyring cleanup failed ({ex.Message}); remove the stale entry manually.";
                }
            }

            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Workspace environment variable '{existing.Name}' deleted.{cleanupWarning}");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> SetWorkspaceSecretAsync(
        int workspaceId,
        int id,
        string secretValue,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            if (!_secretStore.IsKeyringAvailable())
            {
                return SandboxCustomizationActionResult.Fail(KeyringUnavailableMessage);
            }

            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var existing = await _repository.GetEnvVarByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace environment variable #{id} was not found.");

            if (existing.WorkspaceId != workspaceId || !existing.IsSecret)
            {
                return SandboxCustomizationActionResult.Fail($"'{existing.Name}' is not a secret variable in workspace #{workspaceId}.");
            }

            var validatedSecret = SandboxCustomizationValidator.ValidateSecretValue(secretValue);
            _secretStore.SetWorkspaceSecret(workspace.Uid, existing.Name, validatedSecret);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Workspace secret '{existing.Name}' updated in OS keyring.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> ClearWorkspaceSecretAsync(
        int workspaceId,
        int id,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            if (!_secretStore.IsKeyringAvailable())
            {
                return SandboxCustomizationActionResult.Fail(KeyringUnavailableMessage);
            }

            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var existing = await _repository.GetEnvVarByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace environment variable #{id} was not found.");

            if (existing.WorkspaceId != workspaceId || !existing.IsSecret)
            {
                return SandboxCustomizationActionResult.Fail($"'{existing.Name}' is not a secret variable in workspace #{workspaceId}.");
            }

            _secretStore.DeleteWorkspaceSecret(workspace.Uid, existing.Name);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Workspace secret '{existing.Name}' cleared from OS keyring.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> SetWorkspaceGlobalEnvBindingAsync(
        int workspaceId,
        int globalEnvVarId,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var globalDef = await _repository.GetEnvVarByIdAsync(globalEnvVarId, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global environment variable #{globalEnvVarId} was not found.");

            if (globalDef.WorkspaceId.HasValue)
            {
                return SandboxCustomizationActionResult.Fail($"Environment variable #{globalEnvVarId} is not global.");
            }

            await _repository.UpsertWorkspaceEnvVarBindingAsync(workspaceId, globalEnvVarId, isEnabled, cancellationToken)
                .ConfigureAwait(false);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok(
                isEnabled
                    ? $"Enabled global variable '{globalDef.Name}' for this workspace."
                    : $"Opted out of global variable '{globalDef.Name}' for this workspace.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> ResetWorkspaceGlobalEnvBindingAsync(
        int workspaceId,
        int globalEnvVarId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            await _repository.DeleteWorkspaceEnvVarBindingAsync(workspaceId, globalEnvVarId, cancellationToken)
                .ConfigureAwait(false);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok("Workspace binding reset to global default.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> CreateGlobalReferenceMountAsync(
        CreateSandboxRefMountRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var mount = new SandboxReferenceMount
            {
                WorkspaceId = null,
                Alias = request.Alias,
                SourceKind = request.SourceKind,
                TargetWorkspaceUid = request.SourceKind == SandboxReferenceSourceKind.WorkspaceClone ? request.TargetWorkspaceUid : null,
                HostDirectoryPath = request.SourceKind == SandboxReferenceSourceKind.HostDirectory ? request.HostDirectoryPath : null,
                Description = request.Description
            };

            SandboxCustomizationValidator.ValidateReferenceMount(mount, ownerWorkspaceUid: null);

            if (mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
            {
                var target = await _workspaceRepository.GetByUidAsync(mount.TargetWorkspaceUid!.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (target is null)
                {
                    return SandboxCustomizationActionResult.Fail("Selected target workspace was not found.");
                }
            }

            var existing = await _repository.GetGlobalReferenceMountsAsync(cancellationToken).ConfigureAwait(false);
            if (existing.Any(m => string.Equals(m.Alias, mount.Alias, StringComparison.OrdinalIgnoreCase)))
            {
                return SandboxCustomizationActionResult.Fail(
                    $"A global reference mount with alias '{mount.Alias}' already exists (case-insensitive check).");
            }

            await _repository.AddReferenceMountAsync(mount, cancellationToken).ConfigureAwait(false);
            await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Global reference mount '/workspace/refs/{mount.Alias}' added (read-only).");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> UpdateGlobalReferenceMountAsync(
        UpdateSandboxRefMountRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var existing = await _repository.GetReferenceMountByIdAsync(request.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global reference mount #{request.Id} was not found.");

            if (existing.WorkspaceId.HasValue)
            {
                return SandboxCustomizationActionResult.Fail($"Reference mount #{request.Id} is workspace-scoped, not global.");
            }

            existing.Alias = request.Alias;
            existing.TargetWorkspaceUid = existing.SourceKind == SandboxReferenceSourceKind.WorkspaceClone ? request.TargetWorkspaceUid : null;
            existing.HostDirectoryPath = existing.SourceKind == SandboxReferenceSourceKind.HostDirectory ? request.HostDirectoryPath : null;
            existing.Description = request.Description;
            SandboxCustomizationValidator.ValidateReferenceMount(existing, ownerWorkspaceUid: null);

            if (existing.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
            {
                var target = await _workspaceRepository.GetByUidAsync(existing.TargetWorkspaceUid!.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (target is null)
                {
                    return SandboxCustomizationActionResult.Fail("Selected target workspace was not found.");
                }
            }

            var siblings = await _repository.GetGlobalReferenceMountsAsync(cancellationToken).ConfigureAwait(false);
            if (siblings.Any(m => m.Id != existing.Id && string.Equals(m.Alias, existing.Alias, StringComparison.OrdinalIgnoreCase)))
            {
                return SandboxCustomizationActionResult.Fail(
                    $"Another global reference mount with alias '{existing.Alias}' already exists (case-insensitive check).");
            }

            await _repository.UpdateReferenceMountAsync(existing, cancellationToken).ConfigureAwait(false);
            await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Global reference mount '/workspace/refs/{existing.Alias}' updated.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> DeleteGlobalReferenceMountAsync(
        int id,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            var existing = await _repository.GetReferenceMountByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global reference mount #{id} was not found.");

            if (existing.WorkspaceId.HasValue)
            {
                return SandboxCustomizationActionResult.Fail($"Reference mount #{id} is workspace-scoped, not global.");
            }

            await _repository.DeleteReferenceMountAsync(id, cancellationToken).ConfigureAwait(false);
            if (existing.SourceKind == SandboxReferenceSourceKind.HostDirectory)
            {
                _machineBindingsStore.RemoveSandboxReferencePath(existing.Uid);
            }

            await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Global reference mount '/workspace/refs/{existing.Alias}' deleted.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> CreateWorkspaceReferenceMountAsync(
        int workspaceId,
        CreateSandboxRefMountRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var mount = new SandboxReferenceMount
            {
                WorkspaceId = workspaceId,
                Alias = request.Alias,
                SourceKind = request.SourceKind,
                TargetWorkspaceUid = request.SourceKind == SandboxReferenceSourceKind.WorkspaceClone ? request.TargetWorkspaceUid : null,
                HostDirectoryPath = request.SourceKind == SandboxReferenceSourceKind.HostDirectory ? request.HostDirectoryPath : null,
                Description = request.Description
            };

            SandboxCustomizationValidator.ValidateReferenceMount(mount, ownerWorkspaceUid: workspace.Uid);

            if (mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
            {
                var target = await _workspaceRepository.GetByUidAsync(mount.TargetWorkspaceUid!.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (target is null)
                {
                    return SandboxCustomizationActionResult.Fail("Selected sibling workspace was not found.");
                }
            }

            var collisionError = await ValidateWorkspaceAliasCollisionAsync(
                workspaceId,
                mount.Alias,
                excludeLocalMountId: null,
                excludeGlobalMountId: null,
                cancellationToken).ConfigureAwait(false);
            if (collisionError is not null)
            {
                return SandboxCustomizationActionResult.Fail(collisionError);
            }

            await _repository.AddReferenceMountAsync(mount, cancellationToken).ConfigureAwait(false);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Reference mount '/workspace/refs/{mount.Alias}' added (read-only).");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> UpdateWorkspaceReferenceMountAsync(
        int workspaceId,
        UpdateSandboxRefMountRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await ExecuteActionAsync(async () =>
        {
            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var existing = await _repository.GetReferenceMountByIdAsync(request.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace reference mount #{request.Id} was not found.");

            if (existing.WorkspaceId != workspaceId)
            {
                return SandboxCustomizationActionResult.Fail($"Reference mount #{request.Id} does not belong to workspace #{workspaceId}.");
            }

            existing.Alias = request.Alias;
            existing.TargetWorkspaceUid = existing.SourceKind == SandboxReferenceSourceKind.WorkspaceClone ? request.TargetWorkspaceUid : null;
            existing.HostDirectoryPath = existing.SourceKind == SandboxReferenceSourceKind.HostDirectory ? request.HostDirectoryPath : null;
            existing.Description = request.Description;
            SandboxCustomizationValidator.ValidateReferenceMount(existing, ownerWorkspaceUid: workspace.Uid);

            if (existing.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
            {
                var target = await _workspaceRepository.GetByUidAsync(existing.TargetWorkspaceUid!.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (target is null)
                {
                    return SandboxCustomizationActionResult.Fail("Selected sibling workspace was not found.");
                }
            }

            var collisionError = await ValidateWorkspaceAliasCollisionAsync(
                workspaceId,
                existing.Alias,
                excludeLocalMountId: existing.Id,
                excludeGlobalMountId: null,
                cancellationToken).ConfigureAwait(false);
            if (collisionError is not null)
            {
                return SandboxCustomizationActionResult.Fail(collisionError);
            }

            await _repository.UpdateReferenceMountAsync(existing, cancellationToken).ConfigureAwait(false);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Reference mount '/workspace/refs/{existing.Alias}' updated.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> DeleteWorkspaceReferenceMountAsync(
        int workspaceId,
        int id,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var existing = await _repository.GetReferenceMountByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace reference mount #{id} was not found.");

            if (existing.WorkspaceId != workspaceId)
            {
                return SandboxCustomizationActionResult.Fail($"Reference mount #{id} does not belong to workspace #{workspaceId}.");
            }

            await _repository.DeleteReferenceMountAsync(id, cancellationToken).ConfigureAwait(false);
            if (existing.SourceKind == SandboxReferenceSourceKind.HostDirectory)
            {
                _machineBindingsStore.RemoveSandboxReferencePath(existing.Uid);
            }

            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Reference mount '/workspace/refs/{existing.Alias}' deleted.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> AttachGlobalReferenceAsync(
        int workspaceId,
        int globalRefMountId,
        string? aliasOverride,
        string? descriptionOverride,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var globalMount = await _repository.GetReferenceMountByIdAsync(globalRefMountId, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Global reference mount #{globalRefMountId} was not found.");

            var trimmedAlias = string.IsNullOrWhiteSpace(aliasOverride) ? null : aliasOverride.Trim();
            var binding = new WorkspaceSandboxReferenceBinding
            {
                WorkspaceId = workspaceId,
                ReferenceMountId = globalRefMountId,
                AliasOverride = trimmedAlias,
                DescriptionOverride = descriptionOverride
            };
            SandboxCustomizationValidator.ValidateReferenceBinding(binding, globalMount, workspace.Uid);

            var effectiveAlias = binding.AliasOverride ?? globalMount.Alias;
            var collisionError = await ValidateWorkspaceAliasCollisionAsync(
                workspaceId,
                effectiveAlias,
                excludeLocalMountId: null,
                excludeGlobalMountId: globalRefMountId,
                cancellationToken).ConfigureAwait(false);
            if (collisionError is not null)
            {
                return SandboxCustomizationActionResult.Fail(collisionError);
            }

            await _repository.UpsertWorkspaceReferenceBindingAsync(
                workspaceId,
                globalRefMountId,
                binding.AliasOverride,
                binding.DescriptionOverride,
                cancellationToken).ConfigureAwait(false);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok($"Attached global reference as '/workspace/refs/{effectiveAlias}' (read-only).");
        }).ConfigureAwait(false);
    }

    public Task<SandboxCustomizationActionResult> UpdateGlobalReferenceBindingAsync(
        int workspaceId,
        int globalRefMountId,
        string? aliasOverride,
        string? descriptionOverride,
        CancellationToken cancellationToken = default) =>
        AttachGlobalReferenceAsync(workspaceId, globalRefMountId, aliasOverride, descriptionOverride, cancellationToken);

    public async Task<SandboxCustomizationActionResult> DetachGlobalReferenceAsync(
        int workspaceId,
        int globalRefMountId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            await _repository.DeleteWorkspaceReferenceBindingAsync(workspaceId, globalRefMountId, cancellationToken)
                .ConfigureAwait(false);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return SandboxCustomizationActionResult.Ok("Global reference detached from this workspace.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> UpsertMachineBindingOverrideAsync(
        Guid refMountUid,
        string hostPath,
        int? workspaceId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            if (refMountUid == Guid.Empty)
            {
                return SandboxCustomizationActionResult.Fail("Reference mount UID must not be empty.");
            }

            var validatedPath = SandboxCustomizationValidator.ValidateHostDirectoryPath(hostPath);
            _machineBindingsStore.UpsertSandboxReferencePath(refMountUid, validatedPath);

            if (workspaceId.HasValue)
            {
                await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId.Value, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            }

            return SandboxCustomizationActionResult.Ok("Machine-local path override saved to config/machine-bindings.json.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> ClearMachineBindingOverrideAsync(
        Guid refMountUid,
        int? workspaceId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            if (refMountUid == Guid.Empty)
            {
                return SandboxCustomizationActionResult.Fail("Reference mount UID must not be empty.");
            }

            _machineBindingsStore.RemoveSandboxReferencePath(refMountUid);

            if (workspaceId.HasValue)
            {
                await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId.Value, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _environmentProvider.InvalidateAllEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            }

            return SandboxCustomizationActionResult.Ok("Machine-local path override cleared.");
        }).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationActionResult> RecreateWorkspaceSandboxAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteActionAsync(async () =>
        {
            var workspace = await RequireWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            await _environmentProvider.InvalidateWorkspaceEnvironmentsAsync(workspaceId, cancellationToken).ConfigureAwait(false);

            if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox)
            {
                return SandboxCustomizationActionResult.Ok(
                    $"Cached environments invalidated for '{workspace.Name}'. Container recreation applies only to ContainerSandbox workspaces.");
            }

            await _environmentProvider.RecreateEnvironmentContainerAsync(
                workspace,
                SandboxSecurityTier.Standard,
                taskId: null,
                cancellationToken).ConfigureAwait(false);

            return SandboxCustomizationActionResult.Ok(
                $"Sandbox container recreated for '{workspace.Name}' and all cached scopes invalidated.");
        }).ConfigureAwait(false);
    }

    public string SuggestAlias(string sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
        {
            return SandboxCustomizationUiConstants.DefaultFallbackAlias;
        }

        var lower = sourceName.Trim().ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        var lastWasDash = false;

        foreach (var ch in lower)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '_')
            {
                sb.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash && sb.Length > 0)
            {
                sb.Append('-');
                lastWasDash = true;
            }
        }

        var slug = sb.ToString().Trim('-', '.', '_');
        if (string.IsNullOrWhiteSpace(slug))
        {
            return SandboxCustomizationUiConstants.DefaultFallbackAlias;
        }

        if (slug.StartsWith(SandboxCustomizationConstants.TaskWorktreeAliasPrefix, StringComparison.OrdinalIgnoreCase))
        {
            slug = SandboxCustomizationUiConstants.ReferenceAliasPrefix + slug;
        }

        if (SandboxCustomizationConstants.ReservedWorkspaceSubpaths.Contains(slug))
        {
            slug += SandboxCustomizationUiConstants.ReferenceAliasSuffix;
        }

        if (slug.Length > SandboxCustomizationConstants.MaxAliasLength)
        {
            slug = slug[..SandboxCustomizationConstants.MaxAliasLength].TrimEnd('-', '.', '_');
        }

        if (string.IsNullOrWhiteSpace(slug) || !char.IsAsciiLetterOrDigit(slug[0]))
        {
            slug = SandboxCustomizationUiConstants.DefaultFallbackAlias;
        }

        return slug;
    }

    private async Task<Workspace> RequireWorkspaceAsync(int workspaceId, CancellationToken cancellationToken) =>
        await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken).ConfigureAwait(false)
            ?? throw new SandboxCustomizationNotFoundException($"Workspace #{workspaceId} was not found.");

    private GlobalSandboxEnvVarRow ToGlobalEnvVarRow(SandboxEnvVarDefinition def, bool keyringAvailable) =>
        new(
            Id: def.Id,
            Uid: def.Uid,
            Name: def.Name,
            IsSecret: def.IsSecret,
            PlainValue: def.IsSecret ? null : def.PlainValue,
            IsSecretSet: def.IsSecret && keyringAvailable && _secretStore.HasGlobalSecret(def.Name),
            ExposurePolicy: def.ExposurePolicy,
            AllowInReadOnlyIdeation: def.IsSecret ? def.AllowInReadOnlyIdeation : true,
            Description: def.Description,
            UpdatedAt: def.UpdatedAt);

    private GlobalSandboxRefMountRow BuildGlobalRefMountRow(
        SandboxReferenceMount mount,
        IReadOnlyDictionary<Guid, Workspace> workspacesByUid)
    {
        var (overridePath, effectiveHostPath, targetWorkspaceName, targetExists, statusLabel) =
            EvaluateReferenceTarget(mount, workspacesByUid);

        return new GlobalSandboxRefMountRow(
            Id: mount.Id,
            Uid: mount.Uid,
            Alias: mount.Alias,
            VirtualMountPath: SandboxMountTable.BuildVirtualReferenceMountPath(mount.Alias),
            SourceKind: mount.SourceKind,
            TargetWorkspaceUid: mount.TargetWorkspaceUid,
            TargetWorkspaceName: targetWorkspaceName,
            HostDirectoryPath: mount.HostDirectoryPath,
            MachineBindingOverridePath: overridePath,
            EffectiveHostDirectoryPath: effectiveHostPath,
            TargetExists: targetExists,
            TargetStatusLabel: statusLabel,
            Description: mount.Description,
            UpdatedAt: mount.UpdatedAt);
    }

    private SiblingWorkspacePickerItem BuildSiblingPickerItem(Workspace workspace)
    {
        var wslClonePath = _pathResolver.GetAgentWorkingClonePath(workspace.Id, workspace.WslDistribution);
        var hostClonePath = _pathResolver.ToHostPath(wslClonePath, workspace.WslDistribution);
        var exists = !string.IsNullOrWhiteSpace(hostClonePath) && Directory.Exists(hostClonePath);

        return new SiblingWorkspacePickerItem(
            WorkspaceId: workspace.Id,
            WorkspaceUid: workspace.Uid,
            Name: workspace.Name,
            SuggestedAlias: SuggestAlias(workspace.Name),
            WorkingCloneExists: exists,
            WorkingClonePath: hostClonePath);
    }

    private (
        string? MachineBindingOverridePath,
        string EffectiveHostPath,
        string? TargetWorkspaceName,
        bool TargetExists,
        string TargetStatusLabel) EvaluateReferenceTarget(
        SandboxReferenceMount mount,
        IReadOnlyDictionary<Guid, Workspace> workspacesByUid)
    {
        if (mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
        {
            if (mount.TargetWorkspaceUid.HasValue && workspacesByUid.TryGetValue(mount.TargetWorkspaceUid.Value, out var targetWs))
            {
                var wslClonePath = _pathResolver.GetAgentWorkingClonePath(targetWs.Id, targetWs.WslDistribution);
                var hostClonePath = _pathResolver.ToHostPath(wslClonePath, targetWs.WslDistribution);
                var exists = !string.IsNullOrWhiteSpace(hostClonePath) && Directory.Exists(hostClonePath);
                return (
                    null,
                    hostClonePath,
                    targetWs.Name,
                    exists,
                    exists ? "Working clone ready" : "Working clone missing (clone/)");
            }

            return (null, string.Empty, null, false, "Target workspace not found");
        }

        var overridePath = _machineBindingsStore.GetSandboxReferencePath(mount.Uid);
        var hasOverride = !string.IsNullOrWhiteSpace(overridePath);
        var effectivePath = hasOverride ? overridePath! : (mount.HostDirectoryPath ?? string.Empty);
        var dirExists = !string.IsNullOrWhiteSpace(effectivePath) && Directory.Exists(effectivePath);
        var statusLabel = dirExists
            ? (hasOverride ? "Directory found (local override)" : "Directory found")
            : (hasOverride ? "Override directory missing" : "Directory missing on this machine");

        return (hasOverride ? overridePath : null, effectivePath, null, dirExists, statusLabel);
    }

    private async Task<EffectiveSandboxPreview> BuildEffectivePreviewAsync(
        Workspace workspace,
        CancellationToken cancellationToken)
    {
        var standardScope = SandboxScopeDescriptor.ForWorkspace(workspace, SandboxSecurityTier.Standard, taskId: null);
        var ideationScope = SandboxScopeDescriptor.ForWorkspace(workspace, SandboxSecurityTier.RestrictedReadOnly, taskId: null);

        var standardResolved = await _resolver.ResolveAsync(standardScope, cancellationToken).ConfigureAwait(false);
        var ideationResolved = await _resolver.ResolveAsync(ideationScope, cancellationToken).ConfigureAwait(false);

        static IReadOnlyList<EffectiveEnvVarPreviewItem> MapEnvPreview(ResolvedSandboxCustomization resolved) =>
            resolved.EnvironmentVariables
                .Select(e => new EffectiveEnvVarPreviewItem(e.Name, e.IsSecret, e.FromGlobal, IsMissingSecret: false))
                .Concat(resolved.MissingSecrets.Select(m => new EffectiveEnvVarPreviewItem(
                    m.Name,
                    IsSecret: true,
                    FromGlobal: m.Scope == SandboxSecretScope.Global,
                    IsMissingSecret: true)))
                .OrderBy(e => e.Name, StringComparer.Ordinal)
                .ToList();

        var activeMounts = standardResolved.ReferenceMounts
            .Select(m => new EffectiveRefMountPreviewItem(
                m.Alias,
                m.VirtualMountPath,
                m.SourceKind,
                m.FromGlobal,
                !string.IsNullOrWhiteSpace(m.HostDirectoryPath) && Directory.Exists(m.HostDirectoryPath)))
            .ToList();

        return new EffectiveSandboxPreview(
            StandardEnvVars: MapEnvPreview(standardResolved),
            IdeationEnvVars: MapEnvPreview(ideationResolved),
            ActiveMounts: activeMounts);
    }

    private async Task<string?> ValidateWorkspaceEnvVarCollisionAsync(
        int workspaceId,
        string candidateName,
        int? excludeId,
        CancellationToken cancellationToken)
    {
        var wsEnvVars = await _repository.GetWorkspaceEnvVarsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        if (wsEnvVars.Any(e => e.Id != excludeId && string.Equals(e.Name, candidateName, StringComparison.OrdinalIgnoreCase)))
        {
            return $"A workspace variable named '{candidateName}' already exists (case-insensitive check).";
        }

        var globalEnvVars = await _repository.GetGlobalEnvVarsAsync(cancellationToken).ConfigureAwait(false);
        var differentCaseGlobal = globalEnvVars.FirstOrDefault(g =>
            string.Equals(g.Name, candidateName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(g.Name, candidateName, StringComparison.Ordinal));
        if (differentCaseGlobal is not null)
        {
            return $"Variable '{candidateName}' collides case-insensitively with global variable '{differentCaseGlobal.Name}'. Use the exact name '{differentCaseGlobal.Name}' to override it.";
        }

        return null;
    }

    private async Task<string?> ValidateWorkspaceAliasCollisionAsync(
        int workspaceId,
        string candidateAlias,
        int? excludeLocalMountId,
        int? excludeGlobalMountId,
        CancellationToken cancellationToken)
    {
        var wsMounts = await _repository.GetWorkspaceReferenceMountsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        if (wsMounts.Any(m => m.Id != excludeLocalMountId && string.Equals(m.Alias, candidateAlias, StringComparison.OrdinalIgnoreCase)))
        {
            return $"Reference mount alias '{candidateAlias}' is already used in this workspace.";
        }

        var wsBindings = await _repository.GetWorkspaceReferenceBindingsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var globalMounts = await _repository.GetGlobalReferenceMountsAsync(cancellationToken).ConfigureAwait(false);
        var globalById = globalMounts.ToDictionary(m => m.Id);

        foreach (var binding in wsBindings)
        {
            if (excludeGlobalMountId.HasValue && binding.ReferenceMountId == excludeGlobalMountId.Value)
            {
                continue;
            }

            if (globalById.TryGetValue(binding.ReferenceMountId, out var gm))
            {
                var effectiveAlias = binding.AliasOverride ?? gm.Alias;
                if (string.Equals(effectiveAlias, candidateAlias, StringComparison.OrdinalIgnoreCase))
                {
                    return $"Reference mount alias '{candidateAlias}' conflicts with attached global reference '{effectiveAlias}'.";
                }
            }
        }

        return null;
    }

    private async Task<SandboxCustomizationActionResult> ExecuteActionAsync(
        Func<Task<SandboxCustomizationActionResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ShowcaseReadOnlyOperationException ex)
        {
            _logger.LogWarning(ex, "Sandbox customization mutation blocked in showcase mode.");
            return SandboxCustomizationActionResult.Fail(ex.Message);
        }
        catch (SecretStoreException ex)
        {
            _logger.LogWarning(ex, "OS keyring operation failed during sandbox customization mutation.");
            return SandboxCustomizationActionResult.Fail($"OS keyring error: {ex.Message}");
        }
        catch (SandboxCustomizationValidationException ex)
        {
            return SandboxCustomizationActionResult.Fail(ex.Message);
        }
        catch (SandboxCustomizationNotFoundException ex)
        {
            return SandboxCustomizationActionResult.Fail(ex.Message);
        }
    }
}
