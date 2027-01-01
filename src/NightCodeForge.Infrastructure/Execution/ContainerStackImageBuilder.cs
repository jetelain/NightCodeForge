using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Resolves, generates Dockerfiles for, and builds layered multi-stage NightCodeForge container stack images
/// (<c>ncf-agent-base:v7</c>, <c>ncf-agent-{stack}:v7</c>, <c>ncf-stack-{sha12}:v7</c>).
/// </summary>
public sealed partial class ContainerStackImageBuilder : IContainerStackImageBuilder
{
    public const string BaseImageTag = "ncf-agent-base:v7";
    public const string DotnetImageTag = "ncf-agent-dotnet:v7";
    public const string AlternateBaseImageTag = "nightcodeforge-agent:v7";
    public const string StackImagePrefix = "ncf-stack-";
    public const string StackImageVersionTag = "v7";
    public const string DockerfileHashLabelName = "ncf.dockerfile.sha12";
    public const string DotnetWorkloadsLabelName = "ncf.dotnet.workloads";
    public const string DefaultDotnetVersion = "10.0";
    public const string DefaultNodeVersion = "22";
    public const string DefaultRustVersion = "1";
    public const string DefaultGoVersion = "1";
    public const string DefaultJvmVersion = "21";

    private const int ImageRefreshMaxAgeDays = 30;
    private const int DockerBuildTimeoutSeconds = 600;
    private const int ImageInspectTimeoutSeconds = 10;
    private const string OfflinePackagesContextSubDir = "offline-nupkgs";
    private const string BuildHomePath = "/tmp/ncf-build-home";
    private const string BuildNuGetPackagesPath = $"{BuildHomePath}/nuget-packages";
    private const string DotnetRootPath = "/usr/share/dotnet";
    private const string DotnetMinimalRuntimePath = "/opt/ncf-dotnet-runtime";
    private const string DotnetToolsPath = "/opt/ncf-dotnet-tools";
    private const string PythonToolsBinPath = "/opt/ncf-python-tools/bin";
    private const string RustCargoBinPath = "/usr/local/cargo/bin";
    private const string RustupHomePath = "/usr/local/rustup";
    private const string GoRootPath = "/usr/local/go";
    private const string GoBinPath = "/usr/local/go/bin";
    private const string JavaHomePath = "/opt/java/openjdk";
    internal const string JavaBinPath = "/opt/java/openjdk/bin";
    private const string AndroidSdkPath = "/opt/android-sdk";
    private static readonly TimeSpan ImageClockSkewTolerance = TimeSpan.FromMinutes(5);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly IReadOnlyDictionary<string, string> DefaultSdkVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [CodeStack.DotNet] = DefaultDotnetVersion,
        [CodeStack.Node] = DefaultNodeVersion,
        [CodeStack.Rust] = DefaultRustVersion,
        [CodeStack.Go] = DefaultGoVersion,
        [CodeStack.Jvm] = DefaultJvmVersion
    };

    private static readonly string[] LegacyManagedAliases =
    [
        "ncf-agent-base",
        "ncf-agent-base:latest",
        "ncf-agent-base:v1",
        "ncf-agent-base:v2",
        "ncf-agent-base:v3",
        "ncf-agent-base:v4",
        "ncf-agent-base:v5",
        "ncf-agent-base:v6",
        WorkspaceContainerConfigStore.ManagedAlternateBaseImagePrefix,
        "nightcodeforge-agent:latest",
        "nightcodeforge-agent:v1",
        "nightcodeforge-agent:v2",
        "nightcodeforge-agent:v3",
        "nightcodeforge-agent:v4",
        "nightcodeforge-agent:v5",
        "nightcodeforge-agent:v6"
    ];

    private static readonly string[] DotnetCompanionPackages =
    [
        "NightCodeForge.Cli",
        "Pmad.CSharpNav",
        "Pmad.MarkdownFetch",
        "Pmad.CodeCondenser",
        SecurityConstants.DevSkimPackageId
    ];

    private static readonly string[] NonDotnetCompanionPackages =
    [
        "Pmad.MarkdownFetch",
        SecurityConstants.DevSkimPackageId
    ];

    private const string StackImageListFormat = "{{.Repository}}:{{.Tag}},{{.ID}},{{.Size}},{{.CreatedAt}}";
    private const string ContainerIdAndImageFormat = "{{.ID}},{{.Image}}";
    private const string ContainerImageAndConfigFormat = "{{.Image}},{{.Config.Image}}";
    private const string Sha256DigestPrefix = "sha256:";
    private const string NoneImageToken = "<none>";
    private const string ProtectedByContainerReason = "Referenced by container";
    private const string ProtectedByTargetReason = "Active workspace or task target";
    private const int PruneListTimeoutSeconds = 30;
    private const int PruneRemoveTimeoutSeconds = 60;
    private const long BytesPerKiloDecimal = 1_000L;
    private const long BytesPerMegaDecimal = 1_000_000L;
    private const long BytesPerGigaDecimal = 1_000_000_000L;
    private const long BytesPerTeraDecimal = 1_000_000_000_000L;
    private const long BytesPerKibiBinary = 1_024L;
    private const long BytesPerMebiBinary = 1_024L * 1_024L;
    private const long BytesPerGibiBinary = 1_024L * 1_024L * 1_024L;
    private const long BytesPerTebiBinary = 1_024L * 1_024L * 1_024L * 1_024L;
    private const int MinimumImageIdPrefixLength = 12;

    private static readonly string[] ManagedImagePrefixes =
    [
        "ncf-agent-base",
        "ncf-agent-",
        StackImagePrefix,
        WorkspaceContainerConfigStore.ManagedAlternateBaseImagePrefix
    ];

    private static readonly string[] BaseImageRegistryFailureMarkers =
    [
        "load metadata for",
        "failed to resolve source metadata",
        "failed to authorize",
        "failed to fetch oauth token",
        "toomanyrequests",
        "pull access denied",
        "manifest unknown",
        "error pulling image configuration",
        "too many failed login attempts"
    ];

    private const int MarkerScanMaxDepth = 4;

    private const string ExtraPlaywrightDepsPackages =
        "xvfb libxshmfence1 libgtk-3-0t64 libgdk-pixbuf-2.0-0 libxslt1.1 " +
        "libwoff1 libopus0 libwebp7 libwebpdemux2 libenchant-2-2 " +
        "libgstreamer1.0-0 libgstreamer-plugins-base1.0-0 libgles2";

    [GeneratedRegex(@"net\d+\.\d+-android", RegexOptions.IgnoreCase)]
    private static partial Regex AndroidTfmRegex();

    [GeneratedRegex(@"<UseMaui(?:\s+[^>]*)?>\s*true\s*</UseMaui>", RegexOptions.IgnoreCase)]
    private static partial Regex UseMauiRegex();

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+){0,2}(-[a-zA-Z0-9._-]+)?$")]
    private static partial Regex SdkVersionValidationRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]*$")]
    private static partial Regex DotnetWorkloadValidationRegex();

    [GeneratedRegex(@"^\s*FROM\s+", RegexOptions.IgnoreCase)]
    private static partial Regex DockerfileFromInstructionRegex();

    private readonly IProcessRunner _processRunner;
    private readonly ExecutionEnvironmentProviderOptions _options;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ILogger<ContainerStackImageBuilder> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _buildLocks = new(StringComparer.OrdinalIgnoreCase);

    public ContainerStackImageBuilder(
        IProcessRunner processRunner,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        IWorkspacePathResolver pathResolver,
        ILogger<ContainerStackImageBuilder> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value ?? new ExecutionEnvironmentProviderOptions();
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsManagedStackImage(string? containerImage)
    {
        if (string.IsNullOrWhiteSpace(containerImage))
        {
            return true;
        }

        var trimmed = containerImage.Trim();
        if (trimmed.StartsWith("ncf-bench-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ManagedImagePrefixes.Any(p => trimmed.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsLegacyManagedAlias(string? containerImage)
    {
        if (string.IsNullOrWhiteSpace(containerImage))
        {
            return true;
        }

        var trimmed = containerImage.Trim();
        return LegacyManagedAliases.Any(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ExtractPlatformArchitecture(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform))
        {
            return null;
        }

        var trimmed = platform.Trim().ToLowerInvariant();
        var slashIndex = trimmed.LastIndexOf('/');
        var archToken = slashIndex >= 0 ? trimmed[(slashIndex + 1)..] : trimmed;
        return ContainerRuntimeDetector.NormalizeArchitecture(archToken);
    }

    public static string GetBaseImageTag(string? platform, string nativeArchitecture)
    {
        var nativeArch = ContainerRuntimeDetector.NormalizeArchitecture(nativeArchitecture);
        var requestedArch = ExtractPlatformArchitecture(platform);
        if (!string.IsNullOrWhiteSpace(requestedArch) &&
            !string.Equals(requestedArch, nativeArch, StringComparison.OrdinalIgnoreCase))
        {
            return $"ncf-agent-base-{requestedArch}:{StackImageVersionTag}";
        }

        return BaseImageTag;
    }

    public static ContainerStackImageSpec? TryBuildSpecForExplicitManagedImage(
        string? imageTag,
        ContainerRuntimeCapabilities runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (string.IsNullOrWhiteSpace(imageTag))
        {
            return null;
        }

        var trimmed = imageTag.Trim();
        var nativeArch = ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);

        if (string.Equals(trimmed, BaseImageTag, StringComparison.OrdinalIgnoreCase))
        {
            return BuildBaseImageSpec(nativeArch);
        }

        var versionSuffix = $":{StackImageVersionTag}";
        if (trimmed.StartsWith("ncf-agent-base-", StringComparison.OrdinalIgnoreCase) &&
            trimmed.EndsWith(versionSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var archToken = trimmed["ncf-agent-base-".Length..^versionSuffix.Length];
            var normalizedArch = ContainerRuntimeDetector.NormalizeArchitecture(archToken);
            if (!string.IsNullOrWhiteSpace(normalizedArch))
            {
                var platform = string.Equals(normalizedArch, nativeArch, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : $"linux/{normalizedArch}";
                return BuildBaseImageSpec(nativeArch, platform);
            }
        }

        if (trimmed.StartsWith("ncf-agent-", StringComparison.OrdinalIgnoreCase) &&
            trimmed.EndsWith(versionSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var stackToken = trimmed["ncf-agent-".Length..^versionSuffix.Length];
            var normalizedStack = CodeStack.NormalizeStack(stackToken);
            if (!string.Equals(normalizedStack, CodeStack.Universal, StringComparison.OrdinalIgnoreCase) &&
                CodeStack.All.Contains(normalizedStack, StringComparer.OrdinalIgnoreCase))
            {
                var stacks = new[] { normalizedStack };
                return new ContainerStackImageSpec(
                    ImageTag: $"ncf-agent-{normalizedStack}:{StackImageVersionTag}",
                    Stacks: stacks,
                    SdkVersions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    DotnetWorkloads: [],
                    IncludePlaywrightDeps: false,
                    IncludeAndroidSdk: false,
                    Platform: null,
                    TargetArchitecture: nativeArch,
                    CustomDockerfilePath: null,
                    IsBaseImage: false,
                    ExtraPathDirectories: ComputeStackExtraPaths(stacks, includeAndroidSdk: false, includeJdk: false),
                    StackEnvironmentVariables: ComputeStackEnvironmentVariables(stacks, includeAndroidSdk: false, includeJdk: false));
            }
        }

        return null;
    }

    public ContainerStackImageSpec ResolveStackImage(SandboxScopeDescriptor scope, ContainerRuntimeCapabilities runtime)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(runtime);

        var targetArch = ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);

        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            return BuildBaseImageSpec(targetArch);
        }

        var workspaceDir = FindExistingWorkspaceDirectory(scope);
        WorkspaceProjectConfig? projectConfig = null;
        if (!string.IsNullOrWhiteSpace(workspaceDir))
        {
            projectConfig = CodeStackPresets.ResolveConfig(workspaceDir, logger: _logger);
        }

        var containerCfg = projectConfig?.Container;
        var stacks = ResolveNormalizedStacks(projectConfig, workspaceDir);
        var sdkVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (containerCfg?.SdkVersions != null)
        {
            foreach (var (k, v) in containerCfg.SdkVersions)
            {
                if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                {
                    var normalizedStack = CodeStack.NormalizeStack(k);
                    var trimmedVer = v.Trim();
                    ValidateSdkVersion(normalizedStack, trimmedVer);
                    sdkVersions[normalizedStack] = trimmedVer;
                }
            }
        }

        var workloads = (containerCfg?.DotnetWorkloads ?? [])
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Select(w => w.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(w => w, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var workload in workloads)
        {
            ValidateDotnetWorkload(workload);
        }

        var hasDotnetMauiOrAndroid = false;
        var requiresMauiWorkload = false;
        var hasJvmAndroid = false;
        if (!string.IsNullOrWhiteSpace(workspaceDir))
        {
            DetectMauiOrAndroidMarkers(workspaceDir, out hasDotnetMauiOrAndroid, out requiresMauiWorkload, out hasJvmAndroid);
        }

        var explicitAndroidWorkload = workloads.Any(w => w.Contains("android", StringComparison.OrdinalIgnoreCase));
        var includeAndroidSdk = containerCfg?.IncludeAndroidSdk == true || explicitAndroidWorkload || hasDotnetMauiOrAndroid || hasJvmAndroid;

        IReadOnlyList<string> androidApiLevels = containerCfg?.AndroidApiLevels is { Count: > 0 }
            ? WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels(containerCfg.AndroidApiLevels)
            : [];

        if (hasDotnetMauiOrAndroid && !explicitAndroidWorkload)
        {
            var autoWorkload = requiresMauiWorkload ? "maui-android" : "android";
            if (!workloads.Contains(autoWorkload, StringComparer.OrdinalIgnoreCase))
            {
                workloads.Add(autoWorkload);
                workloads.Sort(StringComparer.OrdinalIgnoreCase);
            }
        }

        if (hasJvmAndroid && !stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase))
        {
            stacks.Add(CodeStack.Jvm);
        }

        if (workloads.Count > 0 && !stacks.Contains(CodeStack.DotNet, StringComparer.OrdinalIgnoreCase))
        {
            stacks.Add(CodeStack.DotNet);
        }

        stacks = stacks
            .Where(s => !string.Equals(s, CodeStack.Universal, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Only emit JDK-only layer when Android SDK is needed without full Maven/Gradle CodeStack.Jvm.
        var includeJdk = includeAndroidSdk && !stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase);

        // Chromium runtime libs and emoji fonts are baked into ncf-agent-base:v7; only set IncludePlaywrightDeps when explicitly requested.
        var includePlaywrightDeps = containerCfg?.IncludePlaywrightDeps == true;

        var platform = !string.IsNullOrWhiteSpace(containerCfg?.Platform)
            ? containerCfg.Platform.Trim()
            : null;

        string? customDockerfilePath = null;
        if (!string.IsNullOrWhiteSpace(workspaceDir))
        {
            customDockerfilePath = ResolveValidatedCustomDockerfilePath(workspaceDir, containerCfg?.CustomDockerfile);
        }

        var extraPaths = ComputeStackExtraPaths(stacks, includeAndroidSdk, includeJdk);
        var stackEnv = ComputeStackEnvironmentVariables(stacks, includeAndroidSdk, includeJdk);

        bool hasCustomSdkVersion = sdkVersions.Any(kvp =>
            !DefaultSdkVersions.TryGetValue(kvp.Key, out var defaultVer) ||
            !string.Equals(defaultVer, kvp.Value, StringComparison.OrdinalIgnoreCase));

        bool isPlainBase = stacks.Count == 0 &&
                           workloads.Count == 0 &&
                           !includePlaywrightDeps &&
                           !includeAndroidSdk &&
                           !includeJdk &&
                           platform == null &&
                           customDockerfilePath == null;

        if (isPlainBase)
        {
            return BuildBaseImageSpec(targetArch);
        }

        bool isDefaultSingleStack = stacks.Count == 1 &&
                                    !hasCustomSdkVersion &&
                                    workloads.Count == 0 &&
                                    !includePlaywrightDeps &&
                                    !includeAndroidSdk &&
                                    !includeJdk &&
                                    platform == null &&
                                    customDockerfilePath == null;

        var provisionalSpec = new ContainerStackImageSpec(
            ImageTag: BaseImageTag,
            Stacks: stacks,
            SdkVersions: sdkVersions,
            DotnetWorkloads: workloads,
            IncludePlaywrightDeps: includePlaywrightDeps,
            IncludeAndroidSdk: includeAndroidSdk,
            Platform: platform,
            TargetArchitecture: targetArch,
            CustomDockerfilePath: customDockerfilePath,
            IsBaseImage: false,
            ExtraPathDirectories: extraPaths,
            StackEnvironmentVariables: stackEnv)
        {
            IncludeJdk = includeJdk,
            AndroidApiLevels = androidApiLevels
        };

        string imageTag;
        if (isDefaultSingleStack)
        {
            imageTag = $"ncf-agent-{stacks[0]}:{StackImageVersionTag}";
        }
        else
        {
            var dockerfileText = GenerateDockerfile(provisionalSpec);
            var hashInput = $"{platform ?? targetArch}\n{NormalizeLineEndings(dockerfileText)}";
            var sha12 = ComputeSha12(hashInput);
            imageTag = $"ncf-stack-{sha12}:{StackImageVersionTag}";
        }

        return provisionalSpec with { ImageTag = imageTag };
    }

    /// <summary>
    /// Computes the canonical 12-character hex SHA-256 hash of <see cref="ContainerExecutorOptions.DefaultAgentBaseDockerfile"/>.
    /// </summary>
    public static string ComputeBaseDockerfileHash() =>
        ComputeSha12(NormalizeLineEndings(ContainerExecutorOptions.DefaultAgentBaseDockerfile).TrimEnd('\n'));

    /// <summary>
    /// Appends the <c>ncf.dockerfile.sha12</c> OCI label to the base Dockerfile content.
    /// </summary>
    public static string AppendBaseDockerfileHashLabel(string baseDockerfile)
    {
        ArgumentNullException.ThrowIfNull(baseDockerfile);
        var normalized = NormalizeLineEndings(baseDockerfile).TrimEnd('\n');
        var sha12 = ComputeSha12(normalized);
        return $"{normalized}\nLABEL {DockerfileHashLabelName}=\"{sha12}\"\n";
    }

    /// <summary>
    /// Computes the canonical expected <c>ncf.dockerfile.sha12</c> hash for <paramref name="spec"/>.
    /// For derived managed images, incorporates the base Dockerfile hash so base updates cascade automatically.
    /// </summary>
    public static string ComputeDockerfileHash(ContainerStackImageSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var baseSha12 = ComputeBaseDockerfileHash();
        if (IsBaseSpec(spec))
        {
            return baseSha12;
        }

        if (TryReadStandaloneCustomDockerfile(spec, out var customContent))
        {
            return ComputeSha12(customContent);
        }

        var derivedBody = GenerateManagedDerivedDockerfileBody(spec, offlineNuGetPackagesContextRelativePath: null);
        return ComputeSha12($"{baseSha12}\n{derivedBody}");
    }

    public string GenerateDockerfile(ContainerStackImageSpec spec, string? offlineNuGetPackagesContextRelativePath = null)
    {
        ArgumentNullException.ThrowIfNull(spec);

        if (IsBaseSpec(spec))
        {
            return AppendBaseDockerfileHashLabel(ContainerExecutorOptions.DefaultAgentBaseDockerfile);
        }

        if (TryReadStandaloneCustomDockerfile(spec, out var standaloneCustom))
        {
            return standaloneCustom;
        }

        var canonicalBody = GenerateManagedDerivedDockerfileBody(spec, offlineNuGetPackagesContextRelativePath: null);
        var bodyToEmit = offlineNuGetPackagesContextRelativePath is null
            ? canonicalBody
            : GenerateManagedDerivedDockerfileBody(spec, offlineNuGetPackagesContextRelativePath);

        var baseSha12 = ComputeBaseDockerfileHash();
        var expectedSha12 = ComputeSha12($"{baseSha12}\n{canonicalBody}");

        var sb = new StringBuilder(bodyToEmit.TrimEnd('\n'));
        sb.Append('\n');
        sb.AppendLine($"LABEL {DockerfileHashLabelName}=\"{expectedSha12}\"");
        if (spec.DotnetWorkloads.Count > 0)
        {
            sb.AppendLine($"LABEL {DotnetWorkloadsLabelName}=\"{string.Join(',', spec.DotnetWorkloads)}\"");
        }

        return NormalizeLineEndings(sb.ToString());
    }

    private static bool IsBaseSpec(ContainerStackImageSpec spec) =>
        spec.IsBaseImage ||
        (spec.Stacks.Count == 0 &&
         !spec.IncludePlaywrightDeps &&
         !spec.IncludeAndroidSdk &&
         !spec.IncludeJdk &&
         string.IsNullOrWhiteSpace(spec.CustomDockerfilePath));

    private static bool TryReadStandaloneCustomDockerfile(ContainerStackImageSpec spec, out string content)
    {
        content = string.Empty;
        if (string.IsNullOrWhiteSpace(spec.CustomDockerfilePath) || !File.Exists(spec.CustomDockerfilePath))
        {
            return false;
        }

        var normalized = NormalizeLineEndings(File.ReadAllText(spec.CustomDockerfilePath));
        if (HasFromInstruction(normalized))
        {
            content = normalized;
            return true;
        }

        return false;
    }

    private static string GenerateManagedDerivedDockerfileBody(
        ContainerStackImageSpec spec,
        string? offlineNuGetPackagesContextRelativePath)
    {
        string? customDockerfileContent = null;
        if (!string.IsNullOrWhiteSpace(spec.CustomDockerfilePath) && File.Exists(spec.CustomDockerfilePath))
        {
            customDockerfileContent = NormalizeLineEndings(File.ReadAllText(spec.CustomDockerfilePath));
        }

        foreach (var (stack, version) in spec.SdkVersions)
        {
            if (!string.IsNullOrWhiteSpace(version))
            {
                ValidateSdkVersion(stack, version.Trim());
            }
        }

        foreach (var workload in spec.DotnetWorkloads)
        {
            ValidateDotnetWorkload(workload);
        }

        var sb = new StringBuilder();
        var hasDotnet = spec.Stacks.Contains(CodeStack.DotNet, StringComparer.OrdinalIgnoreCase);
        var hasNode = spec.Stacks.Contains(CodeStack.Node, StringComparer.OrdinalIgnoreCase);
        var hasPython = spec.Stacks.Contains(CodeStack.Python, StringComparer.OrdinalIgnoreCase);
        var hasRust = spec.Stacks.Contains(CodeStack.Rust, StringComparer.OrdinalIgnoreCase);
        var hasGo = spec.Stacks.Contains(CodeStack.Go, StringComparer.OrdinalIgnoreCase);
        var hasJvm = spec.Stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase);
        var needsJdk = hasJvm || spec.IncludeJdk;

        if (hasDotnet)
        {
            var dotnetVer = GetSdkVersion(spec, CodeStack.DotNet, DefaultDotnetVersion);
            sb.AppendLine($"FROM mcr.microsoft.com/dotnet/sdk:{dotnetVer} AS ncf-dotnet-stage");
        }
        else if (spec.Stacks.Count > 0)
        {
            sb.AppendLine($"FROM mcr.microsoft.com/dotnet/runtime:{DefaultDotnetVersion} AS ncf-dotnet-runtime-stage");
            sb.AppendLine($"FROM mcr.microsoft.com/dotnet/sdk:{DefaultDotnetVersion} AS ncf-mdfetch-stage");
            if (!string.IsNullOrWhiteSpace(offlineNuGetPackagesContextRelativePath))
            {
                var rel = offlineNuGetPackagesContextRelativePath.Replace('\\', '/').Trim('/');
                sb.AppendLine($"COPY {rel}/ /tmp/ncf-offline-nupkgs/");
                foreach (var pkg in NonDotnetCompanionPackages)
                {
                    sb.AppendLine($"RUN dotnet tool install --tool-path {DotnetToolsPath} {pkg} --add-source /tmp/ncf-offline-nupkgs --no-cache");
                }
                sb.AppendLine("RUN rm -rf /tmp/ncf-offline-nupkgs");
            }
            else
            {
                foreach (var pkg in NonDotnetCompanionPackages)
                {
                    sb.AppendLine($"RUN dotnet tool install --tool-path {DotnetToolsPath} {pkg}");
                }
            }
        }

        if (hasNode)
        {
            var nodeVer = GetSdkVersion(spec, CodeStack.Node, DefaultNodeVersion);
            sb.AppendLine($"FROM node:{nodeVer}-bookworm-slim AS ncf-node-stage");
        }

        if (hasPython)
        {
            sb.AppendLine("FROM ghcr.io/astral-sh/uv:latest AS ncf-uv-stage");
        }

        if (hasRust)
        {
            var rustVer = GetSdkVersion(spec, CodeStack.Rust, DefaultRustVersion);
            sb.AppendLine($"FROM rust:{rustVer}-bookworm AS ncf-rust-stage");
        }

        if (hasGo)
        {
            var goVer = GetSdkVersion(spec, CodeStack.Go, DefaultGoVersion);
            sb.AppendLine($"FROM golang:{goVer}-bookworm AS ncf-go-stage");
        }

        if (needsJdk)
        {
            var jvmVer = GetSdkVersion(spec, CodeStack.Jvm, DefaultJvmVersion);
            sb.AppendLine($"FROM eclipse-temurin:{jvmVer}-jdk AS ncf-jvm-stage");
        }

        var baseTag = GetBaseImageTag(spec.Platform, spec.TargetArchitecture);
        sb.AppendLine($"FROM {baseTag}");
        sb.AppendLine("ENV DEBIAN_FRONTEND=noninteractive");

        var pathSegments = new List<string>();

        if (hasDotnet)
        {
            sb.AppendLine($"COPY --from=ncf-dotnet-stage {DotnetRootPath} {DotnetRootPath}");
            sb.AppendLine($"ENV DOTNET_ROOT={DotnetRootPath}");
            sb.AppendLine($"ENV {DotNetCliEnvironmentConstants.RollForwardEnvVar}={DotNetCliEnvironmentConstants.RollForwardLatestMajor}");
            pathSegments.Add(DotnetRootPath);
            pathSegments.Add(DotnetToolsPath);

            var buildHomeSetup = $"mkdir -p {BuildHomePath} && HOME={BuildHomePath} NUGET_PACKAGES={BuildNuGetPackagesPath}";
            if (!string.IsNullOrWhiteSpace(offlineNuGetPackagesContextRelativePath))
            {
                var rel = offlineNuGetPackagesContextRelativePath.Replace('\\', '/').Trim('/');
                sb.AppendLine($"COPY {rel}/ /tmp/ncf-offline-nupkgs/");
                foreach (var pkg in DotnetCompanionPackages)
                {
                    sb.AppendLine($"RUN {buildHomeSetup} {DotnetRootPath}/dotnet tool install --tool-path {DotnetToolsPath} {pkg} --add-source /tmp/ncf-offline-nupkgs --no-cache && rm -rf {BuildHomePath}");
                }
                sb.AppendLine("RUN rm -rf /tmp/ncf-offline-nupkgs");
            }
            else
            {
                foreach (var pkg in DotnetCompanionPackages)
                {
                    sb.AppendLine($"RUN {buildHomeSetup} {DotnetRootPath}/dotnet tool install --tool-path {DotnetToolsPath} {pkg} && rm -rf {BuildHomePath}");
                }
            }

            if (spec.DotnetWorkloads.Count > 0)
            {
                var workloadArgs = string.Join(' ', spec.DotnetWorkloads);
                if (!string.IsNullOrWhiteSpace(offlineNuGetPackagesContextRelativePath))
                {
                    var rel = offlineNuGetPackagesContextRelativePath.Replace('\\', '/').Trim('/');
                    sb.AppendLine($"COPY {rel}/ /tmp/ncf-offline-workloads/");
                    sb.AppendLine($"RUN {buildHomeSetup} {DotnetRootPath}/dotnet workload install {workloadArgs} --skip-manifest-update --source /tmp/ncf-offline-workloads && rm -rf /tmp/ncf-offline-workloads {BuildHomePath}");
                }
                else
                {
                    sb.AppendLine($"RUN {buildHomeSetup} {DotnetRootPath}/dotnet workload install {workloadArgs} && rm -rf {BuildHomePath}");
                }
            }
        }
        else if (spec.Stacks.Count > 0)
        {
            sb.AppendLine($"COPY --from=ncf-dotnet-runtime-stage {DotnetRootPath}/host {DotnetMinimalRuntimePath}/host");
            sb.AppendLine($"COPY --from=ncf-dotnet-runtime-stage {DotnetRootPath}/shared/Microsoft.NETCore.App {DotnetMinimalRuntimePath}/shared/Microsoft.NETCore.App");
            sb.AppendLine($"COPY --from=ncf-mdfetch-stage {DotnetToolsPath} {DotnetToolsPath}");
            sb.AppendLine($"ENV DOTNET_ROOT={DotnetMinimalRuntimePath}");
            sb.AppendLine($"ENV {DotNetCliEnvironmentConstants.RollForwardEnvVar}={DotNetCliEnvironmentConstants.RollForwardLatestMajor}");
            pathSegments.Add(DotnetToolsPath);
        }

        if (hasNode)
        {
            sb.AppendLine("COPY --from=ncf-node-stage /usr/local/bin/ /usr/local/bin/");
            sb.AppendLine("COPY --from=ncf-node-stage /usr/local/lib/node_modules /usr/local/lib/node_modules");
            sb.AppendLine("RUN rm -f /usr/local/bin/yarn /usr/local/bin/yarnpkg /usr/local/bin/pnpm /usr/local/bin/pnpx && corepack enable");
        }

        if (hasPython)
        {
            sb.AppendLine("COPY --from=ncf-uv-stage /uv /uvx /usr/local/bin/");
            sb.AppendLine("RUN python3 -m venv /opt/ncf-python-tools && /opt/ncf-python-tools/bin/pip install --no-cache-dir pytest ruff");
            pathSegments.Add(PythonToolsBinPath);
        }

        if (hasRust)
        {
            sb.AppendLine("COPY --from=ncf-rust-stage /usr/local/cargo /usr/local/cargo");
            sb.AppendLine($"COPY --from=ncf-rust-stage {RustupHomePath} {RustupHomePath}");
            sb.AppendLine($"ENV RUSTUP_HOME={RustupHomePath}");
            sb.AppendLine($"ENV CARGO_HOME={ContainerExecutorOptions.ContainerCargoCachePath}");
            pathSegments.Add(RustCargoBinPath);
        }

        if (hasGo)
        {
            sb.AppendLine($"COPY --from=ncf-go-stage {GoRootPath} {GoRootPath}");
            sb.AppendLine($"ENV GOROOT={GoRootPath}");
            pathSegments.Add(GoBinPath);
        }

        if (needsJdk)
        {
            sb.AppendLine($"COPY --from=ncf-jvm-stage {JavaHomePath} {JavaHomePath}");
            sb.AppendLine($"ENV JAVA_HOME={JavaHomePath}");
            if (hasJvm)
            {
                sb.AppendLine("RUN apt-get update && apt-get install -y --no-install-recommends maven gradle && rm -rf /var/lib/apt/lists/*");
            }
            pathSegments.Add(JavaBinPath);
        }

        if (spec.IncludeAndroidSdk)
        {
            sb.AppendLine($"ENV ANDROID_HOME={AndroidSdkPath}");
            sb.AppendLine($"ENV ANDROID_SDK_ROOT={AndroidSdkPath}");
            pathSegments.Add($"{AndroidSdkPath}/platform-tools");
            pathSegments.Add($"{AndroidSdkPath}/cmdline-tools/latest/bin");
        }

        if (spec.IncludePlaywrightDeps)
        {
            sb.AppendLine($"RUN apt-get update && apt-get install -y --no-install-recommends {ExtraPlaywrightDepsPackages} && rm -rf /var/lib/apt/lists/*");
        }

        if (pathSegments.Count > 0)
        {
            sb.AppendLine($"ENV PATH=\"{string.Join(':', pathSegments)}:${{PATH}}\"");
        }

        sb.AppendLine($"RUN mkdir -p {ContainerExecutorOptions.ContainerHomePath}/.local/share && chmod -R 777 {ContainerExecutorOptions.ContainerHomePath}");

        if (!string.IsNullOrWhiteSpace(customDockerfileContent))
        {
            sb.AppendLine();
            sb.AppendLine("# Custom workspace Dockerfile instructions");
            sb.AppendLine(customDockerfileContent);
        }

        return NormalizeLineEndings(sb.ToString());
    }

    public void EnsureImageReady(
        ContainerStackImageSpec spec,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string containerCliExecutable,
        bool airGappedMode)
    {
        EnsureImageReadyAsync(spec, useWsl, wslDistribution, wslExecutable, containerCliExecutable, airGappedMode, CancellationToken.None)
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();
    }

    public async Task EnsureImageReadyAsync(
        ContainerStackImageSpec spec,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string containerCliExecutable,
        bool airGappedMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var cli = string.IsNullOrWhiteSpace(containerCliExecutable) ? ContainerRuntimeDetector.DefaultDockerCli : containerCliExecutable.Trim();
        var effectiveWslExe = string.IsNullOrWhiteSpace(wslExecutable) ? ContainerRuntimeDetector.DefaultWslExecutable : wslExecutable.Trim();
        var targetOptions = new ContainerExecutorOptions
        {
            UseWsl = useWsl,
            WslDistribution = wslDistribution,
            WslExecutable = effectiveWslExe,
            ShellExecutable = cli
        };

        if (!spec.IsBaseImage)
        {
            var baseSpec = BuildBaseImageSpec(spec.TargetArchitecture, spec.Platform);
            await EnsureSingleImageAsync(baseSpec, targetOptions, airGappedMode, cancellationToken).ConfigureAwait(false);
        }

        await EnsureSingleImageAsync(spec, targetOptions, airGappedMode, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureSingleImageAsync(
        ContainerStackImageSpec spec,
        ContainerExecutorOptions targetOptions,
        bool airGappedMode,
        CancellationToken cancellationToken)
    {
        var lockKey = $"{ContainerMountAndDriftBuilder.BuildImageEnsureLockKey(targetOptions)}|{spec.ImageTag}|{spec.Platform ?? string.Empty}";
        var tagLock = _buildLocks.GetOrAdd(lockKey, static _ => new SemaphoreSlim(1, 1));

        await tagLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var maxAge = TimeSpan.FromDays(ImageRefreshMaxAgeDays);
            var expectedArch = ExtractPlatformArchitecture(spec.Platform)
                ?? ContainerRuntimeDetector.NormalizeArchitecture(spec.TargetArchitecture);
            var expectedSha12 = ComputeDockerfileHash(spec);
            var inspect = await InspectImageAsync(spec.ImageTag, targetOptions, maxAge, expectedArch, expectedSha12, cancellationToken).ConfigureAwait(false);

            if (inspect.Status == ContainerImageInspectionStatus.DockerUnavailable)
            {
                throw new DockerUnavailableException(inspect.DiagnosticOutput!);
            }

            if (inspect.Status == ContainerImageInspectionStatus.Fresh)
            {
                return;
            }

            if (inspect.Status == ContainerImageInspectionStatus.HashMismatch)
            {
                if (airGappedMode)
                {
                    _logger.LogWarning(
                        "AirGappedMode is enabled; preserving existing local image {Image} despite Dockerfile hash mismatch ({Details}). Pre-load or rebuild '{Image}' online to pick up updated base/stack layers.",
                        spec.ImageTag,
                        inspect.DiagnosticOutput,
                        spec.ImageTag);
                    return;
                }

                _logger.LogInformation(
                    "Local image {Image} Dockerfile hash mismatch ({Details}); rebuilding automatically.",
                    spec.ImageTag,
                    inspect.DiagnosticOutput);
                await BuildImageAsync(spec, targetOptions, airGappedMode, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (inspect.Status == ContainerImageInspectionStatus.Expired)
            {
                if (airGappedMode)
                {
                    _logger.LogInformation(
                        "AirGappedMode is enabled; preserving existing local image {Image} (created {CreatedUtc:O}).",
                        spec.ImageTag,
                        inspect.CreatedUtc);
                    return;
                }

                try
                {
                    await BuildImageAsync(spec, targetOptions, airGappedMode, cancellationToken).ConfigureAwait(false);
                }
                catch (ContainerImageBuildException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Refresh build for expired image {Image} failed (exit code {ExitCode}); preserving existing local image.",
                        spec.ImageTag,
                        ex.ExitCode);
                }

                return;
            }

            if (airGappedMode)
            {
                if (spec.IsBaseImage)
                {
                    throw new InvalidOperationException(
                        $"AirGappedMode is enabled and local base container image '{spec.ImageTag}' is not present. " +
                        $"Pre-load or build '{spec.ImageTag}' before running in air-gapped mode.");
                }

                if (spec.Stacks.Count > 0 && !HasOfflineNuGetPackages(_options.OfflineToolPackagesDirectory))
                {
                    throw new InvalidOperationException(
                        $"AirGappedMode is enabled and local container image '{spec.ImageTag}' is not present. " +
                        $"Configure OfflineToolPackagesDirectory with at least one .nupkg package or pre-load '{spec.ImageTag}' before running in air-gapped mode.");
                }
            }

            await BuildImageAsync(spec, targetOptions, airGappedMode, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            tagLock.Release();
        }
    }

    private async Task<ContainerImageInspectionResult> InspectImageAsync(
        string imageName,
        ContainerExecutorOptions targetOptions,
        TimeSpan maxAge,
        string? expectedArchitecture,
        string expectedSha12,
        CancellationToken cancellationToken)
    {
        try
        {
            // Quote-free, pipe-free format so WSL2 command forwarding never corrupts label inspection.
            var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                ["image", "inspect", "-f", "{{.Created}},{{.Architecture}},{{json .Config.Labels}}", imageName],
                timeoutSeconds: ImageInspectTimeoutSeconds);

            var result = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
            if (result == null)
            {
                return new ContainerImageInspectionResult(ContainerImageInspectionStatus.Missing);
            }

            if (result.ExitCode == 0)
            {
                var rawOutput = result.StandardOutput.Trim();
                var parts = rawOutput.Split(',', 3);
                var createdStr = parts[0].Trim();
                var actualArchRaw = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                var labelsJson = parts.Length > 2 ? parts[2].Trim() : string.Empty;

                if (!string.IsNullOrWhiteSpace(expectedArchitecture) && !string.IsNullOrWhiteSpace(actualArchRaw))
                {
                    var actualArch = ContainerRuntimeDetector.NormalizeArchitecture(actualArchRaw);
                    if (!string.Equals(actualArch, expectedArchitecture, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning(
                            "Local container image '{Image}' has architecture '{ActualArch}' which does not match expected '{ExpectedArch}'; marking for rebuild.",
                            imageName,
                            actualArch,
                            expectedArchitecture);
                        return new ContainerImageInspectionResult(
                            ContainerImageInspectionStatus.Missing,
                            DiagnosticOutput: $"Architecture mismatch: actual={actualArch}, expected={expectedArchitecture}",
                            ExitCode: 0);
                    }
                }

                Dictionary<string, string>? labels = null;
                if (!string.IsNullOrWhiteSpace(labelsJson) && !string.Equals(labelsJson, "null", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        labels = JsonSerializer.Deserialize<Dictionary<string, string>>(labelsJson);
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogDebug(ex, "Failed to parse OCI labels JSON for image '{Image}': {LabelsJson}", imageName, labelsJson);
                    }
                }

                string? actualSha12 = null;
                labels?.TryGetValue(DockerfileHashLabelName, out actualSha12);

                DateTime? createdUtc = DateTime.TryParse(createdStr, null, DateTimeStyles.RoundtripKind, out var createdDate)
                    ? createdDate.ToUniversalTime()
                    : null;

                if (!string.Equals(actualSha12, expectedSha12, StringComparison.OrdinalIgnoreCase))
                {
                    return new ContainerImageInspectionResult(
                        ContainerImageInspectionStatus.HashMismatch,
                        CreatedUtc: createdUtc,
                        DiagnosticOutput: $"actual={actualSha12 ?? "<missing>"}, expected={expectedSha12}",
                        ExitCode: 0);
                }

                if (createdUtc.HasValue)
                {
                    var age = DateTime.UtcNow - createdUtc.Value;
                    var status = age >= -ImageClockSkewTolerance && age < maxAge
                        ? ContainerImageInspectionStatus.Fresh
                        : ContainerImageInspectionStatus.Expired;
                    return new ContainerImageInspectionResult(status, CreatedUtc: createdUtc, ExitCode: 0);
                }

                return new ContainerImageInspectionResult(ContainerImageInspectionStatus.Expired, DiagnosticOutput: rawOutput, ExitCode: 0);
            }

            if (ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
                    result.ExitCode,
                    result.StandardOutput,
                    result.StandardError,
                    targetOptions,
                    out var dockerDiagnostic))
            {
                return new ContainerImageInspectionResult(
                    ContainerImageInspectionStatus.DockerUnavailable,
                    DiagnosticOutput: dockerDiagnostic,
                    ExitCode: result.ExitCode);
            }

            return new ContainerImageInspectionResult(
                ContainerImageInspectionStatus.Missing,
                DiagnosticOutput: $"{result.StandardError}\n{result.StandardOutput}".Trim(),
                ExitCode: result.ExitCode);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            var message = ContainerMountAndDriftBuilder.BuildMissingDockerExecutableMessage(targetOptions, ex.Message);
            return new ContainerImageInspectionResult(ContainerImageInspectionStatus.DockerUnavailable, DiagnosticOutput: message);
        }
    }

    private async Task BuildImageAsync(
        ContainerStackImageSpec spec,
        ContainerExecutorOptions targetOptions,
        bool airGappedMode,
        CancellationToken cancellationToken)
    {
        string? tempDir = null;
        try
        {
            tempDir = Path.Combine(Path.GetTempPath(), $"ncf-stack-build-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            string? offlineRelPath = null;
            if (airGappedMode)
            {
                if (spec.IsBaseImage)
                {
                    throw new InvalidOperationException(
                        $"AirGappedMode is enabled and base container image '{spec.ImageTag}' cannot be built offline.");
                }

                if (HasOfflineNuGetPackages(_options.OfflineToolPackagesDirectory))
                {
                    var targetOfflineDir = Path.Combine(tempDir, OfflinePackagesContextSubDir);
                    Directory.CreateDirectory(targetOfflineDir);
                    foreach (var nupkg in Directory.EnumerateFiles(_options.OfflineToolPackagesDirectory!, "*.nupkg"))
                    {
                        File.Copy(nupkg, Path.Combine(targetOfflineDir, Path.GetFileName(nupkg)), overwrite: true);
                    }
                    offlineRelPath = OfflinePackagesContextSubDir;
                }
                else if (spec.Stacks.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"AirGappedMode is enabled and OfflineToolPackagesDirectory does not contain any .nupkg files required to build '{spec.ImageTag}'.");
                }
            }

            var isStandaloneCustom = TryReadStandaloneCustomDockerfile(spec, out _);
            var expectedSha12 = ComputeDockerfileHash(spec);
            var dockerfile = GenerateDockerfile(spec, offlineRelPath);
            var dockerfilePath = Path.Combine(tempDir, "Dockerfile");
            await File.WriteAllTextAsync(dockerfilePath, dockerfile, Utf8NoBom, cancellationToken).ConfigureAwait(false);

            var buildContext = targetOptions.UseWsl
                ? WslPathConverter.ToWslPath(tempDir)
                : tempDir;

            var candidates = spec.IsBaseImage
                ? ContainerExecutorOptions.BaseOsImageCandidates
                : new[] { string.Empty };

            for (var i = 0; i < candidates.Count; i++)
            {
                var dockerArgs = new List<string> { "build" };
                if (!string.IsNullOrWhiteSpace(spec.Platform))
                {
                    dockerArgs.AddRange(["--platform", spec.Platform]);
                }

                if (spec.IsBaseImage && i > 0)
                {
                    dockerArgs.AddRange(["--build-arg", $"{ContainerExecutorOptions.BaseImageBuildArgName}={candidates[i]}"]);
                }

                if (isStandaloneCustom)
                {
                    dockerArgs.AddRange(["--label", $"{DockerfileHashLabelName}={expectedSha12}"]);
                    if (spec.DotnetWorkloads.Count > 0)
                    {
                        dockerArgs.AddRange(["--label", $"{DotnetWorkloadsLabelName}={string.Join(',', spec.DotnetWorkloads)}"]);
                    }
                }

                dockerArgs.AddRange(["-t", spec.ImageTag, buildContext]);

                var buildSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                    targetOptions,
                    dockerArgs,
                    timeoutSeconds: DockerBuildTimeoutSeconds);

                _logger.LogInformation("Building container image '{Image}' (platform={Platform})...", spec.ImageTag, spec.Platform ?? "default");
                var result = await _processRunner.RunAsync(buildSpec, cancellationToken).ConfigureAwait(false);
                if (result == null)
                {
                    throw new ContainerImageBuildException(
                        spec.ImageTag,
                        -1,
                        "Container CLI process runner returned null.",
                        $"Failed to build container image '{spec.ImageTag}': process runner returned null.");
                }

                if (result.ExitCode == 0)
                {
                    _logger.LogInformation("Successfully built container image '{Image}'.", spec.ImageTag);
                    return;
                }

                if (ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
                        result.ExitCode,
                        result.StandardOutput,
                        result.StandardError,
                        targetOptions,
                        out var dockerDiagnostic))
                {
                    throw new DockerUnavailableException(dockerDiagnostic);
                }

                var details = CombineOutput(result.StandardError, result.StandardOutput);
                if (spec.IsBaseImage && i + 1 < candidates.Count && IsBaseImageRegistryFailure(details))
                {
                    _logger.LogWarning(
                        "Building base image '{Image}' from '{BaseOsImage}' failed with registry error; trying fallback '{NextBaseOsImage}'.",
                        spec.ImageTag,
                        candidates[i],
                        candidates[i + 1]);
                    continue;
                }

                throw new ContainerImageBuildException(
                    spec.ImageTag,
                    result.ExitCode,
                    details,
                    $"Failed to build container image '{spec.ImageTag}' (exit code {result.ExitCode}): {details}");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            var message = ContainerMountAndDriftBuilder.BuildMissingDockerExecutableMessage(targetOptions, ex.Message);
            throw new DockerUnavailableException(message, ex);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (Exception deleteEx)
                {
                    _logger.LogWarning(deleteEx, "Failed to clean up temporary stack build directory '{TempDir}'", tempDir);
                }
            }
        }
    }

    private static ContainerStackImageSpec BuildBaseImageSpec(string targetArch, string? platform = null) =>
        new(
            ImageTag: GetBaseImageTag(platform, targetArch),
            Stacks: [],
            SdkVersions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            DotnetWorkloads: [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: platform,
            TargetArchitecture: targetArch,
            CustomDockerfilePath: null,
            IsBaseImage: true,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>(StringComparer.Ordinal));

    internal static string? ResolveValidatedCustomDockerfilePath(string workspaceDir, string? configuredRelativePath)
    {
        var rootFull = Path.GetFullPath(workspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var candidateRelative = !string.IsNullOrWhiteSpace(configuredRelativePath)
            ? configuredRelativePath.Trim()
            : Path.Combine(".nightcodeforge", "Dockerfile");

        var candidateFull = Path.IsPathRooted(candidateRelative)
            ? Path.GetFullPath(candidateRelative)
            : Path.GetFullPath(Path.Combine(workspaceDir, candidateRelative));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!candidateFull.StartsWith(rootFull, comparison))
        {
            throw new ArgumentException(
                $"Custom Dockerfile path '{candidateRelative}' resolves outside workspace directory '{workspaceDir}'.",
                nameof(configuredRelativePath));
        }

        EnsureNoSymlinkEscape(candidateFull, rootFull, workspaceDir, candidateRelative, nameof(configuredRelativePath), comparison);

        return File.Exists(candidateFull) ? candidateFull : null;
    }

    private static void EnsureNoSymlinkEscape(
        string candidateFull,
        string rootFull,
        string workspaceDir,
        string candidateRelative,
        string paramName,
        StringComparison comparison)
    {
        var relativeFromRoot = candidateFull[rootFull.Length..];
        var segments = relativeFromRoot.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var isLast = i == segments.Length - 1;
            var info = TryGetFileSystemInfo(current, expectDirectory: !isLast);
            if (info is null || !IsReparsePoint(info))
            {
                continue;
            }

            FileSystemInfo? finalTarget;
            try
            {
                finalTarget = info.ResolveLinkTarget(returnFinalTarget: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ArgumentException(
                    $"Custom Dockerfile path '{candidateRelative}' contains an unresolvable symlink inside workspace directory '{workspaceDir}'.",
                    paramName,
                    ex);
            }

            if (finalTarget is null)
            {
                throw new ArgumentException(
                    $"Custom Dockerfile path '{candidateRelative}' contains a dangling or unresolvable symlink inside workspace directory '{workspaceDir}'.",
                    paramName);
            }

            var targetFull = Path.GetFullPath(finalTarget.FullName);
            if (finalTarget is DirectoryInfo && !targetFull.EndsWith(Path.DirectorySeparatorChar))
            {
                targetFull += Path.DirectorySeparatorChar;
            }

            if (!targetFull.StartsWith(rootFull, comparison))
            {
                throw new ArgumentException(
                    $"Custom Dockerfile path '{candidateRelative}' resolves via symlink outside workspace directory '{workspaceDir}'.",
                    paramName);
            }
        }
    }

    private static FileSystemInfo? TryGetFileSystemInfo(string path, bool expectDirectory)
    {
        FileSystemInfo info = expectDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        if (info.Exists || info.LinkTarget is not null)
        {
            return info;
        }

        // Handle case where an intermediate segment is a symlink to a file or final segment is a directory symlink.
        FileSystemInfo alternate = expectDirectory ? new FileInfo(path) : new DirectoryInfo(path);
        return alternate.Exists || alternate.LinkTarget is not null ? alternate : null;
    }

    private static bool IsReparsePoint(FileSystemInfo info)
    {
        if (info.LinkTarget is not null)
        {
            return true;
        }

        var attributes = info.Attributes;
        return attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0;
    }

    private static bool HasFromInstruction(string dockerfileContent) =>
        dockerfileContent
            .Split('\n')
            .Select(line => line.TrimStart())
            .Any(line => !string.IsNullOrEmpty(line) && !line.StartsWith('#') && DockerfileFromInstructionRegex().IsMatch(line));

    private static void ValidateSdkVersion(string stack, string version)
    {
        if (!SdkVersionValidationRegex().IsMatch(version))
        {
            throw new ArgumentException(
                $"Invalid SDK version '{version}' for stack '{stack}'. Expected pattern '^[0-9]+(\\.[0-9]+){{0,2}}(-[a-zA-Z0-9._-]+)?$'.");
        }
    }

    private static void ValidateDotnetWorkload(string workload)
    {
        if (!DotnetWorkloadValidationRegex().IsMatch(workload))
        {
            throw new ArgumentException(
                $"Invalid .NET workload name '{workload}'. Expected pattern '^[a-zA-Z0-9][a-zA-Z0-9._-]*$'.");
        }
    }

    private static bool HasOfflineNuGetPackages(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        Directory.Exists(directory) &&
        Directory.EnumerateFiles(directory, "*.nupkg").Any();

    private static List<string> ResolveNormalizedStacks(WorkspaceProjectConfig? config, string? workspaceDir)
    {
        var stacks = new List<string>();
        if (config?.Container?.Stacks is { Count: > 0 })
        {
            stacks.AddRange(config.Container.Stacks
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(CodeStack.NormalizeStack));
            return stacks;
        }

        if (!string.IsNullOrWhiteSpace(config?.CodeStack))
        {
            var norm = CodeStack.NormalizeStack(config.CodeStack);
            if (!string.Equals(norm, CodeStack.Universal, StringComparison.OrdinalIgnoreCase))
            {
                stacks.Add(norm);
                return stacks;
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceDir))
        {
            var detected = CodeStackPresets.Detect(workspaceDir);
            if (detected != null)
            {
                stacks.Add(detected.Name);
            }
        }

        return stacks;
    }

    private string? FindExistingWorkspaceDirectory(SandboxScopeDescriptor scope)
    {
        foreach (var candidate in new[] { scope.CanonicalClonePath, scope.Ext4MirrorPath, scope.RepositoryPath, scope.HostWorkspacePath })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            if (WslPathConverter.IsWslPath(candidate))
            {
                var hostPath = !string.IsNullOrWhiteSpace(scope.WslDistribution)
                    ? _pathResolver.ToHostPath(candidate, scope.WslDistribution)
                    : _pathResolver.ToHostPath(candidate);
                if (!string.IsNullOrWhiteSpace(hostPath) && Directory.Exists(hostPath))
                {
                    return hostPath;
                }
            }
        }

        return null;
    }

    private void DetectMauiOrAndroidMarkers(
        string workspaceDir,
        out bool hasDotnetMauiOrAndroid,
        out bool requiresMauiWorkload,
        out bool hasJvmAndroid)
    {
        hasDotnetMauiOrAndroid = false;
        requiresMauiWorkload = false;
        hasJvmAndroid = false;

        var msbuildFiles = EnumerateLimitedFiles(workspaceDir, "*.csproj")
            .Concat(EnumerateLimitedFiles(workspaceDir, "Directory.Build.props"))
            .Concat(EnumerateLimitedFiles(workspaceDir, "Directory.Packages.props"));

        foreach (var file in msbuildFiles)
        {
            try
            {
                var content = File.ReadAllText(file);
                if (UseMauiRegex().IsMatch(content))
                {
                    requiresMauiWorkload = true;
                    hasDotnetMauiOrAndroid = true;
                }
                else if (AndroidTfmRegex().IsMatch(content))
                {
                    hasDotnetMauiOrAndroid = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Skipping unreadable MSBuild file '{FilePath}' during stack marker detection.", file);
            }
        }

        // Only treat AndroidManifest.xml as JVM/Gradle Android when the repo is not .NET MAUI/Android.
        if (!hasDotnetMauiOrAndroid && EnumerateLimitedFiles(workspaceDir, "AndroidManifest.xml").Any())
        {
            hasJvmAndroid = true;
        }

        foreach (var gradle in EnumerateLimitedFiles(workspaceDir, "build.gradle*"))
        {
            try
            {
                var content = File.ReadAllText(gradle);
                if (content.Contains("com.android.application", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("com.android.library", StringComparison.OrdinalIgnoreCase))
                {
                    hasJvmAndroid = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Skipping unreadable Gradle file '{FilePath}' during stack marker detection.", gradle);
            }
        }
    }

    private IEnumerable<string> EnumerateLimitedFiles(string rootDir, string pattern)
    {
        var results = new List<string>();
        CollectFiles(rootDir, pattern, depth: 0, maxDepth: MarkerScanMaxDepth, results);
        return results;
    }

    private void CollectFiles(string dir, string pattern, int depth, int maxDepth, List<string> results)
    {
        if (depth > maxDepth)
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, pattern))
            {
                if (IsReparsePoint(new FileInfo(file)))
                {
                    _logger.LogDebug("Skipping symlink/reparse file '{FilePath}' during stack marker detection.", file);
                    continue;
                }

                results.Add(file);
            }

            if (depth == maxDepth)
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') ||
                    name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsReparsePoint(new DirectoryInfo(sub)))
                {
                    _logger.LogDebug("Skipping symlink/reparse directory '{DirectoryPath}' during stack marker detection.", sub);
                    continue;
                }

                CollectFiles(sub, pattern, depth + 1, maxDepth, results);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Skipping inaccessible directory '{DirectoryPath}' during stack marker detection.", dir);
        }
    }

    private static IReadOnlyList<string> ComputeStackExtraPaths(IReadOnlyList<string> stacks, bool includeAndroidSdk, bool includeJdk)
    {
        var paths = new List<string>();
        if (stacks.Contains(CodeStack.DotNet, StringComparer.OrdinalIgnoreCase))
        {
            paths.Add(DotnetRootPath);
        }
        if (stacks.Contains(CodeStack.Python, StringComparer.OrdinalIgnoreCase))
        {
            paths.Add(PythonToolsBinPath);
        }
        if (stacks.Contains(CodeStack.Rust, StringComparer.OrdinalIgnoreCase))
        {
            paths.Add(RustCargoBinPath);
        }
        if (stacks.Contains(CodeStack.Go, StringComparer.OrdinalIgnoreCase))
        {
            paths.Add(GoBinPath);
        }
        if (stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase) || includeJdk)
        {
            paths.Add(JavaBinPath);
        }
        if (includeAndroidSdk)
        {
            paths.Add($"{AndroidSdkPath}/platform-tools");
            paths.Add($"{AndroidSdkPath}/cmdline-tools/latest/bin");
        }

        return paths;
    }

    private static IReadOnlyDictionary<string, string> ComputeStackEnvironmentVariables(IReadOnlyList<string> stacks, bool includeAndroidSdk, bool includeJdk)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (stacks.Contains(CodeStack.DotNet, StringComparer.OrdinalIgnoreCase))
        {
            env[ContainerExecutorOptions.DotNetRootEnvVarName] = DotnetRootPath;
        }
        if (stacks.Contains(CodeStack.Rust, StringComparer.OrdinalIgnoreCase))
        {
            env[ContainerExecutorOptions.RustupHomeEnvVarName] = RustupHomePath;
            env[ContainerExecutorOptions.CargoHomeEnvVarName] = ContainerExecutorOptions.ContainerCargoCachePath;
        }
        if (stacks.Contains(CodeStack.Go, StringComparer.OrdinalIgnoreCase))
        {
            env["GOROOT"] = GoRootPath;
        }
        if (stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase) || includeJdk)
        {
            env[ContainerExecutorOptions.JavaHomeEnvVarName] = JavaHomePath;
        }
        if (includeAndroidSdk)
        {
            env[ContainerExecutorOptions.AndroidHomeEnvVarName] = AndroidSdkPath;
            env[ContainerExecutorOptions.AndroidSdkRootEnvVarName] = AndroidSdkPath;
        }

        return env;
    }

    private static string GetSdkVersion(ContainerStackImageSpec spec, string stack, string defaultVersion) =>
        spec.SdkVersions.TryGetValue(stack, out var ver) && !string.IsNullOrWhiteSpace(ver)
            ? ver.Trim()
            : defaultVersion;

    private static bool IsBaseImageRegistryFailure(string? output) =>
        !string.IsNullOrWhiteSpace(output) &&
        BaseImageRegistryFailureMarkers.Any(m => output.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static string CombineOutput(string? stderr, string? stdout)
    {
        var e = (stderr ?? string.Empty).Trim();
        var o = (stdout ?? string.Empty).Trim();
        return (e, o) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => $"{e}\n{o}",
            ({ Length: > 0 }, _) => e,
            _ => o
        };
    }

    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    private static string ComputeSha12(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes)[..12];
    }

    /// <inheritdoc />
    public async Task<StackImagePruneResult> PruneOrphanedStackImagesAsync(
        IReadOnlySet<string> protectedImageTags,
        bool dryRun,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string containerCliExecutable,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protectedImageTags);
        ArgumentException.ThrowIfNullOrWhiteSpace(containerCliExecutable);

        var targetOptions = new ContainerExecutorOptions
        {
            UseWsl = useWsl,
            WslDistribution = wslDistribution,
            WslExecutable = string.IsNullOrWhiteSpace(wslExecutable) ? ContainerRuntimeDetector.DefaultWslExecutable : wslExecutable.Trim(),
            ShellExecutable = containerCliExecutable.Trim()
        };

        var stackImages = await ListLocalStackImagesAsync(targetOptions, cancellationToken).ConfigureAwait(false);
        var (referencedTags, referencedIds) = await ListContainerImageReferencesAsync(targetOptions, cancellationToken)
            .ConfigureAwait(false);

        var normalizedProtected = new HashSet<string>(
            protectedImageTags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var kept = new List<StackImageEntry>();
        var candidates = new List<StackImageEntry>();
        long reclaimableBytes = 0;

        foreach (var image in stackImages)
        {
            var isReferencedByContainer =
                referencedTags.Contains(image.ImageTag) ||
                referencedIds.Any(refId => MatchesImageId(image.ImageId, refId));

            var isProtectedTarget = normalizedProtected.Contains(image.ImageTag);

            if (isReferencedByContainer || isProtectedTarget)
            {
                var reason = isReferencedByContainer && isProtectedTarget
                    ? $"{ProtectedByContainerReason}; {ProtectedByTargetReason}"
                    : isReferencedByContainer
                        ? ProtectedByContainerReason
                        : ProtectedByTargetReason;

                kept.Add(image with
                {
                    IsReferencedByContainer = isReferencedByContainer,
                    IsProtectedTarget = isProtectedTarget,
                    ProtectionReason = reason
                });
            }
            else
            {
                candidates.Add(image);
                reclaimableBytes += image.SizeBytes;
            }
        }

        var removedTags = new List<string>();
        long reclaimedBytes = 0;

        if (!dryRun)
        {
            foreach (var candidate in candidates)
            {
                var rmiSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                    targetOptions,
                    ["rmi", candidate.ImageTag],
                    timeoutSeconds: PruneRemoveTimeoutSeconds);

                var rmiResult = await _processRunner.RunAsync(rmiSpec, cancellationToken).ConfigureAwait(false);
                if (rmiResult == null)
                {
                    throw new DockerUnavailableException(
                        $"Container CLI '{targetOptions.ShellExecutable}' returned no result while removing image '{candidate.ImageTag}'.");
                }

                if (rmiResult.ExitCode != 0)
                {
                    if (ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
                            rmiResult.ExitCode,
                            rmiResult.StandardOutput,
                            rmiResult.StandardError,
                            targetOptions,
                            out var dockerDiagnostic))
                    {
                        throw new DockerUnavailableException(dockerDiagnostic);
                    }

                    throw new InvalidOperationException(
                        $"Failed to remove orphaned stack image '{candidate.ImageTag}' (exit code {rmiResult.ExitCode}): {CombineOutput(rmiResult.StandardError, rmiResult.StandardOutput)}");
                }

                removedTags.Add(candidate.ImageTag);
                reclaimedBytes += candidate.SizeBytes;
                _logger.LogInformation(
                    "Pruned orphaned stack image {ImageTag} ({ImageId}, {SizeBytes} bytes).",
                    candidate.ImageTag,
                    candidate.ImageId,
                    candidate.SizeBytes);
            }
        }

        return new StackImagePruneResult(
            DryRun: dryRun,
            TotalStackImages: stackImages.Count,
            KeptCount: kept.Count,
            CandidateCount: candidates.Count,
            RemovedCount: removedTags.Count,
            ReclaimableBytes: reclaimableBytes,
            ReclaimedBytes: reclaimedBytes,
            Candidates: candidates,
            Kept: kept,
            RemovedImageTags: removedTags);
    }

    private async Task<List<StackImageEntry>> ListLocalStackImagesAsync(
        ContainerExecutorOptions targetOptions,
        CancellationToken cancellationToken)
    {
        // Quote-free, pipe-free format for WSL2 safety.
        var listSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["image", "ls", "--format", StackImageListFormat],
            timeoutSeconds: PruneListTimeoutSeconds);

        var listResult = await _processRunner.RunAsync(listSpec, cancellationToken).ConfigureAwait(false);
        if (listResult == null)
        {
            throw new DockerUnavailableException(
                $"Container CLI '{targetOptions.ShellExecutable}' returned no result while listing images.");
        }

        if (listResult.ExitCode != 0)
        {
            if (ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
                    listResult.ExitCode,
                    listResult.StandardOutput,
                    listResult.StandardError,
                    targetOptions,
                    out var dockerDiagnostic))
            {
                throw new DockerUnavailableException(dockerDiagnostic);
            }

            throw new InvalidOperationException(
                $"Failed to list local container images (exit code {listResult.ExitCode}): {CombineOutput(listResult.StandardError, listResult.StandardOutput)}");
        }

        var entries = new List<StackImageEntry>();
        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in (listResult.StandardOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split(',', 4);
            if (parts.Length < 3)
            {
                continue;
            }

            var imageTag = parts[0].Trim();
            var imageId = parts[1].Trim();
            var sizeRaw = parts[2].Trim();
            var createdAt = parts.Length >= 4 ? parts[3].Trim() : null;

            if (string.IsNullOrEmpty(imageTag) ||
                imageTag.Contains(NoneImageToken, StringComparison.OrdinalIgnoreCase) ||
                !imageTag.StartsWith(StackImagePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seenTags.Add(imageTag))
            {
                continue;
            }

            entries.Add(new StackImageEntry(
                ImageTag: imageTag,
                ImageId: imageId,
                SizeBytes: ParseDockerSizeToBytes(sizeRaw),
                CreatedAt: string.IsNullOrWhiteSpace(createdAt) ? null : createdAt,
                IsReferencedByContainer: false,
                IsProtectedTarget: false,
                ProtectionReason: null));
        }

        return entries;
    }

    private async Task<(HashSet<string> ReferencedTags, HashSet<string> ReferencedIds)> ListContainerImageReferencesAsync(
        ContainerExecutorOptions targetOptions,
        CancellationToken cancellationToken)
    {
        var referencedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containerIds = new List<string>();
        var seenContainerIds = new HashSet<string>(StringComparer.Ordinal);

        // Single quote-free, pipe-free ps call to avoid race windows and extra subprocess overhead.
        var psSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["ps", "-a", "--format", ContainerIdAndImageFormat],
            timeoutSeconds: PruneListTimeoutSeconds);

        var psResult = await _processRunner.RunAsync(psSpec, cancellationToken).ConfigureAwait(false);
        if (psResult == null)
        {
            throw new DockerUnavailableException(
                $"Container CLI '{targetOptions.ShellExecutable}' returned no result while listing containers.");
        }

        if (psResult.ExitCode != 0)
        {
            if (ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
                    psResult.ExitCode,
                    psResult.StandardOutput,
                    psResult.StandardError,
                    targetOptions,
                    out var dockerDiagnostic))
            {
                throw new DockerUnavailableException(dockerDiagnostic);
            }

            throw new InvalidOperationException(
                $"Failed to list containers for image reference check (exit code {psResult.ExitCode}): {CombineOutput(psResult.StandardError, psResult.StandardOutput)}");
        }

        foreach (var rawLine in (psResult.StandardOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split(',', 2);
            if (parts.Length < 2)
            {
                continue;
            }

            var containerId = parts[0].Trim();
            var imageRef = parts[1].Trim();

            if (!string.IsNullOrEmpty(containerId) && seenContainerIds.Add(containerId))
            {
                containerIds.Add(containerId);
            }

            if (!string.IsNullOrEmpty(imageRef))
            {
                referencedTags.Add(imageRef);
                var normalizedId = NormalizeImageId(imageRef);
                if (!string.IsNullOrEmpty(normalizedId))
                {
                    referencedIds.Add(normalizedId);
                }
            }
        }

        if (containerIds.Count > 0)
        {
            var inspectArgs = new List<string>(3 + containerIds.Count)
            {
                "inspect",
                "-f",
                ContainerImageAndConfigFormat
            };
            inspectArgs.AddRange(containerIds);

            var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                inspectArgs,
                timeoutSeconds: PruneListTimeoutSeconds);

            var inspectResult = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
            if (inspectResult == null)
            {
                throw new DockerUnavailableException(
                    $"Container CLI '{targetOptions.ShellExecutable}' returned no result while inspecting container images.");
            }

            if (inspectResult.ExitCode != 0)
            {
                if (ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
                        inspectResult.ExitCode,
                        inspectResult.StandardOutput,
                        inspectResult.StandardError,
                        targetOptions,
                        out var dockerDiagnostic))
                {
                    throw new DockerUnavailableException(dockerDiagnostic);
                }

                throw new InvalidOperationException(
                    $"Failed to inspect container images for pruning protection (exit code {inspectResult.ExitCode}): {CombineOutput(inspectResult.StandardError, inspectResult.StandardOutput)}");
            }

            foreach (var line in (inspectResult.StandardOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split(',', 2);
                var imageId = parts[0].Trim();
                var configImage = parts.Length > 1 ? parts[1].Trim() : string.Empty;

                var normalizedId = NormalizeImageId(imageId);
                if (!string.IsNullOrEmpty(normalizedId))
                {
                    referencedIds.Add(normalizedId);
                }

                if (!string.IsNullOrEmpty(configImage))
                {
                    referencedTags.Add(configImage);
                }
            }
        }

        return (referencedTags, referencedIds);
    }

    private static string NormalizeImageId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return string.Empty;
        }

        var trimmed = rawId.Trim();
        return trimmed.StartsWith(Sha256DigestPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[Sha256DigestPrefix.Length..]
            : trimmed;
    }

    private static bool MatchesImageId(string candidateId, string referenceId)
    {
        var left = NormalizeImageId(candidateId);
        var right = NormalizeImageId(referenceId);
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
        {
            return false;
        }

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (left.Length < MinimumImageIdPrefixLength || right.Length < MinimumImageIdPrefixLength)
        {
            return false;
        }

        return left.StartsWith(right, StringComparison.OrdinalIgnoreCase) ||
               right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
    }

    internal static long ParseDockerSizeToBytes(string? rawSize)
    {
        if (string.IsNullOrWhiteSpace(rawSize))
        {
            return 0L;
        }

        var trimmed = rawSize.Trim();
        var unitStart = 0;
        while (unitStart < trimmed.Length && (char.IsDigit(trimmed[unitStart]) || trimmed[unitStart] == '.'))
        {
            unitStart++;
        }

        if (unitStart == 0)
        {
            return 0L;
        }

        if (!double.TryParse(
                trimmed[..unitStart],
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var value) ||
            value < 0)
        {
            return 0L;
        }

        var unit = trimmed[unitStart..].Trim().ToUpperInvariant();
        var multiplier = unit switch
        {
            "" or "B" => 1L,
            "KB" => BytesPerKiloDecimal,
            "MB" => BytesPerMegaDecimal,
            "GB" => BytesPerGigaDecimal,
            "TB" => BytesPerTeraDecimal,
            "KIB" => BytesPerKibiBinary,
            "MIB" => BytesPerMebiBinary,
            "GIB" => BytesPerGibiBinary,
            "TIB" => BytesPerTebiBinary,
            _ => 0L
        };

        return multiplier == 0L ? 0L : (long)Math.Round(value * multiplier, MidpointRounding.AwayFromZero);
    }
}
