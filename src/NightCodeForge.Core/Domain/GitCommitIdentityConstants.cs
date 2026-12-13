namespace NightCodeForge.Core.Domain;

/// <summary>
/// Shared constants and helpers for NightCodeForge's deterministic Git author/committer identity.
/// Ensures automated commits succeed even when global or local Git identity is unset,
/// without mutating the user's host repository <c>.git/config</c>.
/// </summary>
public static class GitCommitIdentityConstants
{
    public const string AuthorName = "NightCodeForge";
    public const string AuthorEmail = "nightcodeforge@localhost";

    public const string UserNameConfigKey = "user.name";
    public const string UserEmailConfigKey = "user.email";

    public const string AuthorNameEnvVar = "GIT_AUTHOR_NAME";
    public const string AuthorEmailEnvVar = "GIT_AUTHOR_EMAIL";
    public const string CommitterNameEnvVar = "GIT_COMMITTER_NAME";
    public const string CommitterEmailEnvVar = "GIT_COMMITTER_EMAIL";

    private static readonly string[] IdentityConfigArgumentsArray =
    [
        "-c", $"{UserNameConfigKey}={AuthorName}",
        "-c", $"{UserEmailConfigKey}={AuthorEmail}"
    ];

    private static readonly HashSet<string> GlobalOptionsWithValue = new(StringComparer.Ordinal)
    {
        "-c",
        "-C",
        "--git-dir",
        "--work-tree",
        "--namespace",
        "--exec-path",
        "--super-prefix",
        "--config-env"
    };

    /// <summary>
    /// Per-command Git <c>-c</c> arguments configuring both author and committer identity.
    /// </summary>
    public static readonly IReadOnlyList<string> IdentityConfigArguments = Array.AsReadOnly(IdentityConfigArgumentsArray);

    /// <summary>
    /// Prepends <see cref="IdentityConfigArguments"/> before <paramref name="gitArguments"/>.
    /// </summary>
    public static string[] PrependIdentityConfigArguments(params string[] gitArguments)
    {
        ArgumentNullException.ThrowIfNull(gitArguments);
        var combined = new string[IdentityConfigArgumentsArray.Length + gitArguments.Length];
        Array.Copy(IdentityConfigArgumentsArray, 0, combined, 0, IdentityConfigArgumentsArray.Length);
        Array.Copy(gitArguments, 0, combined, IdentityConfigArgumentsArray.Length, gitArguments.Length);
        return combined;
    }

    /// <summary>
    /// Propagates leading global <c>-c user.name=...</c> and <c>-c user.email=...</c> options into
    /// <c>GIT_AUTHOR_*</c> and <c>GIT_COMMITTER_*</c> environment variables when not already explicitly set,
    /// preventing ambient inherited environment variables from overriding per-command commit identity.
    /// </summary>
    public static void ApplyExplicitConfigIdentityEnvironment(
        IReadOnlyList<string> gitArguments,
        IDictionary<string, string> environmentVariables)
    {
        ArgumentNullException.ThrowIfNull(gitArguments);
        ArgumentNullException.ThrowIfNull(environmentVariables);

        for (var i = 0; i < gitArguments.Count; i++)
        {
            var arg = gitArguments[i];
            if (string.IsNullOrEmpty(arg) || arg == "--" || !arg.StartsWith('-'))
            {
                break;
            }

            string? configAssignment = null;
            if (string.Equals(arg, "-c", StringComparison.Ordinal))
            {
                if (i + 1 >= gitArguments.Count)
                {
                    break;
                }

                configAssignment = gitArguments[++i];
            }
            else if (arg.StartsWith("-c", StringComparison.Ordinal) && arg.Length > 2)
            {
                configAssignment = arg[2..];
            }
            else if (GlobalOptionsWithValue.Contains(arg))
            {
                if (i + 1 >= gitArguments.Count)
                {
                    break;
                }

                i++;
                continue;
            }

            if (configAssignment is null)
            {
                continue;
            }

            if (configAssignment.StartsWith($"{UserNameConfigKey}=", StringComparison.OrdinalIgnoreCase))
            {
                var name = configAssignment[(UserNameConfigKey.Length + 1)..];
                environmentVariables.TryAdd(AuthorNameEnvVar, name);
                environmentVariables.TryAdd(CommitterNameEnvVar, name);
            }
            else if (configAssignment.StartsWith($"{UserEmailConfigKey}=", StringComparison.OrdinalIgnoreCase))
            {
                var email = configAssignment[(UserEmailConfigKey.Length + 1)..];
                environmentVariables.TryAdd(AuthorEmailEnvVar, email);
                environmentVariables.TryAdd(CommitterEmailEnvVar, email);
            }
        }
    }

    /// <summary>
    /// Creates environment variables setting both author and committer name/email to NightCodeForge's identity,
    /// optionally merging with <paramref name="existing"/> variables.
    /// </summary>
    public static IReadOnlyDictionary<string, string> CreateIdentityEnvironmentVariables(
        IReadOnlyDictionary<string, string>? existing = null)
    {
        var env = existing != null
            ? new Dictionary<string, string>(existing, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        env[AuthorNameEnvVar] = AuthorName;
        env[AuthorEmailEnvVar] = AuthorEmail;
        env[CommitterNameEnvVar] = AuthorName;
        env[CommitterEmailEnvVar] = AuthorEmail;
        return env;
    }
}
