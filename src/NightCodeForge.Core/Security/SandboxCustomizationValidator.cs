using System.Text.RegularExpressions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Validates sandbox environment variable definitions, secrets, reference mount aliases,
/// source-kind exclusivity, self-references, and case-insensitive collision rules.
/// </summary>
public static partial class SandboxCustomizationValidator
{
    public const string EnvVarNamePattern = @"^[A-Za-z_][A-Za-z0-9_]*$";
    public const string ReferenceAliasPattern = @"^[a-z0-9][a-z0-9._-]{0,63}$";

    [GeneratedRegex(EnvVarNamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex EnvVarNameRegex();

    [GeneratedRegex(ReferenceAliasPattern, RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceAliasRegex();

    public static SandboxEnvExposurePolicy GetDefaultExposurePolicy(bool isSecret) =>
        SandboxEnvExposurePolicy.OptIn;

    public static bool GetDefaultAllowInReadOnlyIdeation(bool isSecret) => !isSecret;

    public static string NormalizeEnvVarName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name.ToUpperInvariant();
    }

    public static string NormalizeAlias(string alias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        return alias.ToLowerInvariant();
    }

    public static string ValidateEnvVarName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new SandboxCustomizationValidationException("Environment variable name must not be empty or whitespace.");
        }

        if (ContainsControlChar(name))
        {
            throw new SandboxCustomizationValidationException("Environment variable name must not contain control characters or line breaks.");
        }

        if (name.Length > SandboxCustomizationConstants.MaxNameLength)
        {
            throw new SandboxCustomizationValidationException(
                $"Environment variable name '{name}' exceeds maximum length of {SandboxCustomizationConstants.MaxNameLength} characters.");
        }

        if (!EnvVarNameRegex().IsMatch(name))
        {
            throw new SandboxCustomizationValidationException(
                $"Environment variable name '{name}' is invalid. Must match POSIX pattern '{EnvVarNamePattern}'.");
        }

        if (SandboxCustomizationConstants.ReservedEnvironmentVariables.Contains(name))
        {
            throw new SandboxCustomizationValidationException(
                $"Environment variable '{name}' is reserved and cannot be overridden by sandbox customizations.");
        }

        return name;
    }

    public static string ValidatePlainValue(string? value)
    {
        if (value is null)
        {
            throw new SandboxCustomizationValidationException("Non-secret environment variable value must not be null.");
        }

        if (ContainsControlChar(value))
        {
            throw new SandboxCustomizationValidationException("Environment variable value must not contain control characters or line breaks.");
        }

        if (value.Length > SandboxCustomizationConstants.MaxPlainValueLength)
        {
            throw new SandboxCustomizationValidationException(
                $"Environment variable value exceeds maximum length of {SandboxCustomizationConstants.MaxPlainValueLength} characters.");
        }

        return value;
    }

    public static string ValidateSecretValue(string? secretValue)
    {
        if (string.IsNullOrWhiteSpace(secretValue))
        {
            throw new SandboxCustomizationValidationException("Secret value must not be empty or whitespace.");
        }

        if (ContainsControlChar(secretValue))
        {
            throw new SandboxCustomizationValidationException("Secret value must not contain control characters or line breaks.");
        }

        return secretValue;
    }

    public static string? ValidateDescription(string? description)
    {
        if (description is null)
        {
            return null;
        }

        var trimmed = description.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (ContainsControlChar(trimmed))
        {
            throw new SandboxCustomizationValidationException("Description must not contain control characters or line breaks.");
        }

        if (trimmed.Length > SandboxCustomizationConstants.MaxDescriptionLength)
        {
            throw new SandboxCustomizationValidationException(
                $"Description exceeds maximum length of {SandboxCustomizationConstants.MaxDescriptionLength} characters.");
        }

        return trimmed;
    }

    public static void ValidateEnvVarDefinition(SandboxEnvVarDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var name = ValidateEnvVarName(definition.Name);
        definition.Name = name;
        definition.NormalizedName = NormalizeEnvVarName(name);
        definition.Description = ValidateDescription(definition.Description);

        if (definition.IsSecret)
        {
            if (definition.PlainValue is not null)
            {
                throw new SandboxCustomizationValidationException(
                    $"Secret environment variable '{name}' must have a null PlainValue. Secret material must be stored exclusively in the OS keyring.");
            }
        }
        else
        {
            definition.PlainValue = ValidatePlainValue(definition.PlainValue);
        }

        if (!Enum.IsDefined(definition.ExposurePolicy))
        {
            throw new SandboxCustomizationValidationException(
                $"Unsupported ExposurePolicy value '{definition.ExposurePolicy}' for environment variable '{name}'.");
        }
    }

    public static string ValidateReferenceAlias(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            throw new SandboxCustomizationValidationException("Reference mount alias must not be empty or whitespace.");
        }

        if (ContainsControlChar(alias))
        {
            throw new SandboxCustomizationValidationException("Reference mount alias must not contain control characters or line breaks.");
        }

        if (alias.Any(char.IsWhiteSpace))
        {
            throw new SandboxCustomizationValidationException($"Reference mount alias '{alias}' must not contain whitespace.");
        }

        if (alias is "." or "..")
        {
            throw new SandboxCustomizationValidationException($"Reference mount alias '{alias}' is not allowed.");
        }

        if (alias.Contains('/') || alias.Contains('\\'))
        {
            throw new SandboxCustomizationValidationException($"Reference mount alias '{alias}' must not contain path separators.");
        }

        if (alias.Length > SandboxCustomizationConstants.MaxAliasLength)
        {
            throw new SandboxCustomizationValidationException(
                $"Reference mount alias '{alias}' exceeds maximum length of {SandboxCustomizationConstants.MaxAliasLength} characters.");
        }

        if (!ReferenceAliasRegex().IsMatch(alias))
        {
            throw new SandboxCustomizationValidationException(
                $"Reference mount alias '{alias}' is invalid. Must match pattern '{ReferenceAliasPattern}'.");
        }

        if (SandboxCustomizationConstants.ReservedWorkspaceSubpaths.Contains(alias) ||
            alias.StartsWith(SandboxCustomizationConstants.TaskWorktreeAliasPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new SandboxCustomizationValidationException(
                $"Reference mount alias '{alias}' conflicts with a reserved /workspace subpath.");
        }

        return alias;
    }

    public static string ValidateHostDirectoryPath(string? hostDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(hostDirectoryPath))
        {
            throw new SandboxCustomizationValidationException("HostDirectory reference mount requires a non-empty HostDirectoryPath.");
        }

        var trimmed = hostDirectoryPath.Trim();
        if (ContainsControlChar(trimmed))
        {
            throw new SandboxCustomizationValidationException("HostDirectoryPath must not contain control characters or line breaks.");
        }

        if (trimmed.Length > SandboxCustomizationConstants.MaxHostDirectoryPathLength)
        {
            throw new SandboxCustomizationValidationException(
                $"HostDirectoryPath exceeds maximum length of {SandboxCustomizationConstants.MaxHostDirectoryPathLength} characters.");
        }

        return trimmed;
    }

    public static void ValidateReferenceMount(SandboxReferenceMount mount, Guid? ownerWorkspaceUid)
    {
        ArgumentNullException.ThrowIfNull(mount);

        var alias = ValidateReferenceAlias(mount.Alias);
        mount.Alias = alias;
        mount.NormalizedAlias = NormalizeAlias(alias);
        mount.Description = ValidateDescription(mount.Description);

        switch (mount.SourceKind)
        {
            case SandboxReferenceSourceKind.WorkspaceClone:
                if (!mount.TargetWorkspaceUid.HasValue || mount.TargetWorkspaceUid.Value == Guid.Empty)
                {
                    throw new SandboxCustomizationValidationException(
                        $"WorkspaceClone reference mount '{alias}' requires a non-empty TargetWorkspaceUid.");
                }

                if (mount.HostDirectoryPath is not null)
                {
                    throw new SandboxCustomizationValidationException(
                        $"WorkspaceClone reference mount '{alias}' must have a null HostDirectoryPath.");
                }

                if (ownerWorkspaceUid.HasValue && mount.TargetWorkspaceUid.Value == ownerWorkspaceUid.Value)
                {
                    throw new SandboxCustomizationValidationException(
                        $"WorkspaceClone reference mount '{alias}' cannot reference its own owning workspace.");
                }
                break;

            case SandboxReferenceSourceKind.HostDirectory:
                if (mount.TargetWorkspaceUid.HasValue)
                {
                    throw new SandboxCustomizationValidationException(
                        $"HostDirectory reference mount '{alias}' must have a null TargetWorkspaceUid.");
                }

                mount.HostDirectoryPath = ValidateHostDirectoryPath(mount.HostDirectoryPath);
                break;

            default:
                throw new SandboxCustomizationValidationException(
                    $"Unsupported SourceKind value '{mount.SourceKind}' for reference mount '{alias}'.");
        }
    }

    public static void ValidateReferenceBinding(
        WorkspaceSandboxReferenceBinding binding,
        SandboxReferenceMount targetMount,
        Guid workspaceUid)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(targetMount);

        if (targetMount.WorkspaceId.HasValue)
        {
            throw new SandboxCustomizationValidationException(
                $"Reference mount '{targetMount.Alias}' is workspace-scoped and cannot be bound via a global reference binding.");
        }

        if (targetMount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone &&
            targetMount.TargetWorkspaceUid.HasValue &&
            targetMount.TargetWorkspaceUid.Value == workspaceUid)
        {
            throw new SandboxCustomizationValidationException(
                $"Cannot bind WorkspaceClone reference mount '{targetMount.Alias}' to its own target workspace.");
        }

        if (binding.AliasOverride is not null)
        {
            var aliasOverride = ValidateReferenceAlias(binding.AliasOverride);
            binding.AliasOverride = aliasOverride;
            binding.NormalizedAliasOverride = NormalizeAlias(aliasOverride);
        }
        else
        {
            binding.NormalizedAliasOverride = null;
        }

        binding.DescriptionOverride = ValidateDescription(binding.DescriptionOverride);
    }

    public static void ValidateNoCaseInsensitiveEnvNameCollisions(IEnumerable<string> names, string scopeDescription)
    {
        ArgumentNullException.ThrowIfNull(names);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (!seen.Add(name))
            {
                throw new SandboxCustomizationValidationException(
                    $"Duplicate environment variable name (case-insensitive) '{name}' detected in {scopeDescription}.");
            }
        }
    }

    public static void ValidateNoCaseInsensitiveAliasCollisions(IEnumerable<string> aliases, string scopeDescription)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in aliases)
        {
            if (!seen.Add(alias))
            {
                throw new SandboxCustomizationValidationException(
                    $"Duplicate reference mount alias (case-insensitive) '{alias}' detected in {scopeDescription}.");
            }
        }
    }

    private static bool ContainsControlChar(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\0' || ch == '\r' || ch == '\n' || char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }
}
