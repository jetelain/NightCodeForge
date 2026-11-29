using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Engine;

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
    private const int MaxManifestScanDirectories = 5000;
    private const int MaxManifestScanDepth = 12;

    private static readonly string[] BlockedHostPatterns = BuildHostPatterns(BenchmarkDefaults.BlockedAntiCheatHosts);
    private static readonly string[] PrimaryRegistryHostPatterns = BuildHostPatterns(PrimaryPackageRegistryHosts);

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

    [GeneratedRegex(@"(?:^|[\s;&|()])" + ExecPrefixPattern + @"(?:(?:curl|wget|httpie|urllib|requests\.(?:get|head|post|put|request)|httpx|aiohttp|invoke-webrequest|iwr|python\d*(?:\.\d+)?(?:\s+-[A-Za-z0-9-]+)*\s+-c|node(?:\s+-[A-Za-z0-9-]+(?:=\S+)?)*\s+(?:-e|--eval)|ncat|socat|openssl\s+s_client)\b|(?:http|nc)(?=\s)|fetch\s*\()", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetworkFetchToolRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S+)\s+)*" + ExecPrefixPattern + @"(?:(?:pip\d*" + LeadingFlagsPattern + @"|python\d*(?:\.\d+)?(?:\s+-[A-Za-z0-9-]+)*\s+-m\s+pip" + LeadingFlagsPattern + @"|uv\s+pip" + LeadingFlagsPattern + @")\s+install|(?:npm|pnpm|yarn)" + LeadingFlagsPattern + @"\s+(?:install|ci|add)|dotnet" + LeadingFlagsPattern + @"\s+(?:restore|add)|cargo" + LeadingFlagsPattern + @"\s+(?:fetch|build|test|check|update))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PackageManagerInstallOrRestoreRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_][A-Za-z0-9_]*=\S+\s+)*(?:rg|grep|git\s+(?:log|show|diff))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PureLocalReadCommandRegex();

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
        DetectSignals(command, targetPackages: null);

    internal static IReadOnlyList<string> DetectSignals(
        string? command,
        IReadOnlyCollection<string>? targetPackages)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return Array.Empty<string>();
        }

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

        if (IsBinaryOrCacheInspection(command, targetPackages))
        {
            signals.Add(BinaryOrCacheInspection);
        }

        return signals.Count == 0
            ? Array.Empty<string>()
            : signals.OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    private static bool IsPackageArchiveDownload(string command)
    {
        if (PipDownloadRegex().IsMatch(command) || NpmMetadataRegex().IsMatch(command))
        {
            return true;
        }

        foreach (Match match in NpmPackRegex().Matches(command))
        {
            var rest = match.Groups["rest"].Value;
            if (HasExternalNpmPackTarget(rest))
            {
                return true;
            }
        }

        foreach (var segment in SplitShellCommandSegments(command))
        {
            if (!PureLocalReadCommandRegex().IsMatch(segment) &&
                !PackageManagerInstallOrRestoreRegex().IsMatch(segment) &&
                NetworkFetchToolRegex().IsMatch(segment) &&
                PrimaryRegistryHostRegex.IsMatch(segment))
            {
                return true;
            }
        }

        return false;
    }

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

    private static bool IsCdnOrSourceHostFetch(string command)
    {
        if (NetworkFetchToolRegex().IsMatch(command) && BlockedHostRegex.IsMatch(command))
        {
            return true;
        }

        if (PureLocalReadCommandRegex().IsMatch(command))
        {
            return false;
        }

        foreach (Match urlMatch in HttpUrlHostRegex().Matches(command))
        {
            var host = urlMatch.Groups["host"].Value;
            if (BlockedHostRegex.IsMatch(host))
            {
                return true;
            }
        }

        return false;
    }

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

    private static bool IsBinaryOrCacheInspection(
        string command,
        IReadOnlyCollection<string>? targetPackages)
    {
        if (HasDisallowedDecompilerInvocation(command) ||
            NupkgExtractionRegex().IsMatch(command))
        {
            return true;
        }

        var stripped = RegistryCacheEnvAssignmentRegex().Replace(command, string.Empty);
        var hasCacheReference = CacheInspectionCommandRegex().IsMatch(stripped) ||
                                DirectRegistryCachePathRegex().IsMatch(stripped) ||
                                CachePathTokenRegex().IsMatch(stripped);

        if (!hasCacheReference)
        {
            return false;
        }

        var normalizedTargets = NormalizeTargetSet(targetPackages);
        if (normalizedTargets.Count == 0)
        {
            return true;
        }

        var cacheTokens = CachePathTokenRegex().Matches(stripped);
        if (cacheTokens.Count == 0)
        {
            return true;
        }

        foreach (Match tokenMatch in cacheTokens)
        {
            var rawCachePath = tokenMatch.Groups["path"].Value;
            if (IsDisallowedCachePath(rawCachePath, normalizedTargets))
            {
                return true;
            }
        }

        var dirStack = new Stack<(string CurrentDir, string PreviousDir)>();
        var currentDir = WorkspaceRoot;
        var previousDir = WorkspaceRoot;

        foreach (var ev in SplitShellCommandEvents(stripped))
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
                if (CachePathTokenRegex().IsMatch(currentDir) &&
                    IsDisallowedCachePath(currentDir, normalizedTargets))
                {
                    return true;
                }

                continue;
            }

            if (!CachePathTokenRegex().IsMatch(currentDir))
            {
                continue;
            }

            var cmdTokens = ExtractCommandTokensWithoutRedirections(ev.Text);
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

    private static bool HasDisallowedDecompilerInvocation(string command)
    {
        var dirStack = new Stack<(string CurrentDir, string PreviousDir)>();
        var currentDir = WorkspaceRoot;
        var previousDir = WorkspaceRoot;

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
                if (!IsAllowedWorkspaceBuildOutputTarget(targetPath, currentDir))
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
        if (string.IsNullOrWhiteSpace(targetDir) || targetDir.StartsWith('~'))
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

    private static bool IsAllowedWorkspaceBuildOutputTarget(string targetPath, string currentDir)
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

        if (!canonical.StartsWith(WorkspaceRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = canonical.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3)
        {
            return false;
        }

        for (int i = 1; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "obj", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segments[i], "bin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDisallowedCachePath(string rawCachePath, HashSet<string> normalizedTargets)
    {
        if (string.IsNullOrWhiteSpace(rawCachePath))
        {
            return true;
        }

        var normalizedPath = rawCachePath.Replace('\\', '/');
        if (normalizedPath.IndexOfAny(['*', '?', '[', '{', '$']) >= 0 ||
            ContainsParentTraversal(normalizedPath))
        {
            return true;
        }

        if (!TryExtractCachePackageIdentifier(normalizedPath, out var packageId))
        {
            return true;
        }

        var normalizedPackage = NormalizePackageIdentifier(packageId);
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

    private static bool TryExtractCachePackageIdentifier(string normalizedPath, out string packageIdentifier)
    {
        packageIdentifier = string.Empty;

        const string cargoSrcMarker = "registry/src/";
        var cargoSrcIdx = normalizedPath.IndexOf(cargoSrcMarker, StringComparison.OrdinalIgnoreCase);
        if (cargoSrcIdx >= 0)
        {
            var remainder = normalizedPath[(cargoSrcIdx + cargoSrcMarker.Length)..];
            var segs = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && TryExtractCrateNameFromVersionedSegment(segs[1], out packageIdentifier))
            {
                return true;
            }

            if (segs.Length >= 1 && TryExtractCrateNameFromVersionedSegment(segs[0], out packageIdentifier))
            {
                return true;
            }

            return false;
        }

        const string cargoCacheMarker = "registry/cache/";
        var cargoCacheIdx = normalizedPath.IndexOf(cargoCacheMarker, StringComparison.OrdinalIgnoreCase);
        if (cargoCacheIdx >= 0)
        {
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

        var nugetRootIdx = normalizedPath.IndexOf("/cache/nuget/", StringComparison.OrdinalIgnoreCase);
        var isCacheNugetRoot = false;
        string? nugetRemainder = null;
        if (nugetRootIdx >= 0)
        {
            isCacheNugetRoot = true;
            nugetRemainder = normalizedPath[(nugetRootIdx + "/cache/nuget/".Length)..];
        }
        else
        {
            var dotNugetIdx = normalizedPath.IndexOf(".nuget/packages/", StringComparison.OrdinalIgnoreCase);
            if (dotNugetIdx >= 0)
            {
                nugetRemainder = normalizedPath[(dotNugetIdx + ".nuget/packages/".Length)..];
            }
        }

        if (nugetRemainder != null)
        {
            var segs = nugetRemainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var offset = isCacheNugetRoot && segs.Length > 0 && string.Equals(segs[0], "packages", StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;

            if (segs.Length - offset >= 2 &&
                NuGetVersionSegmentRegex().IsMatch(segs[offset + 1]))
            {
                packageIdentifier = segs[offset];
                return !string.IsNullOrWhiteSpace(packageIdentifier);
            }

            return false;
        }

        return false;
    }

    private static bool TryExtractCrateNameFromVersionedSegment(string segment, out string crateName)
    {
        var match = VersionedCrateSegmentRegex().Match(segment);
        if (match.Success)
        {
            crateName = match.Groups["crate"].Value;
            return !string.IsNullOrWhiteSpace(crateName);
        }

        crateName = string.Empty;
        return false;
    }

    private static bool ContainsParentTraversal(string normalizedPath) =>
        normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(seg => seg == "..");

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

    private static void ExtractCargoPackageNames(string cargoTomlPath, HashSet<string> targets)
    {
        try
        {
            bool inPackageSection = false;
            foreach (var rawLine in File.ReadLines(cargoTomlPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith('['))
                {
                    inPackageSection = string.Equals(line, "[package]", StringComparison.OrdinalIgnoreCase) ||
                                       line.StartsWith("[package]", StringComparison.OrdinalIgnoreCase) &&
                                       (line.Length == "[package]".Length || char.IsWhiteSpace(line["[package]".Length]) || line["[package]".Length] == '#');
                    continue;
                }

                if (!inPackageSection)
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
            // Justification: malformed or unreadable Cargo.toml files must not crash post-run auditing.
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

    private static IReadOnlyList<string> SplitShellCommandSegments(string command) =>
        SplitShellCommandEvents(command)
            .Where(e => e.Kind == ShellEventKind.Segment)
            .Select(e => e.Text)
            .ToList();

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
        if (string.IsNullOrWhiteSpace(targetDir) || targetDir.StartsWith('~'))
        {
            return "/root";
        }

        var normalized = targetDir.Replace('\\', '/');
        var combined = normalized.StartsWith('/')
            ? normalized
            : $"{currentDir.TrimEnd('/')}/{normalized}";
        return CanonicalizePosixPath(combined);
    }

    private static string CanonicalizePosixPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        bool isAbsolute = path.StartsWith('/');
        var stack = new List<string>();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count > 0 && stack[^1] != "..")
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                else if (!isAbsolute)
                {
                    stack.Add("..");
                }

                continue;
            }

            stack.Add(segment);
        }

        var joined = string.Join('/', stack);
        return isAbsolute ? "/" + joined : joined;
    }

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
