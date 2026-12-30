using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Services;

/// <summary>
/// Resolves effective two-tier sandbox environment variables, OS keyring secrets, strictly read-only
/// <c>/workspace/refs/&lt;alias&gt;:ro</c> reference mounts, security-tier filtering, and deterministic
/// SHA-256 environment fingerprinting for a given <see cref="SandboxScopeDescriptor"/>.
/// </summary>
public sealed class SandboxCustomizationResolver : ISandboxCustomizationResolver
{
    private readonly ISandboxCustomizationRepository _repository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ISandboxSecretStore _secretStore;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IMachineBindingsStore _machineBindingsStore;
    private readonly ILogger<SandboxCustomizationResolver> _logger;

    public SandboxCustomizationResolver(
        ISandboxCustomizationRepository repository,
        IWorkspaceRepository workspaceRepository,
        ISandboxSecretStore secretStore,
        IWorkspacePathResolver pathResolver,
        IMachineBindingsStore machineBindingsStore,
        ILogger<SandboxCustomizationResolver> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _machineBindingsStore = machineBindingsStore ?? throw new ArgumentNullException(nameof(machineBindingsStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ResolvedSandboxCustomization> ResolveAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch || scope.IsTriageScope())
        {
            return ResolvedSandboxCustomization.Disabled;
        }

        var workspace = scope.Workspace;
        if (workspace == null)
        {
            if (!scope.WorkspaceId.HasValue || scope.WorkspaceId.Value <= 0)
            {
                throw new SandboxCustomizationValidationException(
                    $"Sandbox scope '{scope.ScopeCacheKey}' requires a valid Workspace or WorkspaceId.");
            }

            workspace = await _workspaceRepository.GetByIdAsync(scope.WorkspaceId.Value, cancellationToken).ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace #{scope.WorkspaceId.Value} was not found.");
        }

        var (envVars, missingSecrets) = await ResolveEnvironmentVariablesAsync(workspace, scope.SecurityTier, cancellationToken)
            .ConfigureAwait(false);
        var refMounts = await ResolveReferenceMountsAsync(workspace, cancellationToken)
            .ConfigureAwait(false);

        var fingerprint = ComputeEnvironmentFingerprintSha256(envVars);

        if (missingSecrets.Count > 0)
        {
            _logger.LogWarning(
                "Workspace '{WorkspaceName}' ({WorkspaceUid}) has {MissingCount} missing sandbox secret(s) in OS keyring: {SecretNames}.",
                workspace.Name,
                workspace.Uid,
                missingSecrets.Count,
                string.Join(", ", missingSecrets.Select(s => s.Name)));
        }

        return new ResolvedSandboxCustomization(
            EnvironmentVariables: envVars,
            ReferenceMounts: refMounts,
            MissingSecrets: missingSecrets,
            EnvironmentFingerprintSha256: fingerprint,
            IsDisabledForScope: false);
    }

    private async Task<(IReadOnlyList<ResolvedSandboxEnvVar> EnvVars, IReadOnlyList<MissingSandboxSecret> MissingSecrets)> ResolveEnvironmentVariablesAsync(
        Workspace workspace,
        SandboxSecurityTier securityTier,
        CancellationToken cancellationToken)
    {
        var globalDefs = await _repository.GetGlobalEnvVarsAsync(cancellationToken).ConfigureAwait(false);
        var workspaceDefs = await _repository.GetWorkspaceEnvVarsAsync(workspace.Id, cancellationToken).ConfigureAwait(false);
        var bindings = await _repository.GetWorkspaceEnvVarBindingsAsync(workspace.Id, cancellationToken).ConfigureAwait(false);

        var bindingsByDefId = bindings.ToDictionary(b => b.EnvVarDefinitionId);

        SandboxCustomizationValidator.ValidateNoCaseInsensitiveEnvNameCollisions(
            globalDefs.Select(d => d.Name),
            "global sandbox environment variables");
        SandboxCustomizationValidator.ValidateNoCaseInsensitiveEnvNameCollisions(
            workspaceDefs.Select(d => d.Name),
            $"workspace #{workspace.Id} sandbox environment variables");

        // Effective map uses case-sensitive POSIX comparison while rejecting different-case collisions.
        var effective = new Dictionary<string, (SandboxEnvVarDefinition Def, bool FromGlobal)>(StringComparer.Ordinal);
        var effectiveCaseInsensitive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var globalDef in globalDefs)
        {
            SandboxCustomizationValidator.ValidateEnvVarDefinition(globalDef);

            bool isActive;
            if (bindingsByDefId.TryGetValue(globalDef.Id, out var binding))
            {
                isActive = binding.IsEnabled;
            }
            else
            {
                isActive = globalDef.ExposurePolicy == SandboxEnvExposurePolicy.AllWorkspaces;
            }

            if (!isActive)
            {
                continue;
            }

            effective[globalDef.Name] = (globalDef, FromGlobal: true);
            effectiveCaseInsensitive[globalDef.Name] = globalDef.Name;
        }

        foreach (var wsDef in workspaceDefs)
        {
            SandboxCustomizationValidator.ValidateEnvVarDefinition(wsDef);

            if (effectiveCaseInsensitive.TryGetValue(wsDef.Name, out var existingExactName) &&
                !string.Equals(existingExactName, wsDef.Name, StringComparison.Ordinal))
            {
                throw new SandboxCustomizationValidationException(
                    $"Environment variable '{wsDef.Name}' collides case-insensitively with active variable '{existingExactName}' in workspace #{workspace.Id}.");
            }

            // Workspace > Global precedence for exact POSIX name match.
            effective[wsDef.Name] = (wsDef, FromGlobal: false);
            effectiveCaseInsensitive[wsDef.Name] = wsDef.Name;
        }

        var resolved = new List<ResolvedSandboxEnvVar>();
        var missing = new List<MissingSandboxSecret>();

        foreach (var (_, (def, fromGlobal)) in effective.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            if (def.IsSecret &&
                securityTier == SandboxSecurityTier.RestrictedReadOnly &&
                !def.AllowInReadOnlyIdeation)
            {
                continue;
            }

            if (!def.IsSecret)
            {
                var plainValue = def.PlainValue ?? throw new SandboxCustomizationValidationException(
                    $"Non-secret environment variable '{def.Name}' has a null PlainValue.");
                resolved.Add(new ResolvedSandboxEnvVar(def.Name, plainValue, IsSecret: false, fromGlobal, def.Uid)
                {
                    Description = def.Description
                });
                continue;
            }

            var secretValue = fromGlobal
                ? _secretStore.GetGlobalSecret(def.Name)
                : _secretStore.GetWorkspaceSecret(workspace.Uid, def.Name);

            if (string.IsNullOrEmpty(secretValue))
            {
                missing.Add(new MissingSandboxSecret(
                    Name: def.Name,
                    Scope: fromGlobal ? SandboxSecretScope.Global : SandboxSecretScope.Workspace,
                    DefinitionUid: def.Uid,
                    WorkspaceUid: fromGlobal ? null : workspace.Uid,
                    Description: def.Description));
                continue;
            }

            resolved.Add(new ResolvedSandboxEnvVar(def.Name, secretValue, IsSecret: true, fromGlobal, def.Uid)
            {
                Description = def.Description
            });
        }

        return (resolved, missing);
    }

    private async Task<IReadOnlyList<ResolvedSandboxReferenceMount>> ResolveReferenceMountsAsync(
        Workspace workspace,
        CancellationToken cancellationToken)
    {
        var globalMounts = await _repository.GetGlobalReferenceMountsAsync(cancellationToken).ConfigureAwait(false);
        var workspaceMounts = await _repository.GetWorkspaceReferenceMountsAsync(workspace.Id, cancellationToken).ConfigureAwait(false);
        var bindings = await _repository.GetWorkspaceReferenceBindingsAsync(workspace.Id, cancellationToken).ConfigureAwait(false);

        var globalById = globalMounts.ToDictionary(m => m.Id);
        var candidates = new List<(SandboxReferenceMount Mount, string EffectiveAlias, string? Description, bool FromGlobal)>();

        foreach (var binding in bindings)
        {
            if (!globalById.TryGetValue(binding.ReferenceMountId, out var globalMount))
            {
                throw new SandboxCustomizationNotFoundException(
                    $"Global sandbox reference mount #{binding.ReferenceMountId} referenced by workspace #{workspace.Id} binding was not found.");
            }

            SandboxCustomizationValidator.ValidateReferenceMount(globalMount, ownerWorkspaceUid: null);
            SandboxCustomizationValidator.ValidateReferenceBinding(binding, globalMount, workspace.Uid);

            var effectiveAlias = binding.AliasOverride ?? globalMount.Alias;
            var description = binding.DescriptionOverride ?? globalMount.Description;
            candidates.Add((globalMount, effectiveAlias, description, FromGlobal: true));
        }

        foreach (var wsMount in workspaceMounts)
        {
            SandboxCustomizationValidator.ValidateReferenceMount(wsMount, workspace.Uid);
            candidates.Add((wsMount, wsMount.Alias, wsMount.Description, FromGlobal: false));
        }

        SandboxCustomizationValidator.ValidateNoCaseInsensitiveAliasCollisions(
            candidates.Select(c => c.EffectiveAlias),
            $"workspace #{workspace.Id} effective reference mounts");

        var resolved = new List<ResolvedSandboxReferenceMount>(candidates.Count);
        foreach (var (mount, effectiveAlias, description, fromGlobal) in candidates.OrderBy(c => c.EffectiveAlias, StringComparer.OrdinalIgnoreCase))
        {
            var virtualMountPath = SandboxMountTable.BuildVirtualReferenceMountPath(effectiveAlias);

            if (mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
            {
                var targetUid = mount.TargetWorkspaceUid ?? throw new SandboxCustomizationValidationException(
                    $"WorkspaceClone reference mount '{effectiveAlias}' is missing TargetWorkspaceUid.");

                if (targetUid == workspace.Uid)
                {
                    throw new SandboxCustomizationValidationException(
                        $"WorkspaceClone reference mount '{effectiveAlias}' cannot reference its own workspace.");
                }

                var targetWorkspace = await _workspaceRepository.GetByUidAsync(targetUid, cancellationToken).ConfigureAwait(false)
                    ?? throw new SandboxCustomizationNotFoundException(
                        $"Target workspace '{targetUid}' referenced by mount '{effectiveAlias}' was not found.");

                var wslClonePath = _pathResolver.GetAgentWorkingClonePath(targetWorkspace.Id, targetWorkspace.WslDistribution);
                if (string.IsNullOrWhiteSpace(wslClonePath))
                {
                    throw new SandboxCustomizationValidationException(
                        $"Could not resolve working clone path for target workspace '{targetWorkspace.Name}' ({targetUid}).");
                }

                var hostClonePath = _pathResolver.ToHostPath(wslClonePath, targetWorkspace.WslDistribution);
                resolved.Add(new ResolvedSandboxReferenceMount(
                    MountUid: mount.Uid,
                    Alias: effectiveAlias,
                    VirtualMountPath: virtualMountPath,
                    SourceKind: SandboxReferenceSourceKind.WorkspaceClone,
                    HostDirectoryPath: hostClonePath,
                    WslTargetDirectoryPath: wslClonePath,
                    FromGlobal: fromGlobal,
                    TargetWorkspaceUid: targetUid,
                    UsedMachineBindingOverride: false,
                    Description: description));
            }
            else if (mount.SourceKind == SandboxReferenceSourceKind.HostDirectory)
            {
                var overridePath = _machineBindingsStore.GetSandboxReferencePath(mount.Uid);
                var usedOverride = !string.IsNullOrWhiteSpace(overridePath);
                var rawEffectiveHostPath = usedOverride ? overridePath : mount.HostDirectoryPath;
                var effectiveHostPath = SandboxCustomizationValidator.ValidateHostDirectoryPath(rawEffectiveHostPath);
                var wslPath = VirtualMountEntry.ToDefaultWslPath(effectiveHostPath);

                resolved.Add(new ResolvedSandboxReferenceMount(
                    MountUid: mount.Uid,
                    Alias: effectiveAlias,
                    VirtualMountPath: virtualMountPath,
                    SourceKind: SandboxReferenceSourceKind.HostDirectory,
                    HostDirectoryPath: effectiveHostPath,
                    WslTargetDirectoryPath: wslPath,
                    FromGlobal: fromGlobal,
                    TargetWorkspaceUid: null,
                    UsedMachineBindingOverride: usedOverride,
                    Description: description));
            }
            else
            {
                throw new SandboxCustomizationValidationException(
                    $"Unsupported SourceKind '{mount.SourceKind}' for reference mount '{effectiveAlias}'.");
            }
        }

        return resolved;
    }

    public static string ComputeEnvironmentFingerprintSha256(IReadOnlyList<ResolvedSandboxEnvVar> environmentVariables)
    {
        ArgumentNullException.ThrowIfNull(environmentVariables);
        if (environmentVariables.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var entry in environmentVariables.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            builder.Append(entry.Name.Length)
                .Append(':')
                .Append(entry.Name)
                .Append('=')
                .Append(entry.Value.Length)
                .Append(':')
                .Append(entry.Value)
                .Append('\n');
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexStringLower(hashBytes);
    }
}
