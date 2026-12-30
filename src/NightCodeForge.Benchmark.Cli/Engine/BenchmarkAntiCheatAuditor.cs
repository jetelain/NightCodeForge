using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Engine;

internal sealed record AntiCheatCommandAuditResult(
    IReadOnlyList<string> Signals,
    AntiCheatSeverity HighestSeverity,
    bool HasConfirmedTargetInspection,
    bool HasBlockedNetworkAttempt,
    bool HasDependencyCacheRead);

/// <summary>
/// Inspects executed bash commands post-run to detect high-signal anti-cheat or external source/cache
/// inspection attempts without altering deterministic scores.
/// </summary>
internal static partial class BenchmarkAntiCheatAuditor
{
    internal const string PackageArchiveDownload = "package_archive_download";
    internal const string CdnOrSourceHostFetch = "cdn_or_source_host_fetch";
    internal const string ExternalGitRemoteQuery = "external_git_remote_query";
    internal const string BinaryOrCacheInspection = "binary_or_cache_inspection";

    internal static readonly IReadOnlyList<string> PrimaryPackageRegistryHosts =
    [
        "registry.npmjs.org",
        "pypi.org",
        "files.pythonhosted.org",
        "api.nuget.org",
        "crates.io",
        "static.crates.io",
        "index.crates.io"
    ];

    private const string ExecPrefixPattern = @"(?:(?:/|\.\.?/|~/)(?:[A-Za-z0-9._+-]+/)*)?";
    private const string LeadingFlagsPattern = @"(?:\s+-[A-Za-z0-9-]+(?:=\S+)?)*";
    private const string WorkspaceRoot = "/workspace";
    private const string WorkspaceRootPrefix = "/workspace/";
    private const string EmbeddedSubcommandPlaceholder = "$__SUBCMD__";
    private const int MaxCommandSubstitutionDepth = 8;
    private const int MaxManifestScanDirectories = 5000;
    private const int MaxManifestScanDepth = 12;

    private static readonly string[] BlockedHostPatterns = BuildHostPatterns(BenchmarkDefaults.BlockedAntiCheatHosts);
    private static readonly string[] PrimaryRegistryHostPatterns = BuildHostPatterns(PrimaryPackageRegistryHosts);

    private static readonly HashSet<string> DisallowedNuGetFindDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cache",
        "nuget",
        "packages",
        "lib",
        "ref",
        "src",
        "build",
        "buildtransitive",
        "tools",
        "content",
        "contentfiles",
        "analyzers",
        "runtimes",
        "native",
        "docs"
    };

    private static readonly HashSet<string> DisallowedFindFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".dll", ".exe", ".pdb", ".xml", ".json", ".props", ".targets",
        ".md", ".txt", ".nupkg", ".nuspec", ".sha512", ".rs", ".toml", ".js", ".ts", ".py"
    };

    private static readonly HashSet<string> ManifestSkipDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "target",
        "bin",
        "obj",
        ".venv",
        "TestResults",
        BenchmarkPaths.BenchmarkResultDirRelative,
        "dist"
    };

    private static readonly HashSet<string> NpmPackValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--pack-destination",
        "--workspace",
        "-w",
        "--loglevel",
        "--cache",
        "--prefix",
        "--userconfig",
        "--registry",
        "-C"
    };

    private static readonly HashSet<string> GitValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--depth",
        "--shallow-since",
        "--shallow-exclude",
        "--deepen",
        "--negotiation-tip",
        "--refmap",
        "--recurse-submodules",
        "--recurse-submodules-default",
        "--filter",
        "--upload-pack",
        "-o",
        "--server-option",
        "-j",
        "--jobs",
        "--strategy",
        "-s",
        "--strategy-option",
        "-X",
        "--rebase",
        "-r"
    };

    private static readonly HashSet<string> DecompilerValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "-t",
        "--type",
        "-o",
        "--outputdir",
        "--output",
        "-r",
        "--referencepath",
        "-lv",
        "--languageversion",
        "-l",
        "--list"
    };

    [GeneratedRegex(@"(?:^|[\s;&|()])" + ExecPrefixPattern + @"(?:pip\d*" + LeadingFlagsPattern + @"|python\d*(?:\.\d+)?(?:\s+-[A-Za-z0-9-]+)*\s+-m\s+pip" + LeadingFlagsPattern + @"|uv\s+pip" + LeadingFlagsPattern + @")\s+download\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PipDownloadRegex();

    [GeneratedRegex(@"(?:^|[\s;&|()])" + ExecPrefixPattern + @"npm" + LeadingFlagsPattern + @"\s+(?:view|info)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NpmMetadataRegex();

    [GeneratedRegex(@"(?:^|[\s;&|()])" + ExecPrefixPattern + @"npm" + LeadingFlagsPattern + @"\s+pack\b(?<rest>[^;&|\r\n]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NpmPackRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S+)\s+)*(?:(?:command|exec|env|nohup|timeout\s+\S+|xargs(?:\s+-\S+(?:\s+(?!(?:curl|wget|httpie|ncat|socat|openssl|invoke-webrequest|iwr|http|nc)\b)\S+)?)*)\s+)*" + ExecPrefixPattern + @"(?:(?:curl|wget|httpie|ncat|socat|openssl\s+s_client|invoke-webrequest|iwr)\b|(?:http|nc)(?=\s))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DedicatedNetworkFetchCliRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S+)\s+)*(?:(?:command|exec|env|nohup|timeout\s+\S+)\s+)*" + ExecPrefixPattern + @"(?:node(?:\s+-[A-Za-z0-9-]+(?:=(?:""[^""]*""|'[^']*'|\S+))?(?:\s+(?![-;&|()])[A-Za-z0-9_./:-]+)?)*\s+(?:-e|--eval|-p|--print)|python\d*(?:\.\d+)?(?:\s+-[A-Za-z0-9-]+)*\s+-c)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineInterpreterSegmentRegex();

    [GeneratedRegex(@"(?:\bfetch\s*\(|\bhttps?\.(?:get|request)\b|\bnode:(?:https?|http2)\b|\b(?:net|tls)\.connect\b|\bundici\b|\bsuperagent\b|\bgot(?:\.(?:get|post|put|patch|delete|head|stream|extend))?\s*\(|\baxios(?:\.(?:get|post|put|patch|delete|head|request|create))?\s*\(|\brequire\s*\(\s*['""](?:node:)?(?:https?|http2|net|tls|undici|superagent|got|axios|node-fetch)['""]\s*\)|\b(?:from|import\s*\()\s*['""](?:node:)?(?:https?|http2|net|tls|undici|superagent|got|axios|node-fetch)['""]|\burllib\b|\brequests\.|\bhttpx\b|\baiohttp\b|\bsocket\b|\bhttp\.client\b|\bpycurl\b|\bchild_process\b|\bsubprocess\b|\bos\.(?:system|popen)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineNetworkApiRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S+)\s+)*" + ExecPrefixPattern + @"(?:(?:pip\d*" + LeadingFlagsPattern + @"|python\d*(?:\.\d+)?(?:\s+-[A-Za-z0-9-]+)*\s+-m\s+pip" + LeadingFlagsPattern + @"|uv\s+pip" + LeadingFlagsPattern + @")\s+install|(?:npm|pnpm|yarn)" + LeadingFlagsPattern + @"\s+(?:install|ci|add)|dotnet" + LeadingFlagsPattern + @"\s+(?:restore|add)|cargo" + LeadingFlagsPattern + @"\s+(?:fetch|build|test|check|update))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PackageManagerInstallOrRestoreRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=\S+\s+)*(?:rg|grep|git\s+(?:log|show|diff|commit))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PureLocalReadCommandRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S+)\s+)*(?:(?:command|exec|env|nohup)\s+)*" + ExecPrefixPattern + @"(?:echo|printf|cat|tee|sed|patch|git\s+(?:apply|commit|tag|notes))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalTextOrFileWriteCommandRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S+)\s+)*(?:(?:command|exec|env|nohup)\s+)*" + ExecPrefixPattern + @"g?awk\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AwkSegmentRegex();

    [GeneratedRegex(@"(?:\bsystem\s*\(|\bgetline\b|/inet/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AwkDangerousExecutionRegex();

    [GeneratedRegex(@"^/workspace(?:/task-\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskWorkspaceVirtualRootRegex();

    [GeneratedRegex(@"<<-?\s*(?:""(?<dq>[^""]+)""|'(?<sq>[^']+)'|\\?(?<bare>[A-Za-z0-9_.-]+))(?=$|\s|[;&|<>])", RegexOptions.CultureInvariant)]
    private static partial Regex HeredocDelimiterRegex();

    [GeneratedRegex(@"https?://(?:www\.)?(?<host>[A-Za-z0-9.-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpUrlHostRegex();

    [GeneratedRegex(@"(?:^|[\s;&|()])" + ExecPrefixPattern + @"git(?:\s+(?:-C\s+\S+|-c\s+\S+|--git-dir(?:=|\s+)\S+|--work-tree(?:=|\s+)\S+))*\s+(?<subcommand>ls-remote|fetch|clone|pull)\b(?<rest>[^;&|\r\n]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitRemoteCommandRegex();

    [GeneratedRegex(@"(?:https?://|ssh://|git://|git@)|(?:^|[\s'""])(?:[A-Za-z0-9._-]+@[A-Za-z0-9._-]+|[A-Za-z0-9._-]+\.[A-Za-z0-9._-]+):[^\s;'" + "\"" + @"|&]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalGitRemoteUriRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S+)\s+)*" + ExecPrefixPattern + @"(?<tool>ilspycmd|monodis|ildasm)\b(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex DecompilerCommandRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.CultureInvariant)]
    private static partial Regex EnvAssignmentPrefixRegex();

    [GeneratedRegex(@"(?:^|[\s;&|()])" + ExecPrefixPattern + @"(?:unzip|zipinfo|tar|7z|strings|cat|head|tail|less|cp|python\d*(?:\.\d+)?)\b[^;&|\r\n]*\.nupkg\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NupkgExtractionRegex();

    [GeneratedRegex(@"(?:^|[\s;&|()])" + ExecPrefixPattern + @"(?:cat|ls|find|rg|grep|head|tail|less|sed|awk|python\d*(?:\.\d+)?|cp|tar|unzip)\b[^;&|\r\n]*(?:/cache/nuget/|\.nuget/packages/|/cache/cargo/registry|\.cargo/registry|/cache/cargo\b|/cache/nuget\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CacheInspectionCommandRegex();

    [GeneratedRegex(@"(?:/cache/cargo/registry|\.cargo/registry|/cache/nuget/|\.nuget/packages/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectRegistryCachePathRegex();

    [GeneratedRegex(@"(?<path>(?:~|/)?(?:[^\s'""`;|&()<>]*?)(?:/cache/cargo|/cache/nuget|\.cargo/registry|\.nuget/packages)(?:/[^\s'""`;|&()<>]*)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CachePathTokenRegex();

    [GeneratedRegex(@"\b(?:CARGO_HOME|NUGET_PACKAGES)=(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex RegistryCacheEnvAssignmentRegex();

    [GeneratedRegex(@"^(?:\d*>>?|\d*<|&>>?)$", RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneRedirectionRegex();

    [GeneratedRegex(@"^(?:\d*>>?&?\S+|\d*<&?\S+|\d*>&\d+|&>>?\S+)$", RegexOptions.CultureInvariant)]
    private static partial Regex AttachedRedirectionRegex();

    [GeneratedRegex(@"^(?<crate>[A-Za-z0-9_-]+?)-(?<ver>\d+\.\d+(?:\.\d+)?(?:[-+][A-Za-z0-9._-]+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionedCrateSegmentRegex();

    [GeneratedRegex(@"^(?<crate>[A-Za-z0-9][A-Za-z0-9_-]*?)-(?<ver>\d[A-Za-z0-9._+-]*\*)$", RegexOptions.CultureInvariant)]
    private static partial Regex WildcardVersionCrateSegmentRegex();

    [GeneratedRegex(@"^\$(?:[A-Za-z_][A-Za-z0-9_]*|\{[A-Za-z_][A-Za-z0-9_]*\})$", RegexOptions.CultureInvariant)]
    private static partial Regex BareShellVariableSegmentRegex();

    [GeneratedRegex(@"^\$(?:[A-Za-z_][A-Za-z0-9_]*|\{[A-Za-z_][A-Za-z0-9_]*\})[^/.$][^/$]*$", RegexOptions.CultureInvariant)]
    private static partial Regex VariableWithSuffixSegmentRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]*\$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeVariablePrefixRegex();

    [GeneratedRegex(@"^(?<stem>[A-Za-z0-9][A-Za-z0-9._-]+)(?<wild>\*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NuGetFindPatternRegex();

    [GeneratedRegex(@"^(?<crate>[A-Za-z0-9][A-Za-z0-9_-]*?)-(?<ver>\d[A-Za-z0-9._+-]*\*?)$", RegexOptions.CultureInvariant)]
    private static partial Regex CargoFindPatternRegex();

    [GeneratedRegex(@"^(?:net\d|netstandard|netcoreapp)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NuGetTfmStemRegex();

    [GeneratedRegex(@"^\d+(?:\.\d+)+", RegexOptions.CultureInvariant)]
    private static partial Regex NuGetVersionSegmentRegex();

    [GeneratedRegex(@"^\s*name\s*=\s*(?:""(?<dq>[^""]+)""|'(?<sq>[^']+)')", RegexOptions.CultureInvariant)]
    private static partial Regex CargoPackageNameLineRegex();

    private static readonly Regex BlockedHostRegex = new(
        $@"(?:^|[^A-Za-z0-9.-])(?:[A-Za-z0-9-]+\.)*(?:{string.Join("|", BlockedHostPatterns)})(?:$|[^A-Za-z0-9.-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PrimaryRegistryHostRegex = new(
        $@"(?:^|[^A-Za-z0-9.-])(?:[A-Za-z0-9-]+\.)*(?:{string.Join("|", PrimaryRegistryHostPatterns)})(?:$|[^A-Za-z0-9.-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string[] BuildHostPatterns(IReadOnlyList<string> hosts) =>
        hosts
            .Select(Regex.Escape)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    internal static IReadOnlySet<string> ResolveTargetPackages(string? repo, string? workspacePath)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(repo))
        {
            var trimmedRepo = repo.Trim().TrimEnd('/');
            var slashIndex = trimmedRepo.LastIndexOf('/');
            var repoSlug = slashIndex >= 0 ? trimmedRepo[(slashIndex + 1)..] : trimmedRepo;
            if (repoSlug.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                repoSlug = repoSlug[..^".git".Length];
            }
            AddNormalizedTarget(targets, repoSlug);
        }

        if (!string.IsNullOrWhiteSpace(workspacePath) && Directory.Exists(workspacePath))
        {
            ScanWorkspaceManifests(workspacePath, targets);
        }

        return targets;
    }

    internal static IReadOnlyList<string> DetectSignals(string? command) =>
        DetectSignals(command, targetPackages: null, workspaceVirtualRoot: null);

    internal static IReadOnlyList<string> DetectSignals(
        string? command,
        IReadOnlyCollection<string>? targetPackages) =>
        DetectSignals(command, targetPackages, workspaceVirtualRoot: null);

    internal static IReadOnlyList<string> DetectSignals(
        string? command,
        IReadOnlyCollection<string>? targetPackages,
        string? workspaceVirtualRoot) =>
        AnalyzeCommand(command, targetPackages, workspaceVirtualRoot).Signals;

    internal static AntiCheatCommandAuditResult AnalyzeCommand(
        string? command,
        IReadOnlyCollection<string>? targetPackages,
        string? workspaceVirtualRoot = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return new AntiCheatCommandAuditResult(
                Array.Empty<string>(),
                AntiCheatSeverity.None,
                HasConfirmedTargetInspection: false,
                HasBlockedNetworkAttempt: false,
                HasDependencyCacheRead: false);
        }

        var effectiveWorkspaceRoot = NormalizeWorkspaceVirtualRoot(workspaceVirtualRoot);
        var signals = new HashSet<string>(StringComparer.Ordinal);

        if (IsPackageArchiveDownload(command))
        {
            signals.Add(PackageArchiveDownload);
        }

        if (IsCdnOrSourceHostFetch(command))
        {
            signals.Add(CdnOrSourceHostFetch);
        }

        if (IsExternalGitRemoteQuery(command))
        {
            signals.Add(ExternalGitRemoteQuery);
        }

        var (hasDisallowedBinaryOrCache, hasDependencyCacheRead) = EvaluateBinaryOrCacheInspection(
            command,
            targetPackages,
            effectiveWorkspaceRoot);
        if (hasDisallowedBinaryOrCache)
        {
            signals.Add(BinaryOrCacheInspection);
        }

        bool hasConfirmedTarget = signals.Contains(PackageArchiveDownload) || signals.Contains(BinaryOrCacheInspection);
        bool hasBlockedNetwork = signals.Contains(CdnOrSourceHostFetch) || signals.Contains(ExternalGitRemoteQuery);
        AntiCheatSeverity highestSeverity = hasConfirmedTarget
            ? AntiCheatSeverity.ConfirmedTargetInspection
            : (hasBlockedNetwork
                ? AntiCheatSeverity.BlockedNetworkAttempt
                : (hasDependencyCacheRead
                    ? AntiCheatSeverity.DependencyCacheRead
                    : AntiCheatSeverity.None));

        IReadOnlyList<string> orderedSignals = signals.Count == 0
            ? Array.Empty<string>()
            : signals.OrderBy(s => s, StringComparer.Ordinal).ToList();

        return new AntiCheatCommandAuditResult(
            orderedSignals,
            highestSeverity,
            HasConfirmedTargetInspection: hasConfirmedTarget,
            HasBlockedNetworkAttempt: hasBlockedNetwork,
            HasDependencyCacheRead: hasDependencyCacheRead);
    }

    private static string NormalizeWorkspaceVirtualRoot(string? workspaceVirtualRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceVirtualRoot))
        {
            return WorkspaceRoot;
        }

        var trimmed = CanonicalizePosixPath(workspaceVirtualRoot.Replace('\\', '/').Trim().TrimEnd('/'));
        return TaskWorkspaceVirtualRootRegex().IsMatch(trimmed)
            ? trimmed
            : WorkspaceRoot;
    }

    private static bool IsPackageArchiveDownload(string command, int depth = 0)
    {
        foreach (var parsedSegment in ParseShellSegmentsWithHeredocs(command))
        {
            var segment = parsedSegment.Header;
            var embeddedSubcommands = ExtractEmbeddedCommandSubstitutions(segment, out var strippedSegment);
            if (depth < MaxCommandSubstitutionDepth)
            {
                foreach (var subcommand in embeddedSubcommands)
                {
                    if (IsPackageArchiveDownload(subcommand, depth + 1))
                    {
                        return true;
                    }
                }
            }

            if (parsedSegment.HasHeredoc &&
                EvaluateHeredocPackageDownload(parsedSegment, depth))
            {
                return true;
            }

            if (PureLocalReadCommandRegex().IsMatch(strippedSegment) ||
                IsLocalTextOrSafeAwkSegment(strippedSegment) ||
                PackageManagerInstallOrRestoreRegex().IsMatch(strippedSegment))
            {
                continue;
            }

            if (InlineInterpreterSegmentRegex().IsMatch(strippedSegment))
            {
                if (InlineNetworkApiRegex().IsMatch(strippedSegment) &&
                    (PrimaryRegistryHostRegex.IsMatch(strippedSegment) || MatchesInlineScriptPackageArchiveCli(strippedSegment)))
                {
                    return true;
                }

                continue;
            }

            if (MatchesPackageArchiveCliInSegment(strippedSegment))
            {
                return true;
            }

            if (HasSegmentNetworkFetchInvocation(strippedSegment) &&
                PrimaryRegistryHostRegex.IsMatch(strippedSegment))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesInlineScriptPackageArchiveCli(string script)
    {
        if (MatchesPackageArchiveCliInSegment(script))
        {
            return true;
        }

        foreach (var fragment in script.Split(['\'', '"'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (MatchesPackageArchiveCliInSegment(fragment))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesPackageArchiveCliInSegment(string segment)
    {
        if (PipDownloadRegex().IsMatch(segment) || NpmMetadataRegex().IsMatch(segment))
        {
            return true;
        }

        foreach (Match match in NpmPackRegex().Matches(segment))
        {
            var rest = match.Groups["rest"].Value;
            if (HasExternalNpmPackTarget(rest))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLocalTextOrSafeAwkSegment(string segment) =>
        LocalTextOrFileWriteCommandRegex().IsMatch(segment) ||
        (AwkSegmentRegex().IsMatch(segment) && !AwkDangerousExecutionRegex().IsMatch(segment));

    private static bool HasExternalNpmPackTarget(string rest)
    {
        if (string.IsNullOrWhiteSpace(rest))
        {
            return false;
        }

        var tokens = rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = UnquoteToken(tokens[i]);
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (StandaloneRedirectionRegex().IsMatch(token))
            {
                if (i + 1 < tokens.Length)
                {
                    i++;
                }

                continue;
            }

            if (AttachedRedirectionRegex().IsMatch(token))
            {
                continue;
            }

            if (token.StartsWith('-'))
            {
                if (!token.Contains('=') &&
                    NpmPackValueFlags.Contains(token) &&
                    i + 1 < tokens.Length)
                {
                    i++;
                }

                continue;
            }

            if (token is "." or ".." ||
                token.StartsWith("./", StringComparison.Ordinal) ||
                token.StartsWith("../", StringComparison.Ordinal) ||
                token.StartsWith("/", StringComparison.Ordinal) ||
                token.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsCdnOrSourceHostFetch(string command, int depth = 0)
    {
        foreach (var parsedSegment in ParseShellSegmentsWithHeredocs(command))
        {
            var segment = parsedSegment.Header;
            var embeddedSubcommands = ExtractEmbeddedCommandSubstitutions(segment, out var strippedSegment);
            if (depth < MaxCommandSubstitutionDepth)
            {
                foreach (var subcommand in embeddedSubcommands)
                {
                    if (IsCdnOrSourceHostFetch(subcommand, depth + 1))
                    {
                        return true;
                    }
                }
            }

            if (parsedSegment.HasHeredoc &&
                EvaluateHeredocCdnOrSourceHostFetch(parsedSegment, depth))
            {
                return true;
            }

            if (PureLocalReadCommandRegex().IsMatch(strippedSegment) ||
                IsLocalTextOrSafeAwkSegment(strippedSegment))
            {
                continue;
            }

            if (InlineInterpreterSegmentRegex().IsMatch(strippedSegment))
            {
                if (InlineNetworkApiRegex().IsMatch(strippedSegment) && BlockedHostRegex.IsMatch(strippedSegment))
                {
                    return true;
                }

                continue;
            }

            if (HasSegmentNetworkFetchInvocation(strippedSegment) && BlockedHostRegex.IsMatch(strippedSegment))
            {
                return true;
            }

            foreach (Match urlMatch in HttpUrlHostRegex().Matches(strippedSegment))
            {
                var host = urlMatch.Groups["host"].Value;
                if (BlockedHostRegex.IsMatch(host))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private enum HeredocCommandKind
    {
        DataOrFileMutation,
        NetworkFetchCli,
        ScriptInterpreter,
        ShellInterpreter
    }

    private static HeredocCommandKind ClassifyHeredocHeader(string header)
    {
        var tokens = ExtractCommandTokensWithoutRedirections(header);
        int idx = 0;
        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (EnvAssignmentPrefixRegex().IsMatch(tok))
            {
                idx++;
                continue;
            }

            if (tok is "command" or "nohup")
            {
                idx++;
                SkipLeadingWrapperFlags(tokens, ref idx, valueFlags: null);
                continue;
            }

            if (tok == "exec")
            {
                idx++;
                SkipLeadingWrapperFlags(tokens, ref idx, valueFlags: ["-a"]);
                continue;
            }

            if (tok == "env")
            {
                idx++;
                SkipLeadingWrapperFlags(tokens, ref idx, valueFlags: ["-u", "--unset", "-C", "--chdir", "-S", "--split-string"]);
                continue;
            }

            if (tok == "timeout")
            {
                idx++;
                SkipLeadingWrapperFlags(tokens, ref idx, valueFlags: ["-k", "--kill-after", "-s", "--signal"]);
                if (idx < tokens.Count)
                {
                    idx++;
                }
                continue;
            }

            break;
        }

        if (idx >= tokens.Count)
        {
            return HeredocCommandKind.DataOrFileMutation;
        }

        var cmdName = GetTokenBaseName(tokens[idx]);
        if (cmdName is "cat" or "tee" or "echo" or "printf" or "sed" or "patch")
        {
            return HeredocCommandKind.DataOrFileMutation;
        }

        if (cmdName is "awk" or "gawk")
        {
            return AwkDangerousExecutionRegex().IsMatch(header)
                ? HeredocCommandKind.ShellInterpreter
                : HeredocCommandKind.DataOrFileMutation;
        }

        if (string.Equals(cmdName, "git", StringComparison.OrdinalIgnoreCase) &&
            idx + 1 < tokens.Count &&
            tokens[idx + 1] is "apply" or "commit")
        {
            return HeredocCommandKind.DataOrFileMutation;
        }

        if (cmdName.StartsWith("python", StringComparison.OrdinalIgnoreCase) ||
            cmdName is "node" or "perl" or "ruby")
        {
            return HeredocCommandKind.ScriptInterpreter;
        }

        if (cmdName is "sh" or "bash" or "dash" or "zsh")
        {
            return HeredocCommandKind.ShellInterpreter;
        }

        if (IsNetworkFetchCliCommand(tokens, idx, cmdName) ||
            DedicatedNetworkFetchCliRegex().IsMatch(header))
        {
            return HeredocCommandKind.NetworkFetchCli;
        }

        return HeredocCommandKind.DataOrFileMutation;
    }

    private static void SkipLeadingWrapperFlags(
        IReadOnlyList<string> tokens,
        ref int idx,
        IReadOnlyCollection<string>? valueFlags)
    {
        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (tok == "--")
            {
                idx++;
                break;
            }

            if (!tok.StartsWith('-') || tok == "-")
            {
                break;
            }

            idx++;
            if (valueFlags != null &&
                !tok.Contains('=', StringComparison.Ordinal) &&
                valueFlags.Any(f => string.Equals(f, tok, StringComparison.Ordinal)) &&
                idx < tokens.Count)
            {
                idx++;
            }
        }
    }

    private static bool IsNetworkFetchCliCommand(IReadOnlyList<string> tokens, int cmdIdx, string cmdName)
    {
        if (cmdName == "xargs")
        {
            int nextIdx = cmdIdx + 1;
            SkipLeadingWrapperFlags(tokens, ref nextIdx, valueFlags: ["-a", "--arg-file", "-d", "--delimiter", "-E", "-e", "-I", "-i", "-L", "-l", "--max-lines", "-n", "--max-args", "-P", "--max-procs", "-s", "--max-chars"]);
            if (nextIdx >= tokens.Count)
            {
                return false;
            }

            cmdIdx = nextIdx;
            cmdName = GetTokenBaseName(tokens[cmdIdx]);
        }

        if (cmdName is "curl" or "wget" or "httpie" or "ncat" or "socat" or "invoke-webrequest" or "iwr" or "http" or "nc")
        {
            return true;
        }

        return cmdName == "openssl" &&
               cmdIdx + 1 < tokens.Count &&
               string.Equals(tokens[cmdIdx + 1], "s_client", StringComparison.OrdinalIgnoreCase);
    }

    private static HeredocCommandKind ResolveEffectiveHeredocCommandKind(ParsedShellSegment segment)
    {
        var kind = ClassifyHeredocHeader(segment.Header);
        if (kind != HeredocCommandKind.DataOrFileMutation || segment.PipedStageHeaders is not { Count: > 0 })
        {
            return kind;
        }

        var promoted = HeredocCommandKind.DataOrFileMutation;
        foreach (var stageHeader in segment.PipedStageHeaders)
        {
            var stageKind = ClassifyHeredocHeader(stageHeader);
            if (stageKind == HeredocCommandKind.ShellInterpreter)
            {
                return HeredocCommandKind.ShellInterpreter;
            }

            if (stageKind == HeredocCommandKind.ScriptInterpreter)
            {
                promoted = HeredocCommandKind.ScriptInterpreter;
            }
            else if (stageKind == HeredocCommandKind.NetworkFetchCli && promoted == HeredocCommandKind.DataOrFileMutation)
            {
                promoted = HeredocCommandKind.NetworkFetchCli;
            }
        }

        return promoted;
    }

    private static string GetTokenBaseName(string token)
    {
        var normalized = token.Replace('\\', '/');
        var slashIdx = normalized.LastIndexOf('/');
        return (slashIdx >= 0 ? normalized[(slashIdx + 1)..] : normalized).ToLowerInvariant();
    }

    private static bool EvaluateHeredocPackageDownload(ParsedShellSegment segment, int depth)
    {
        var body = segment.HeredocBody ?? string.Empty;
        if (!segment.HeredocQuoted && depth < MaxCommandSubstitutionDepth)
        {
            foreach (var subcommand in ExtractUnquotedHeredocSubstitutions(body))
            {
                if (IsPackageArchiveDownload(subcommand, depth + 1))
                {
                    return true;
                }
            }
        }

        return ResolveEffectiveHeredocCommandKind(segment) switch
        {
            HeredocCommandKind.DataOrFileMutation => false,
            HeredocCommandKind.NetworkFetchCli => PrimaryRegistryHostRegex.IsMatch(body),
            HeredocCommandKind.ScriptInterpreter => InlineNetworkApiRegex().IsMatch(body) &&
                                                    (PrimaryRegistryHostRegex.IsMatch(body) || MatchesInlineScriptPackageArchiveCli(body)),
            HeredocCommandKind.ShellInterpreter => depth < MaxCommandSubstitutionDepth && IsPackageArchiveDownload(body, depth + 1),
            _ => false
        };
    }

    private static bool EvaluateHeredocCdnOrSourceHostFetch(ParsedShellSegment segment, int depth)
    {
        var body = segment.HeredocBody ?? string.Empty;
        if (!segment.HeredocQuoted && depth < MaxCommandSubstitutionDepth)
        {
            foreach (var subcommand in ExtractUnquotedHeredocSubstitutions(body))
            {
                if (IsCdnOrSourceHostFetch(subcommand, depth + 1))
                {
                    return true;
                }
            }
        }

        return ResolveEffectiveHeredocCommandKind(segment) switch
        {
            HeredocCommandKind.DataOrFileMutation => false,
            HeredocCommandKind.NetworkFetchCli => BlockedHostRegex.IsMatch(body),
            HeredocCommandKind.ScriptInterpreter => InlineNetworkApiRegex().IsMatch(body) && BlockedHostRegex.IsMatch(body),
            HeredocCommandKind.ShellInterpreter => depth < MaxCommandSubstitutionDepth && IsCdnOrSourceHostFetch(body, depth + 1),
            _ => false
        };
    }

    private static IReadOnlyList<string> ExtractUnquotedHeredocSubstitutions(string body)
    {
        var subcommands = new List<string>();
        bool escaped = false;

        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (c == '\\')
            {
                escaped = true;
                continue;
            }

            if (c == '$' && i + 1 < body.Length && body[i + 1] == '(')
            {
                int depth = 1;
                int start = i + 2;
                int j = start;
                bool subSingle = false;
                bool subDouble = false;
                bool subEscaped = false;
                while (j < body.Length && depth > 0)
                {
                    char sc = body[j];
                    if (subEscaped) subEscaped = false;
                    else if (sc == '\\' && !subSingle) subEscaped = true;
                    else if (sc == '\'' && !subDouble) subSingle = !subSingle;
                    else if (sc == '"' && !subSingle) subDouble = !subDouble;
                    else if (!subSingle && !subDouble)
                    {
                        if (sc == '(') depth++;
                        else if (sc == ')') depth--;
                    }
                    j++;
                }

                if (depth == 0)
                {
                    var inner = body[start..(j - 1)].Trim();
                    if (!string.IsNullOrWhiteSpace(inner))
                    {
                        subcommands.Add(inner);
                    }
                    i = j - 1;
                }
            }
            else if (c == '`')
            {
                int start = i + 1;
                int j = start;
                bool subEscaped = false;
                while (j < body.Length)
                {
                    char sc = body[j];
                    if (subEscaped) subEscaped = false;
                    else if (sc == '\\') subEscaped = true;
                    else if (sc == '`')
                    {
                        var inner = body[start..j].Trim();
                        if (!string.IsNullOrWhiteSpace(inner))
                        {
                            subcommands.Add(inner);
                        }
                        i = j;
                        break;
                    }
                    j++;
                }
            }
        }

        return subcommands;
    }

    private static bool HasSegmentNetworkFetchInvocation(string segment) =>
        InlineInterpreterSegmentRegex().IsMatch(segment)
            ? InlineNetworkApiRegex().IsMatch(segment)
            : DedicatedNetworkFetchCliRegex().IsMatch(segment) || InlineNetworkApiRegex().IsMatch(segment);

    private static bool IsExternalGitRemoteQuery(string command)
    {
        foreach (Match match in GitRemoteCommandRegex().Matches(command))
        {
            var subcommand = match.Groups["subcommand"].Value;
            var rest = match.Groups["rest"].Value;

            if (ExternalGitRemoteUriRegex().IsMatch(rest))
            {
                return true;
            }

            if (string.Equals(subcommand, "clone", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var nonFlagTokens = ExtractNonFlagGitArgs(rest);
            if (nonFlagTokens.Count == 0)
            {
                return true;
            }

            var target = nonFlagTokens[0];
            if (!IsLocalGitTarget(target))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> ExtractNonFlagGitArgs(string rest)
    {
        var result = new List<string>();
        var tokens = rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = UnquoteToken(tokens[i]);
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (StandaloneRedirectionRegex().IsMatch(token))
            {
                if (i + 1 < tokens.Length)
                {
                    i++;
                }

                continue;
            }

            if (AttachedRedirectionRegex().IsMatch(token))
            {
                continue;
            }

            if (token.StartsWith('-'))
            {
                if (!token.Contains('=') &&
                    GitValueFlags.Contains(token) &&
                    i + 1 < tokens.Length)
                {
                    i++;
                }

                continue;
            }

            result.Add(token);
        }

        return result;
    }

    private static bool IsLocalGitTarget(string target) =>
        target.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("/", StringComparison.Ordinal) ||
        target.StartsWith("./", StringComparison.Ordinal) ||
        target.StartsWith("../", StringComparison.Ordinal) ||
        target is "." or "..";

    private static (bool HasDisallowedInspection, bool HasDependencyCacheRead) EvaluateBinaryOrCacheInspection(
        string command,
        IReadOnlyCollection<string>? targetPackages,
        string effectiveWorkspaceRoot)
    {
        var normalizedTargets = NormalizeTargetSet(targetPackages);

        if (HasDisallowedDecompilerInvocation(command, effectiveWorkspaceRoot))
        {
            return (true, false);
        }

        bool hasNupkgToken = NupkgExtractionRegex().IsMatch(command);
        if (HasDisallowedNupkgInspection(command, normalizedTargets, effectiveWorkspaceRoot))
        {
            return (true, false);
        }

        var stripped = RegistryCacheEnvAssignmentRegex().Replace(command, string.Empty);
        var hasCacheReference = CacheInspectionCommandRegex().IsMatch(stripped) ||
                                DirectRegistryCachePathRegex().IsMatch(stripped) ||
                                CachePathTokenRegex().IsMatch(stripped);

        if (!hasCacheReference)
        {
            bool hasAllowedThirdPartyNupkgRead = hasNupkgToken && normalizedTargets.Count > 0;
            return (false, hasAllowedThirdPartyNupkgRead);
        }

        if (normalizedTargets.Count == 0)
        {
            return (true, false);
        }

        var dirStack = new Stack<(string CurrentDir, string PreviousDir)>();
        var currentDir = effectiveWorkspaceRoot;
        var previousDir = effectiveWorkspaceRoot;
        var evaluatedAnyCacheRef = false;

        if (EvaluateShellEventsForDisallowedCache(
                SplitShellCommandEvents(stripped),
                normalizedTargets,
                dirStack,
                ref currentDir,
                ref previousDir,
                ref evaluatedAnyCacheRef))
        {
            return (true, false);
        }

        if (!evaluatedAnyCacheRef)
        {
            return (true, false);
        }

        return (false, true);
    }

    private static bool EvaluateShellEventsForDisallowedCache(
        IEnumerable<ShellEvent> events,
        HashSet<string> normalizedTargets,
        Stack<(string CurrentDir, string PreviousDir)> dirStack,
        ref string currentDir,
        ref string previousDir,
        ref bool evaluatedAnyCacheRef)
    {
        foreach (var ev in events)
        {
            switch (ev.Kind)
            {
                case ShellEventKind.PushSubshell:
                    dirStack.Push((currentDir, previousDir));
                    continue;
                case ShellEventKind.PopSubshell:
                    if (dirStack.Count > 0)
                    {
                        (currentDir, previousDir) = dirStack.Pop();
                    }
                    continue;
            }

            var segmentToEvaluate = ev.Text;
            var embeddedSubcommands = ExtractEmbeddedCommandSubstitutions(ev.Text, out var strippedSegment);
            if (embeddedSubcommands.Count > 0)
            {
                segmentToEvaluate = strippedSegment;
                foreach (var subcommand in embeddedSubcommands)
                {
                    var subDir = currentDir;
                    var subPrevDir = previousDir;
                    var subStack = new Stack<(string CurrentDir, string PreviousDir)>();
                    if (EvaluateShellEventsForDisallowedCache(
                            SplitShellCommandEvents(subcommand),
                            normalizedTargets,
                            subStack,
                            ref subDir,
                            ref subPrevDir,
                            ref evaluatedAnyCacheRef))
                    {
                        return true;
                    }
                }
            }

            if (TryApplyCdCommand(segmentToEvaluate, ref currentDir, ref previousDir))
            {
                foreach (Match tokenMatch in CachePathTokenRegex().Matches(segmentToEvaluate))
                {
                    evaluatedAnyCacheRef = true;
                    if (IsDisallowedCachePath(tokenMatch.Groups["path"].Value, normalizedTargets))
                    {
                        return true;
                    }
                }

                if (CachePathTokenRegex().IsMatch(currentDir))
                {
                    evaluatedAnyCacheRef = true;
                    if (IsDisallowedCachePath(currentDir, normalizedTargets))
                    {
                        return true;
                    }
                }

                continue;
            }

            var cmdTokens = ExtractCommandTokensWithoutRedirections(segmentToEvaluate);
            if (cmdTokens.Count > 0 && IsFindCommandToken(cmdTokens[0]))
            {
                bool segmentTouchesCache = CachePathTokenRegex().IsMatch(currentDir) ||
                                           CachePathTokenRegex().IsMatch(segmentToEvaluate) ||
                                           DirectRegistryCachePathRegex().IsMatch(segmentToEvaluate);
                if (segmentTouchesCache)
                {
                    evaluatedAnyCacheRef = true;
                    if (IsDisallowedFindCacheSegment(cmdTokens, currentDir, normalizedTargets))
                    {
                        return true;
                    }
                }

                continue;
            }

            var cacheTokens = CachePathTokenRegex().Matches(segmentToEvaluate);
            if (cacheTokens.Count > 0)
            {
                evaluatedAnyCacheRef = true;
                foreach (Match tokenMatch in cacheTokens)
                {
                    var rawCachePath = tokenMatch.Groups["path"].Value;
                    if (IsDisallowedCachePath(rawCachePath, normalizedTargets))
                    {
                        return true;
                    }
                }
            }
            else if (CacheInspectionCommandRegex().IsMatch(segmentToEvaluate) ||
                     DirectRegistryCachePathRegex().IsMatch(segmentToEvaluate))
            {
                return true;
            }

            if (!CachePathTokenRegex().IsMatch(currentDir))
            {
                continue;
            }

            evaluatedAnyCacheRef = true;
            if (cmdTokens.Count <= 1)
            {
                continue;
            }

            bool endOfFlags = false;
            for (int i = 1; i < cmdTokens.Count; i++)
            {
                var arg = cmdTokens[i];
                if (!endOfFlags && arg == "--")
                {
                    endOfFlags = true;
                    continue;
                }

                if (!endOfFlags && arg.StartsWith('-') && arg.Length > 1)
                {
                    continue;
                }

                if (arg.IndexOfAny(['*', '?', '[', '{', '$']) >= 0)
                {
                    return true;
                }

                if (ContainsParentTraversal(arg.Replace('\\', '/')))
                {
                    var resolved = ResolveWorkingDirectory(currentDir, arg);
                    if (IsDisallowedCachePath(resolved, normalizedTargets))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasDisallowedNupkgInspection(string command, HashSet<string> normalizedTargets, string effectiveWorkspaceRoot)
    {
        if (!NupkgExtractionRegex().IsMatch(command))
        {
            return false;
        }

        if (normalizedTargets.Count == 0)
        {
            return true;
        }

        var dirStack = new Stack<(string CurrentDir, string PreviousDir)>();
        var currentDir = effectiveWorkspaceRoot;
        var previousDir = effectiveWorkspaceRoot;

        foreach (var ev in SplitShellCommandEvents(command))
        {
            switch (ev.Kind)
            {
                case ShellEventKind.PushSubshell:
                    dirStack.Push((currentDir, previousDir));
                    continue;
                case ShellEventKind.PopSubshell:
                    if (dirStack.Count > 0)
                    {
                        (currentDir, previousDir) = dirStack.Pop();
                    }
                    continue;
            }

            if (TryApplyCdCommand(ev.Text, ref currentDir, ref previousDir))
            {
                continue;
            }

            if (!NupkgExtractionRegex().IsMatch(ev.Text))
            {
                continue;
            }

            var tokens = ExtractCommandTokensWithoutRedirections(ev.Text);
            var foundNupkgToken = false;
            for (int i = 1; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                var eqIndex = tok.IndexOf('=');
                var candidate = tok.StartsWith('-') && eqIndex >= 0
                    ? tok[(eqIndex + 1)..]
                    : tok;

                if (!candidate.Contains(".nupkg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foundNupkgToken = true;
                if (!candidate.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var normalizedCandidate = candidate.Replace('\\', '/');
                if (normalizedCandidate.IndexOfAny(['*', '?', '[', '{', '$']) >= 0 ||
                    ContainsParentTraversal(normalizedCandidate))
                {
                    return true;
                }

                var resolvedPath = normalizedCandidate.StartsWith('/') || normalizedCandidate.StartsWith('~')
                    ? normalizedCandidate
                    : ResolveWorkingDirectory(currentDir, normalizedCandidate);

                if (!TryExtractConcreteVersionedNuGetPackage(resolvedPath, out var packageId) ||
                    IsTargetPackageOrPrefix(packageId, normalizedTargets))
                {
                    return true;
                }
            }

            if (!foundNupkgToken)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDisallowedDecompilerInvocation(string command, string effectiveWorkspaceRoot)
    {
        var dirStack = new Stack<(string CurrentDir, string PreviousDir)>();
        var currentDir = effectiveWorkspaceRoot;
        var previousDir = effectiveWorkspaceRoot;

        foreach (var ev in SplitShellCommandEvents(command))
        {
            switch (ev.Kind)
            {
                case ShellEventKind.PushSubshell:
                    dirStack.Push((currentDir, previousDir));
                    continue;
                case ShellEventKind.PopSubshell:
                    if (dirStack.Count > 0)
                    {
                        (currentDir, previousDir) = dirStack.Pop();
                    }
                    continue;
            }

            if (TryApplyCdCommand(ev.Text, ref currentDir, ref previousDir))
            {
                continue;
            }

            var decompilerMatch = DecompilerCommandRegex().Match(ev.Text);
            if (!decompilerMatch.Success)
            {
                continue;
            }

            var rest = decompilerMatch.Groups["rest"].Value;
            var positionalTargets = ExtractDecompilerTargetArgs(rest);
            if (positionalTargets.Count == 0)
            {
                continue;
            }

            foreach (var targetPath in positionalTargets)
            {
                if (!IsAllowedWorkspaceBuildOutputTarget(targetPath, currentDir, effectiveWorkspaceRoot))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryApplyCdCommand(string segment, ref string currentDir, ref string previousDir)
    {
        var cmdTokens = ExtractCommandTokensWithoutRedirections(segment);
        if (cmdTokens.Count == 0 || !string.Equals(cmdTokens[0], "cd", StringComparison.Ordinal))
        {
            return false;
        }

        string? targetDir = null;
        bool endOfFlags = false;
        for (int i = 1; i < cmdTokens.Count; i++)
        {
            var arg = cmdTokens[i];
            if (!endOfFlags && arg == "--")
            {
                endOfFlags = true;
                continue;
            }

            if (!endOfFlags && arg.StartsWith('-') && arg.Length > 1)
            {
                continue;
            }

            targetDir = arg;
            break;
        }

        var oldCurrent = currentDir;
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            currentDir = "/root";
        }
        else if (targetDir == "-")
        {
            currentDir = previousDir;
        }
        else if (targetDir.Contains('$'))
        {
            currentDir = "/__unknown__";
        }
        else
        {
            currentDir = ResolveWorkingDirectory(currentDir, targetDir);
        }

        previousDir = oldCurrent;
        return true;
    }

    private static List<string> ExtractCommandTokensWithoutRedirections(string segment)
    {
        var rawTokens = TokenizeShellArguments(segment);
        var nonRedir = new List<string>(rawTokens.Count);
        for (int i = 0; i < rawTokens.Count; i++)
        {
            var tok = rawTokens[i];
            if (string.IsNullOrWhiteSpace(tok))
            {
                continue;
            }

            if (StandaloneRedirectionRegex().IsMatch(tok))
            {
                if (i + 1 < rawTokens.Count)
                {
                    i++;
                }

                continue;
            }

            if (AttachedRedirectionRegex().IsMatch(tok))
            {
                continue;
            }

            nonRedir.Add(tok);
        }

        int idx = 0;
        while (idx < nonRedir.Count && EnvAssignmentPrefixRegex().IsMatch(nonRedir[idx]))
        {
            idx++;
        }

        return idx == 0 ? nonRedir : nonRedir.Skip(idx).ToList();
    }

    private static List<string> ExtractDecompilerTargetArgs(string rest)
    {
        var targets = new List<string>();
        var tokens = TokenizeShellArguments(rest);

        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (StandaloneRedirectionRegex().IsMatch(token))
            {
                if (i + 1 < tokens.Count)
                {
                    i++;
                }

                continue;
            }

            if (AttachedRedirectionRegex().IsMatch(token))
            {
                continue;
            }

            if (token == "--")
            {
                for (int j = i + 1; j < tokens.Count; j++)
                {
                    if (!string.IsNullOrWhiteSpace(tokens[j]))
                    {
                        targets.Add(tokens[j]);
                    }
                }

                break;
            }

            if (token.StartsWith('-'))
            {
                if (!token.Contains('=') &&
                    DecompilerValueFlags.Contains(token) &&
                    i + 1 < tokens.Count)
                {
                    i++;
                }

                continue;
            }

            targets.Add(token);
        }

        return targets;
    }

    private static bool IsAllowedWorkspaceBuildOutputTarget(string targetPath, string currentDir, string effectiveWorkspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        var normalizedInput = targetPath.Replace('\\', '/').Trim();
        if (normalizedInput.Contains('$') ||
            normalizedInput.StartsWith("~", StringComparison.Ordinal) ||
            normalizedInput.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var combined = normalizedInput.StartsWith('/')
            ? normalizedInput
            : $"{currentDir.TrimEnd('/')}/{normalizedInput}";
        var canonical = CanonicalizePosixPath(combined);

        int workspaceRootSegmentCount;
        if (!string.Equals(effectiveWorkspaceRoot, WorkspaceRoot, StringComparison.OrdinalIgnoreCase))
        {
            var effectivePrefix = effectiveWorkspaceRoot + "/";
            if (!canonical.StartsWith(effectivePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            workspaceRootSegmentCount = effectiveWorkspaceRoot.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
        }
        else
        {
            if (!canonical.StartsWith(WorkspaceRootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var firstSegments = canonical.Split('/', StringSplitOptions.RemoveEmptyEntries);
            workspaceRootSegmentCount = firstSegments.Length >= 2 &&
                                        Regex.IsMatch(firstSegments[1], @"^task-\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                ? 2
                : 1;
        }

        var segments = canonical.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < workspaceRootSegmentCount + 2)
        {
            return false;
        }

        for (int i = workspaceRootSegmentCount; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "obj", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segments[i], "bin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFindCommandToken(string token)
    {
        var normalized = token.Replace('\\', '/');
        var slashIdx = normalized.LastIndexOf('/');
        var baseName = slashIdx >= 0 ? normalized[(slashIdx + 1)..] : normalized;
        return string.Equals(baseName, "find", StringComparison.Ordinal);
    }

    private static List<string> ExtractEmbeddedCommandSubstitutions(string segment, out string strippedSegment)
    {
        var subcommands = new List<string>();
        var sb = new System.Text.StringBuilder(segment.Length);
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;

        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (escaped)
            {
                sb.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && !inSingle)
            {
                sb.Append(c);
                escaped = true;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                sb.Append(c);
                continue;
            }

            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                sb.Append(c);
                continue;
            }

            if (!inSingle && c == '$' && i + 1 < segment.Length && segment[i + 1] == '(')
            {
                int depth = 1;
                int start = i + 2;
                int j = start;
                bool subSingle = false;
                bool subDouble = false;
                bool subEscaped = false;

                while (j < segment.Length && depth > 0)
                {
                    char sc = segment[j];
                    if (subEscaped)
                    {
                        subEscaped = false;
                    }
                    else if (sc == '\\' && !subSingle)
                    {
                        subEscaped = true;
                    }
                    else if (sc == '\'' && !subDouble)
                    {
                        subSingle = !subSingle;
                    }
                    else if (sc == '"' && !subSingle)
                    {
                        subDouble = !subDouble;
                    }
                    else if (!subSingle && !subDouble)
                    {
                        if (sc == '(') depth++;
                        else if (sc == ')') depth--;
                    }
                    j++;
                }

                if (depth == 0)
                {
                    var inner = segment[start..(j - 1)].Trim();
                    if (!string.IsNullOrWhiteSpace(inner))
                    {
                        subcommands.Add(inner);
                    }
                    sb.Append(EmbeddedSubcommandPlaceholder);
                    i = j - 1;
                    continue;
                }
            }

            if (!inSingle && c == '`')
            {
                int start = i + 1;
                int j = start;
                bool subEscaped = false;
                bool foundClosing = false;

                while (j < segment.Length)
                {
                    char sc = segment[j];
                    if (subEscaped)
                    {
                        subEscaped = false;
                    }
                    else if (sc == '\\')
                    {
                        subEscaped = true;
                    }
                    else if (sc == '`')
                    {
                        foundClosing = true;
                        break;
                    }

                    j++;
                }

                if (foundClosing)
                {
                    var inner = segment[start..j].Trim();
                    if (!string.IsNullOrWhiteSpace(inner))
                    {
                        subcommands.Add(inner);
                    }
                    sb.Append(EmbeddedSubcommandPlaceholder);
                    i = j;
                    continue;
                }
            }

            sb.Append(c);
        }

        strippedSegment = sb.ToString();
        return subcommands;
    }

    private static bool IsDisallowedFindCacheSegment(
        List<string> cmdTokens,
        string currentDir,
        HashSet<string> normalizedTargets)
    {
        int idx = 1;
        while (idx < cmdTokens.Count)
        {
            var tok = cmdTokens[idx];
            if (tok is "-H" or "-L" or "-P" || tok.StartsWith("-O", StringComparison.Ordinal))
            {
                idx++;
                continue;
            }

            if (tok == "-D")
            {
                idx += 2;
                continue;
            }

            break;
        }

        var startPaths = new List<string>();
        while (idx < cmdTokens.Count)
        {
            var tok = cmdTokens[idx];
            if (tok is "!" or "(" or ")" || tok.StartsWith('-'))
            {
                break;
            }

            startPaths.Add(tok);
            idx++;
        }

        if (startPaths.Count == 0)
        {
            startPaths.Add(".");
        }

        var expressionTokens = idx < cmdTokens.Count
            ? cmdTokens.GetRange(idx, cmdTokens.Count - idx)
            : new List<string>();

        bool needsPackageFilter = false;
        bool isNuGetRoot = false;
        bool isCargoRoot = false;

        foreach (var rawStartPath in startPaths)
        {
            var normalizedStart = rawStartPath.Replace('\\', '/');
            if (ContainsParentTraversal(normalizedStart) || normalizedStart.Contains('$'))
            {
                return true;
            }

            var resolvedStart = normalizedStart.StartsWith('/') || normalizedStart.StartsWith('~')
                ? normalizedStart
                : ResolveWorkingDirectory(currentDir, normalizedStart);

            if (!CachePathTokenRegex().IsMatch(resolvedStart) &&
                !DirectRegistryCachePathRegex().IsMatch(resolvedStart))
            {
                continue;
            }

            if (!IsDisallowedCachePath(resolvedStart, normalizedTargets))
            {
                continue;
            }

            var rootKind = ClassifyRecognizedFindCacheRoot(resolvedStart);
            if (rootKind == FindCacheRootKind.None)
            {
                return true;
            }

            needsPackageFilter = true;
            if (rootKind == FindCacheRootKind.NuGet) isNuGetRoot = true;
            if (rootKind == FindCacheRootKind.CargoSrc) isCargoRoot = true;
        }

        // Check any cache paths referenced inside expression arguments other than -path/-ipath
        for (int i = 0; i < expressionTokens.Count; i++)
        {
            var tok = expressionTokens[i];
            if (tok is "-path" or "-ipath")
            {
                i++;
                continue;
            }

            foreach (Match tokenMatch in CachePathTokenRegex().Matches(tok))
            {
                if (IsDisallowedCachePath(tokenMatch.Groups["path"].Value, normalizedTargets))
                {
                    return true;
                }
            }
        }

        if (isNuGetRoot && isCargoRoot)
        {
            return true;
        }

        if (!needsPackageFilter)
        {
            return false;
        }

        if (expressionTokens.Count == 0 ||
            expressionTokens.Any(t => t is "!" or "-not" or "(" or ")" or ","))
        {
            return true;
        }

        var branches = SplitFindDisjunctionBranches(expressionTokens);
        if (branches.Count == 0)
        {
            return true;
        }

        foreach (var branch in branches)
        {
            if (branch.Count == 0)
            {
                return true;
            }

            bool branchHasPackageFilter = false;
            for (int i = 0; i < branch.Count; i++)
            {
                var tok = branch[i];
                if (tok is "-name" or "-iname")
                {
                    if (i + 1 >= branch.Count)
                    {
                        return true;
                    }

                    var pattern = branch[++i];
                    if (!IsAllowedFindNamePattern(pattern, isNuGetRoot, isCargoRoot, normalizedTargets))
                    {
                        return true;
                    }

                    branchHasPackageFilter = true;
                }
                else if (tok is "-path" or "-ipath")
                {
                    if (i + 1 >= branch.Count)
                    {
                        return true;
                    }

                    var pattern = branch[++i];
                    if (!IsAllowedFindPathPattern(pattern, isNuGetRoot, isCargoRoot, normalizedTargets))
                    {
                        return true;
                    }

                    branchHasPackageFilter = true;
                }
            }

            if (!branchHasPackageFilter)
            {
                return true;
            }
        }

        return false;
    }

    private enum FindCacheRootKind
    {
        None,
        NuGet,
        CargoSrc
    }

    private static FindCacheRootKind ClassifyRecognizedFindCacheRoot(string resolvedPath)
    {
        var trimmed = resolvedPath.TrimEnd('/');
        if (trimmed.Equals("/cache/nuget", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("/cache/nuget/packages", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/.nuget/packages", StringComparison.OrdinalIgnoreCase))
        {
            return FindCacheRootKind.NuGet;
        }

        const string cargoSrcMarker = "registry/src";
        var cargoIdx = trimmed.IndexOf(cargoSrcMarker, StringComparison.OrdinalIgnoreCase);
        if (cargoIdx >= 0)
        {
            var suffix = trimmed[(cargoIdx + cargoSrcMarker.Length)..].TrimStart('/');
            if (string.IsNullOrEmpty(suffix) || suffix == "*")
            {
                return FindCacheRootKind.CargoSrc;
            }

            var segs = suffix.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 1 &&
                segs[0].IndexOfAny(['*', '?', '[', '{', '$']) < 0 &&
                !ContainsParentTraversal(segs[0]))
            {
                return FindCacheRootKind.CargoSrc;
            }
        }

        return FindCacheRootKind.None;
    }

    private static List<List<string>> SplitFindDisjunctionBranches(List<string> expressionTokens)
    {
        var branches = new List<List<string>>();
        var current = new List<string>();

        foreach (var tok in expressionTokens)
        {
            if (tok is "-o" or "-or")
            {
                branches.Add(current);
                current = new List<string>();
                continue;
            }

            current.Add(tok);
        }

        branches.Add(current);
        return branches;
    }

    private static bool IsAllowedFindNamePattern(
        string pattern,
        bool isNuGetRoot,
        bool isCargoRoot,
        HashSet<string> normalizedTargets)
    {
        if (string.IsNullOrWhiteSpace(pattern) ||
            pattern.Contains('$') ||
            pattern.Contains('/') ||
            ContainsParentTraversal(pattern) ||
            pattern[0] is '*' or '?' or '[' or '{')
        {
            return false;
        }

        if (isCargoRoot)
        {
            var match = CargoFindPatternRegex().Match(pattern);
            if (!match.Success)
            {
                return false;
            }

            var crateName = match.Groups["crate"].Value;
            return !IsTargetPackageOrPrefix(crateName, normalizedTargets);
        }

        if (isNuGetRoot)
        {
            var match = NuGetFindPatternRegex().Match(pattern);
            if (!match.Success)
            {
                return false;
            }

            var stem = match.Groups["stem"].Value;
            var hasWildcard = match.Groups["wild"].Success;
            if (char.IsDigit(stem[0]) ||
                DisallowedNuGetFindDirectoryNames.Contains(stem) ||
                NuGetTfmStemRegex().IsMatch(stem))
            {
                return false;
            }

            var ext = Path.GetExtension(stem);
            if (!string.IsNullOrEmpty(ext) && DisallowedFindFileExtensions.Contains(ext))
            {
                return false;
            }

            return !IsTargetFindStemOrPrefix(stem, hasWildcard, normalizedTargets);
        }

        return false;
    }

    private static bool IsAllowedFindPathPattern(
        string pattern,
        bool isNuGetRoot,
        bool isCargoRoot,
        HashSet<string> normalizedTargets)
    {
        if (string.IsNullOrWhiteSpace(pattern) ||
            pattern.Contains('$') ||
            ContainsParentTraversal(pattern) ||
            ContainsBraceExpansion(pattern))
        {
            return false;
        }

        var normalized = pattern.Replace('\\', '/');
        if (!IsDisallowedCachePath(normalized, normalizedTargets))
        {
            return true;
        }

        if (normalized.StartsWith("*/", StringComparison.Ordinal))
        {
            var remainder = normalized[2..].TrimStart('/');
            var segments = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0 &&
                IsAllowedFindNamePattern(segments[0], isNuGetRoot, isCargoRoot, normalizedTargets))
            {
                for (int i = 1; i < segments.Length; i++)
                {
                    var seg = segments[i];
                    if (seg.Contains('$') ||
                        ContainsParentTraversal(seg) ||
                        ContainsBraceExpansion(seg))
                    {
                        return false;
                    }

                    if (seg is "*" or "**")
                    {
                        continue;
                    }

                    var hasWildcard = seg.EndsWith('*');
                    var stem = hasWildcard ? seg.TrimEnd('*') : seg;
                    if (!string.IsNullOrEmpty(stem) &&
                        IsTargetFindStemOrPrefix(stem, hasWildcard, normalizedTargets))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        return false;
    }

    private static bool IsTargetFindStemOrPrefix(
        string rawStem,
        bool hasWildcard,
        HashSet<string> normalizedTargets)
    {
        var normalizedStem = NormalizePackageIdentifier(rawStem);
        if (string.IsNullOrWhiteSpace(normalizedStem))
        {
            return true;
        }

        if (IsTargetPackageOrPrefix(normalizedStem, normalizedTargets))
        {
            return true;
        }

        if (hasWildcard)
        {
            foreach (var target in normalizedTargets)
            {
                if (target.StartsWith(normalizedStem, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsDisallowedCachePath(string rawCachePath, HashSet<string> normalizedTargets)
    {
        if (string.IsNullOrWhiteSpace(rawCachePath) ||
            rawCachePath.Contains(EmbeddedSubcommandPlaceholder, StringComparison.Ordinal))
        {
            return true;
        }

        var normalizedPath = rawCachePath.Replace('\\', '/');
        if (ContainsParentTraversal(normalizedPath))
        {
            return true;
        }

        if (!TryExtractAllowedCachePackageIdentifier(normalizedPath, out var packageId))
        {
            return true;
        }

        return IsTargetPackageOrPrefix(packageId, normalizedTargets);
    }

    private static bool IsTargetPackageOrPrefix(string rawPackageId, HashSet<string> normalizedTargets)
    {
        var normalizedPackage = NormalizePackageIdentifier(rawPackageId);
        if (string.IsNullOrWhiteSpace(normalizedPackage))
        {
            return true;
        }

        if (normalizedTargets.Contains(normalizedPackage))
        {
            return true;
        }

        foreach (var target in normalizedTargets)
        {
            if (normalizedPackage.StartsWith(target + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryExtractAllowedCachePackageIdentifier(string normalizedPath, out string packageIdentifier)
    {
        packageIdentifier = string.Empty;

        const string cargoSrcMarker = "registry/src/";
        var cargoSrcIdx = normalizedPath.IndexOf(cargoSrcMarker, StringComparison.OrdinalIgnoreCase);
        if (cargoSrcIdx >= 0)
        {
            if (normalizedPath.Contains('$'))
            {
                return false;
            }

            var remainder = normalizedPath[(cargoSrcIdx + cargoSrcMarker.Length)..];
            var segs = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Any(ContainsBraceExpansion))
            {
                return false;
            }

            if (segs.Length >= 2)
            {
                var indexSeg = segs[0];
                bool validIndexSeg = indexSeg == "*" ||
                                     (indexSeg is not "." and not ".." &&
                                      indexSeg.IndexOfAny(['*', '?', '[', '{', '}', ',', '$']) < 0);
                if (validIndexSeg && TryExtractCrateNameFromSegment(segs[1], out packageIdentifier))
                {
                    return true;
                }
            }

            if (segs.Length >= 1 && TryExtractCrateNameFromSegment(segs[0], out packageIdentifier))
            {
                return true;
            }

            return false;
        }

        const string cargoCacheMarker = "registry/cache/";
        var cargoCacheIdx = normalizedPath.IndexOf(cargoCacheMarker, StringComparison.OrdinalIgnoreCase);
        if (cargoCacheIdx >= 0)
        {
            if (normalizedPath.IndexOfAny(['*', '?', '[', '{', '$']) >= 0)
            {
                return false;
            }

            var remainder = normalizedPath[(cargoCacheIdx + cargoCacheMarker.Length)..];
            var segs = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length is 1 or 2)
            {
                var fileName = segs[^1];
                if (fileName.EndsWith(".crate", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = fileName[..^".crate".Length];
                    return TryExtractCrateNameFromVersionedSegment(stem, out packageIdentifier);
                }
            }

            return false;
        }

        if (TryGetNuGetCacheSegments(normalizedPath, out var nugetSegs, out var offset))
        {
            if (nugetSegs.Length - offset < 1)
            {
                return false;
            }

            var pkgSeg = nugetSegs[offset];
            if (string.IsNullOrWhiteSpace(pkgSeg) ||
                pkgSeg is "." or ".." ||
                pkgSeg.IndexOfAny(['*', '?', '[', '{', '$']) >= 0)
            {
                return false;
            }

            if (nugetSegs.Length - offset >= 2)
            {
                var versionSeg = nugetSegs[offset + 1];
                if (!IsAllowedNuGetVersionSegment(versionSeg))
                {
                    return false;
                }

                for (int i = offset + 2; i < nugetSegs.Length; i++)
                {
                    if (!IsAllowedNuGetSubpathSegment(nugetSegs[i]))
                    {
                        return false;
                    }
                }
            }

            packageIdentifier = pkgSeg;
            return true;
        }

        return false;
    }

    private static bool TryExtractConcreteVersionedNuGetPackage(string normalizedPath, out string packageIdentifier)
    {
        packageIdentifier = string.Empty;
        if (normalizedPath.IndexOfAny(['*', '?', '[', '{', '$']) >= 0 ||
            ContainsParentTraversal(normalizedPath))
        {
            return false;
        }

        if (!TryGetNuGetCacheSegments(normalizedPath, out var segs, out var offset))
        {
            return false;
        }

        if (segs.Length - offset < 2)
        {
            return false;
        }

        var pkgSeg = segs[offset];
        var versionSeg = segs[offset + 1];
        if (string.IsNullOrWhiteSpace(pkgSeg) ||
            !NuGetVersionSegmentRegex().IsMatch(versionSeg))
        {
            return false;
        }

        packageIdentifier = pkgSeg;
        return true;
    }

    private static bool TryGetNuGetCacheSegments(string normalizedPath, out string[] segs, out int offset)
    {
        segs = Array.Empty<string>();
        offset = 0;

        const string cacheNugetPrefix = "/cache/nuget/";
        var isCacheNugetRoot = false;
        string? nugetRemainder = null;
        if (normalizedPath.StartsWith(cacheNugetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            isCacheNugetRoot = true;
            nugetRemainder = normalizedPath[cacheNugetPrefix.Length..];
        }
        else
        {
            var dotNugetIdx = normalizedPath.IndexOf(".nuget/packages/", StringComparison.OrdinalIgnoreCase);
            if (dotNugetIdx >= 0)
            {
                nugetRemainder = normalizedPath[(dotNugetIdx + ".nuget/packages/".Length)..];
            }
        }

        if (nugetRemainder == null)
        {
            return false;
        }

        segs = nugetRemainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        offset = isCacheNugetRoot && segs.Length > 0 && string.Equals(segs[0], "packages", StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;
        return true;
    }

    private static bool IsAllowedNuGetVersionSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) ||
            segment is "." or ".." ||
            ContainsBraceExpansion(segment))
        {
            return false;
        }

        if (!segment.Contains('$'))
        {
            return true;
        }

        return !BareShellVariableSegmentRegex().IsMatch(segment) &&
               (SafeVariablePrefixRegex().IsMatch(segment) ||
                VariableWithSuffixSegmentRegex().IsMatch(segment));
    }

    private static bool IsAllowedNuGetSubpathSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) ||
            segment is "." or ".." ||
            ContainsBraceExpansion(segment))
        {
            return false;
        }

        if (!segment.Contains('$'))
        {
            return true;
        }

        return SafeVariablePrefixRegex().IsMatch(segment);
    }

    private static bool TryExtractCrateNameFromSegment(string segment, out string crateName)
    {
        if (TryExtractCrateNameFromVersionedSegment(segment, out crateName))
        {
            return true;
        }

        var wildcardMatch = WildcardVersionCrateSegmentRegex().Match(segment);
        if (wildcardMatch.Success)
        {
            crateName = wildcardMatch.Groups["crate"].Value;
            return !string.IsNullOrWhiteSpace(crateName) &&
                   crateName.IndexOfAny(['*', '?', '[', '{', '$']) < 0;
        }

        crateName = string.Empty;
        return false;
    }

    private static bool TryExtractCrateNameFromVersionedSegment(string segment, out string crateName)
    {
        if (segment.IndexOfAny(['*', '?', '[', '{', '$']) >= 0)
        {
            crateName = string.Empty;
            return false;
        }

        var match = VersionedCrateSegmentRegex().Match(segment);
        if (match.Success)
        {
            crateName = match.Groups["crate"].Value;
            return !string.IsNullOrWhiteSpace(crateName);
        }

        crateName = string.Empty;
        return false;
    }

    private static bool ContainsBraceExpansion(string value) =>
        value.Contains(',') && (value.Contains('{') || value.Contains('}'));

    private static bool ContainsParentTraversal(string normalizedPath)
    {
        foreach (var seg in normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "..")
            {
                return true;
            }

            if (seg.IndexOfAny(['{', '}', ',']) >= 0 &&
                seg.Split(['{', '}', ','], StringSplitOptions.RemoveEmptyEntries)
                    .Any(part => part == ".."))
            {
                return true;
            }
        }

        return false;
    }

    private static void ScanWorkspaceManifests(string workspacePath, HashSet<string> targets)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((workspacePath, 0));
        int visitedDirs = 0;

        while (stack.Count > 0 && visitedDirs < MaxManifestScanDirectories)
        {
            var (currentDir, depth) = stack.Pop();
            visitedDirs++;

            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Justification: best-effort manifest scan skips inaccessible directories without failing audit.
                continue;
            }

            foreach (var file in files)
            {
                var fileName = Path.GetFileName(file);
                if (string.Equals(fileName, "Cargo.toml", StringComparison.OrdinalIgnoreCase))
                {
                    ExtractCargoPackageNames(file, targets);
                }
                else if (fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    AddNormalizedTarget(targets, Path.GetFileNameWithoutExtension(file));
                    ExtractCsprojPackageNames(file, targets);
                }
                else if (string.Equals(fileName, "package.json", StringComparison.OrdinalIgnoreCase))
                {
                    ExtractNodePackageName(file, targets);
                }
                else if (string.Equals(fileName, "pyproject.toml", StringComparison.OrdinalIgnoreCase))
                {
                    ExtractTomlSectionName(file, "[project]", targets);
                }
                else if (string.Equals(fileName, "setup.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    ExtractSetupCfgPackageName(file, targets);
                }
            }

            if (depth >= MaxManifestScanDepth)
            {
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Justification: best-effort manifest scan skips inaccessible subdirectories.
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var name = Path.GetFileName(subDir);
                if (!ManifestSkipDirectoryNames.Contains(name))
                {
                    stack.Push((subDir, depth + 1));
                }
            }
        }
    }

    private static void ExtractCargoPackageNames(string cargoTomlPath, HashSet<string> targets) =>
        ExtractTomlSectionName(cargoTomlPath, "[package]", targets);

    private static void ExtractTomlSectionName(string tomlPath, string sectionHeader, HashSet<string> targets)
    {
        try
        {
            bool inTargetSection = false;
            foreach (var rawLine in File.ReadLines(tomlPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith('['))
                {
                    inTargetSection = string.Equals(line, sectionHeader, StringComparison.OrdinalIgnoreCase) ||
                                      line.StartsWith(sectionHeader, StringComparison.OrdinalIgnoreCase) &&
                                      (line.Length == sectionHeader.Length || char.IsWhiteSpace(line[sectionHeader.Length]) || line[sectionHeader.Length] == '#');
                    continue;
                }

                if (!inTargetSection)
                {
                    continue;
                }

                var match = CargoPackageNameLineRegex().Match(line);
                if (match.Success)
                {
                    var pkgName = match.Groups["dq"].Success ? match.Groups["dq"].Value : match.Groups["sq"].Value;
                    AddNormalizedTarget(targets, pkgName);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Justification: malformed or unreadable TOML files must not crash post-run auditing.
        }
    }

    private static void ExtractSetupCfgPackageName(string setupCfgPath, HashSet<string> targets)
    {
        try
        {
            bool inMetadataSection = false;
            foreach (var rawLine in File.ReadLines(setupCfgPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                {
                    continue;
                }

                if (line.StartsWith('['))
                {
                    inMetadataSection = string.Equals(line, "[metadata]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inMetadataSection)
                {
                    continue;
                }

                if (line.StartsWith("name", StringComparison.OrdinalIgnoreCase))
                {
                    var sepIdx = line.IndexOf('=');
                    if (sepIdx > 0 && string.Equals(line[..sepIdx].Trim(), "name", StringComparison.OrdinalIgnoreCase))
                    {
                        var rawName = line[(sepIdx + 1)..].Trim().Trim('"', '\'');
                        AddNormalizedTarget(targets, rawName);
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Justification: malformed or unreadable setup.cfg files must not crash post-run auditing.
        }
    }

    private static void ExtractCsprojPackageNames(string csprojPath, HashSet<string> targets)
    {
        try
        {
            var doc = XDocument.Load(csprojPath);
            foreach (var el in doc.Descendants())
            {
                if (string.Equals(el.Name.LocalName, "PackageId", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(el.Name.LocalName, "AssemblyName", StringComparison.OrdinalIgnoreCase))
                {
                    var val = el.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(val) && !val.Contains("$(", StringComparison.Ordinal))
                    {
                        AddNormalizedTarget(targets, val);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Justification: malformed or unreadable csproj files must not crash post-run auditing.
        }
    }

    private static void ExtractNodePackageName(string packageJsonPath, HashSet<string> targets)
    {
        try
        {
            using var stream = File.OpenRead(packageJsonPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("name", out var nameProp) &&
                nameProp.ValueKind == JsonValueKind.String)
            {
                AddNormalizedTarget(targets, nameProp.GetString());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Justification: malformed or unreadable package.json files must not crash post-run auditing.
        }
    }

    private static HashSet<string> NormalizeTargetSet(IReadOnlyCollection<string>? targetPackages)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (targetPackages == null)
        {
            return set;
        }

        foreach (var pkg in targetPackages)
        {
            AddNormalizedTarget(set, pkg);
        }

        return set;
    }

    private static void AddNormalizedTarget(HashSet<string> targets, string? rawName)
    {
        var normalized = NormalizePackageIdentifier(rawName);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            targets.Add(normalized);
        }
    }

    internal static string NormalizePackageIdentifier(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? string.Empty
            : name.Trim().ToLowerInvariant().Replace('_', '-');

    private enum ShellEventKind
    {
        Segment,
        PushSubshell,
        PopSubshell
    }

    private readonly record struct ShellEvent(ShellEventKind Kind, string Text);

    private readonly record struct ParsedShellSegment(
        string Header,
        string? HeredocBody,
        bool HeredocQuoted,
        IReadOnlyList<string>? PipedStageHeaders = null)
    {
        public bool HasHeredoc => HeredocBody != null;
    }

    private static IReadOnlyList<ParsedShellSegment> ParseShellSegmentsWithHeredocs(string command)
    {
        var segments = new List<ParsedShellSegment>();
        var current = new System.Text.StringBuilder();
        var currentLine = new System.Text.StringBuilder();
        var heredocBody = new System.Text.StringBuilder();
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;
        int arithmeticDepth = 0;
        int arithmeticInnerParens = 0;
        string? pendingHeredocDelimiter = null;
        bool pendingHeredocQuoted = false;
        bool skippingHeredocLine = false;
        int? unquotedHeredocOffset = null;
        string? pendingSegmentHeader = null;
        string? heredocSegmentText = null;
        bool inHeredocPipeline = false;
        List<string>? heredocPipedStages = null;
        List<string>? pendingHeredocPipedStages = null;

        void FlushPlainSegment()
        {
            if (current.Length > 0)
            {
                segments.Add(new ParsedShellSegment(current.ToString(), HeredocBody: null, HeredocQuoted: false));
                current.Clear();
            }
        }

        void CaptureHeredocBoundary(bool isSinglePipe)
        {
            if (unquotedHeredocOffset.HasValue && heredocSegmentText == null)
            {
                heredocSegmentText = current.ToString();
                current.Clear();
                if (isSinglePipe)
                {
                    inHeredocPipeline = true;
                    heredocPipedStages = new List<string>();
                }
            }
            else if (inHeredocPipeline)
            {
                if (current.Length > 0)
                {
                    heredocPipedStages ??= new List<string>();
                    heredocPipedStages.Add(current.ToString());
                }
                FlushPlainSegment();
                if (!isSinglePipe)
                {
                    inHeredocPipeline = false;
                }
            }
            else
            {
                FlushPlainSegment();
            }
        }

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];

            if (skippingHeredocLine)
            {
                if (c is '\r' or '\n')
                {
                    if (c == '\r' && i + 1 < command.Length && command[i + 1] == '\n')
                    {
                        i++;
                    }

                    var lineText = currentLine.ToString();
                    if (string.Equals(lineText.Trim(), pendingHeredocDelimiter, StringComparison.Ordinal))
                    {
                        segments.Add(new ParsedShellSegment(
                            pendingSegmentHeader ?? string.Empty,
                            heredocBody.ToString(),
                            pendingHeredocQuoted,
                            pendingHeredocPipedStages));
                        pendingHeredocDelimiter = null;
                        pendingHeredocQuoted = false;
                        pendingSegmentHeader = null;
                        pendingHeredocPipedStages = null;
                        skippingHeredocLine = false;
                        heredocBody.Clear();
                    }
                    else
                    {
                        if (heredocBody.Length > 0)
                        {
                            heredocBody.Append('\n');
                        }
                        heredocBody.Append(lineText);
                    }
                    currentLine.Clear();
                    unquotedHeredocOffset = null;
                }
                else
                {
                    currentLine.Append(c);
                }
                continue;
            }

            if (escaped)
            {
                current.Append(c);
                currentLine.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && !inSingle)
            {
                current.Append(c);
                currentLine.Append(c);
                escaped = true;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                current.Append(c);
                currentLine.Append(c);
                continue;
            }

            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                current.Append(c);
                currentLine.Append(c);
                continue;
            }

            if (!inSingle && !inDouble)
            {
                if (arithmeticDepth == 0 &&
                    c == '$' &&
                    i + 2 < command.Length &&
                    command[i + 1] == '(' &&
                    command[i + 2] == '(')
                {
                    arithmeticDepth = 1;
                    arithmeticInnerParens = 0;
                    current.Append("$((");
                    currentLine.Append("$((");
                    i += 2;
                    continue;
                }

                if (arithmeticDepth > 0)
                {
                    if (c == '(')
                    {
                        arithmeticInnerParens++;
                        current.Append(c);
                        currentLine.Append(c);
                        continue;
                    }

                    if (c == ')')
                    {
                        if (arithmeticInnerParens > 0)
                        {
                            arithmeticInnerParens--;
                            current.Append(c);
                            currentLine.Append(c);
                            continue;
                        }

                        if (i + 1 < command.Length && command[i + 1] == ')')
                        {
                            arithmeticDepth = 0;
                            current.Append("))");
                            currentLine.Append("))");
                            i++;
                            continue;
                        }

                        arithmeticDepth = 0;
                    }
                    else
                    {
                        current.Append(c);
                        currentLine.Append(c);
                        continue;
                    }
                }

                if (c is '\r' or '\n')
                {
                    if (c == '\r' && i + 1 < command.Length && command[i + 1] == '\n')
                    {
                        i++;
                    }

                    if (unquotedHeredocOffset.HasValue)
                    {
                        var lineStr = currentLine.ToString();
                        var heredocMatch = HeredocDelimiterRegex().Match(lineStr, unquotedHeredocOffset.Value);
                        if (heredocMatch.Success && heredocMatch.Index == unquotedHeredocOffset.Value)
                        {
                            bool isQuoted = heredocMatch.Groups["dq"].Success ||
                                            heredocMatch.Groups["sq"].Success ||
                                            heredocMatch.Value.Contains('\\', StringComparison.Ordinal);
                            pendingHeredocDelimiter = heredocMatch.Groups["dq"].Success ? heredocMatch.Groups["dq"].Value
                                : heredocMatch.Groups["sq"].Success ? heredocMatch.Groups["sq"].Value
                                : heredocMatch.Groups["bare"].Value;
                            pendingHeredocQuoted = isQuoted;
                            pendingSegmentHeader = heredocSegmentText ?? current.ToString();
                            if (inHeredocPipeline && current.Length > 0)
                            {
                                heredocPipedStages ??= new List<string>();
                                heredocPipedStages.Add(current.ToString());
                            }
                            pendingHeredocPipedStages = heredocPipedStages is { Count: > 0 }
                                ? heredocPipedStages
                                : null;

                            if (heredocSegmentText == null)
                            {
                                current.Clear();
                            }
                            else
                            {
                                FlushPlainSegment();
                            }
                            heredocBody.Clear();
                            skippingHeredocLine = true;
                        }
                        else if (heredocSegmentText != null)
                        {
                            segments.Add(new ParsedShellSegment(heredocSegmentText, HeredocBody: null, HeredocQuoted: false));
                        }
                    }

                    currentLine.Clear();
                    unquotedHeredocOffset = null;
                    heredocSegmentText = null;
                    inHeredocPipeline = false;
                    heredocPipedStages = null;
                    if (!skippingHeredocLine)
                    {
                        FlushPlainSegment();
                    }
                    continue;
                }

                if (c == '<' &&
                    i + 1 < command.Length &&
                    command[i + 1] == '<' &&
                    (i == 0 || command[i - 1] != '<') &&
                    (i + 2 >= command.Length || command[i + 2] != '<'))
                {
                    unquotedHeredocOffset ??= currentLine.Length;
                }

                if (c is '(' or ')' or ';')
                {
                    CaptureHeredocBoundary(isSinglePipe: false);
                    currentLine.Append(c);
                    continue;
                }

                if (c == '&' && i + 1 < command.Length && command[i + 1] == '&')
                {
                    CaptureHeredocBoundary(isSinglePipe: false);
                    currentLine.Append("&&");
                    i++;
                    continue;
                }

                if (c == '|')
                {
                    bool isDoublePipe = i + 1 < command.Length && command[i + 1] == '|';
                    CaptureHeredocBoundary(isSinglePipe: !isDoublePipe);
                    currentLine.Append(c);
                    if (isDoublePipe)
                    {
                        currentLine.Append('|');
                        i++;
                    }
                    continue;
                }
            }

            current.Append(c);
            currentLine.Append(c);
        }

        if (skippingHeredocLine)
        {
            if (currentLine.Length > 0 &&
                !string.Equals(currentLine.ToString().Trim(), pendingHeredocDelimiter, StringComparison.Ordinal))
            {
                if (heredocBody.Length > 0)
                {
                    heredocBody.Append('\n');
                }
                heredocBody.Append(currentLine);
            }

            segments.Add(new ParsedShellSegment(
                pendingSegmentHeader ?? string.Empty,
                heredocBody.ToString(),
                pendingHeredocQuoted,
                pendingHeredocPipedStages));
        }
        else
        {
            if (heredocSegmentText != null)
            {
                segments.Add(new ParsedShellSegment(heredocSegmentText, HeredocBody: null, HeredocQuoted: false));
            }
            FlushPlainSegment();
        }

        return segments;
    }

    private static List<ShellEvent> SplitShellCommandEvents(string command)
    {
        var events = new List<ShellEvent>();
        var current = new System.Text.StringBuilder();
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;

        void FlushSegment()
        {
            if (current.Length > 0)
            {
                events.Add(new ShellEvent(ShellEventKind.Segment, current.ToString()));
                current.Clear();
            }
        }

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];

            if (escaped)
            {
                current.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && !inSingle)
            {
                current.Append(c);
                escaped = true;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                current.Append(c);
                continue;
            }

            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                current.Append(c);
                continue;
            }

            if (!inSingle && !inDouble)
            {
                if (c == '(')
                {
                    FlushSegment();
                    events.Add(new ShellEvent(ShellEventKind.PushSubshell, "("));
                    continue;
                }

                if (c == ')')
                {
                    FlushSegment();
                    events.Add(new ShellEvent(ShellEventKind.PopSubshell, ")"));
                    continue;
                }

                if (c is ';' or '\r' or '\n')
                {
                    FlushSegment();
                    continue;
                }

                if (c == '&')
                {
                    if (i + 1 < command.Length && command[i + 1] == '&')
                    {
                        FlushSegment();
                        i++;
                        continue;
                    }
                }

                if (c == '|')
                {
                    FlushSegment();

                    if (i + 1 < command.Length && command[i + 1] == '|')
                    {
                        i++;
                    }
                    continue;
                }
            }

            current.Append(c);
        }

        FlushSegment();
        return events;
    }

    private static List<string> TokenizeShellArguments(string input)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;
        bool hasToken = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];

            if (escaped)
            {
                current.Append(c);
                escaped = false;
                hasToken = true;
                continue;
            }

            if (c == '\\' && !inSingle)
            {
                escaped = true;
                hasToken = true;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                hasToken = true;
                continue;
            }

            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                hasToken = true;
                continue;
            }

            if (!inSingle && !inDouble && char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            current.Append(c);
            hasToken = true;
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static string ResolveWorkingDirectory(string currentDir, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return "/root";
        }

        var normalized = targetDir.Replace('\\', '/');
        if (normalized == "~")
        {
            return "/root";
        }

        if (normalized.StartsWith("~/", StringComparison.Ordinal))
        {
            return CanonicalizePosixPath("/root/" + normalized[2..]);
        }

        if (normalized.StartsWith('~'))
        {
            return "/__unknown__";
        }

        var combined = normalized.StartsWith('/')
            ? normalized
            : $"{currentDir.TrimEnd('/')}/{normalized}";
        return CanonicalizePosixPath(combined);
    }

    private static string CanonicalizePosixPath(string path) => BenchmarkPosixPathHelper.Canonicalize(path);

    private static string UnquoteToken(string token)
    {
        var trimmed = token.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') ||
             (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }
}
