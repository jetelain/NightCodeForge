namespace NightCodeForge.Cli.Web;

public static class WebConstants
{
    public const int ExitCodeSuccess = 0;
    public const int ExitCodeFailure = 1;
    public const int ExitCodeUsageOrConfigError = 2;
    public const string HomeRoute = "/";
    public const string WorkspaceRoutePrefix = "/w/";
    public const string GitMarkerName = ".git";
}

public sealed class WebOptions
{
    public string? Page { get; set; }
    public string? InstallDir { get; set; }
    public bool NoStart { get; set; }
    public bool NoOpen { get; set; }
    public bool Root { get; set; }
    public int? TimeoutSeconds { get; set; }
}

public sealed record WebPageTarget(string Route, bool IsGlobalOnly);

/// <summary>
/// Authoritative catalog of supported <c>ncf web [page]</c> shorthand routes.
/// </summary>
public static class WebPageCatalog
{
    private static readonly Dictionary<string, WebPageTarget> Pages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["home"] = new("/", IsGlobalOnly: false),
        ["ideation"] = new("/ideation", IsGlobalOnly: false),
        ["triage"] = new("/triage", IsGlobalOnly: false),
        ["backlog"] = new("/backlog", IsGlobalOnly: false),
        ["tasks"] = new("/tasks", IsGlobalOnly: false),
        ["new"] = new("/tasks/new", IsGlobalOnly: false),
        ["new-task"] = new("/tasks/new", IsGlobalOnly: false),
        ["inspector"] = new("/inspector", IsGlobalOnly: false),
        ["review"] = new("/review", IsGlobalOnly: false),
        ["inbox"] = new("/inbox", IsGlobalOnly: false),
        ["files"] = new("/files", IsGlobalOnly: false),
        ["memory"] = new("/memory", IsGlobalOnly: false),
        ["monitoring"] = new("/monitoring", IsGlobalOnly: false),
        ["transcripts"] = new("/transcripts", IsGlobalOnly: false),
        ["git-sync"] = new("/git-sync", IsGlobalOnly: false),
        ["dev-queue"] = new("/dev-queue", IsGlobalOnly: false),
        ["settings"] = new("/settings", IsGlobalOnly: false),
        ["diagnostics"] = new("/diagnostics/shell", IsGlobalOnly: false),
        ["shell"] = new("/diagnostics/shell", IsGlobalOnly: false),
        ["handoff"] = new("/handoff", IsGlobalOnly: true),
        ["guide"] = new("/guide", IsGlobalOnly: true)
    };

    public static IReadOnlyList<string> SupportedPageNames { get; } = Pages.Keys.ToArray();

    public static bool TryResolve(string? pageName, out WebPageTarget target)
    {
        if (string.IsNullOrWhiteSpace(pageName))
        {
            target = new(WebConstants.HomeRoute, IsGlobalOnly: false);
            return true;
        }

        var trimmed = pageName.Trim();
        if (Pages.TryGetValue(trimmed, out var resolved))
        {
            target = resolved;
            return true;
        }

        target = new(WebConstants.HomeRoute, IsGlobalOnly: false);
        return false;
    }

    public static string BuildRoutePath(WebPageTarget target, int? workspaceId)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (target.IsGlobalOnly || !workspaceId.HasValue)
        {
            return target.Route;
        }

        var prefix = $"{WebConstants.WorkspaceRoutePrefix}{workspaceId.Value}";
        return string.Equals(target.Route, WebConstants.HomeRoute, StringComparison.Ordinal)
            ? prefix
            : $"{prefix}{target.Route}";
    }
}
