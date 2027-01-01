using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Agents.Diagnostics;

/// <summary>
/// Runtime and stack context passed into <see cref="EnvironmentDoctorProbe"/> so container diagnostics
/// validate the active runtime flavor, SELinux/rootless writability, stack tools, workloads, and named volumes.
/// </summary>
internal sealed record EnvironmentDoctorContext(
    ContainerRuntimeFlavor? RuntimeFlavor,
    string? ContainerArchitecture,
    bool IsRootless,
    bool IsSelinuxEnforcing,
    string? ContainerImage,
    IReadOnlyList<string> Stacks,
    IReadOnlyList<string> DotnetWorkloads,
    bool IncludeAndroidSdk,
    bool IncludePlaywrightDeps,
    bool IncludeAcpTools,
    bool IncludeGeminiConfig = false,
    bool IncludeCargoCache = false,
    DateTimeOffset? ImageCreatedAtUtc = null,
    bool IsBaseImage = false,
    SandboxScopeKind? ScopeKind = null)
{
    public const int ImageStaleThresholdDays = 30;

    public static readonly EnvironmentDoctorContext Empty = new(
        RuntimeFlavor: null,
        ContainerArchitecture: null,
        IsRootless: false,
        IsSelinuxEnforcing: false,
        ContainerImage: null,
        Stacks: [],
        DotnetWorkloads: [],
        IncludeAndroidSdk: false,
        IncludePlaywrightDeps: false,
        IncludeAcpTools: false,
        IncludeGeminiConfig: false,
        IncludeCargoCache: false,
        ImageCreatedAtUtc: null,
        IsBaseImage: false,
        ScopeKind: null);

    public bool IsBaseOnlyScope =>
        IsBaseImage || ScopeKind == SandboxScopeKind.SystemNightwatch;

    public bool HasAndroidOrMaui =>
        IncludeAndroidSdk ||
        DotnetWorkloads.Any(w => w.Contains("android", StringComparison.OrdinalIgnoreCase));

    public bool HasStack(string stack) =>
        !IsBaseOnlyScope &&
        (Stacks.Count == 0 ||
         Stacks.Any(s => string.Equals(s, stack, StringComparison.OrdinalIgnoreCase)));

    public string FormatImageFreshness()
    {
        if (!ImageCreatedAtUtc.HasValue)
        {
            return "Unknown";
        }

        return (DateTimeOffset.UtcNow - ImageCreatedAtUtc.Value).TotalDays > ImageStaleThresholdDays
            ? "Stale (>30d)"
            : "Fresh";
    }
}

/// <summary>
/// Builds and parses the single-round-trip Environment Doctor diagnostic script.
/// </summary>
internal static partial class EnvironmentDoctorProbe
{
    [GeneratedRegex(@"^\s*\d+\.\d+\.\d+[^\s]*\s+\[.+\]", RegexOptions.CultureInvariant)]
    private static partial Regex SdkVersionLineRegex();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidEnvVarNameRegex();

    internal const string IdentityMarker = "===NCF_DOC:IDENTITY===";
    internal const string TmpCachesMarker = "===NCF_DOC:TMP_CACHES===";
    internal const string MountsMarker = "===NCF_DOC:MOUNTS===";
    internal const string GitMarker = "===NCF_DOC:GIT===";
    internal const string ToolsMarker = "===NCF_DOC:TOOLS===";
    internal const string IcuMarker = "===NCF_DOC:ICU===";
    internal const string CustomEnvMarker = "===NCF_DOC:CUSTOM_ENV===";
    internal const string CustomEnvLinePrefix = "CUSTOM_ENV";
    internal const string CustomEnvSetToken = "SET";
    internal const string CustomEnvMissingToken = "MISSING";
    internal const string CustomEnvCategory = "Environment";
    internal const string CustomEnvCheckName = "Custom Environment Variables";
    internal const string WindowsNativeIcuToken = "windows-native";
    internal const string MountsSkippedKey = "MOUNTS_SKIPPED";
    internal const string IsBaseImageKey = "IS_BASE_IMAGE";
    internal const string WorkspacePathKey = "WORKSPACE_PATH";
    internal const string WorkspaceExpectedRoKey = "WORKSPACE_EXPECTED_RO";
    internal const string WorkspaceWritableKey = "WORKSPACE_WRITABLE";
    internal const string HomeWritableKey = "HOME_WRITABLE";

    private static readonly string[] BaseCoreTools = ["git", "rg"];
    private static readonly string[] CoreTools = ["git", "rg", "dotnet"];
    private static readonly string[] CompanionTools = ["csnav", "mdfetch", "codecondenser", "ncf"];
    private static readonly string[] StackRuntimeTools = ["node", "java", "rustc", "cargo", "go", "uv"];
    private static readonly string[] AllProbedTools = [.. CoreTools, .. CompanionTools];

    private static readonly string[] ContainerStorageProbePaths =
    [
        "/tmp",
        ContainerExecutorOptions.ContainerNuGetCachePath,
        ContainerExecutorOptions.ContainerNpmCachePath,
        ContainerExecutorOptions.ContainerPnpmStorePath,
        ContainerExecutorOptions.ContainerCargoCachePath,
        ContainerExecutorOptions.ContainerPlaywrightCachePath,
        ContainerExecutorOptions.FallbackNpmCachePath,
        ContainerExecutorOptions.FallbackPnpmStorePath
    ];

    public static string BuildScript(
        SandboxScopeDescriptor scope,
        IReadOnlyList<EnvironmentMountInfo> expectedMounts,
        ExecutionTier? runtimeTier = null,
        bool? isWindowsOverride = null) =>
        BuildScript(scope, expectedMounts, runtimeTier, context: null, isWindowsOverride: isWindowsOverride);

    public static string BuildScript(
        SandboxScopeDescriptor scope,
        IReadOnlyList<EnvironmentMountInfo> expectedMounts,
        ExecutionTier? runtimeTier,
        EnvironmentDoctorContext? context,
        bool? isWindowsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(expectedMounts);

        var effectiveTier = runtimeTier ?? MapExecutionTier(scope.ExecutionMode);
        var effectiveContext = context ?? EnvironmentDoctorContext.Empty;
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch && !effectiveContext.ScopeKind.HasValue)
        {
            effectiveContext = effectiveContext with { ScopeKind = scope.ScopeKind };
        }

        var isWindows = isWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        if (isWindows && effectiveTier == ExecutionTier.BareHost)
        {
            return BuildWindowsBareHostScript(scope, expectedMounts, effectiveTier, effectiveContext);
        }

        return BuildPosixScript(scope, expectedMounts, effectiveTier, effectiveContext, isWindows);
    }

    internal static bool ResolveExpectedWorkspaceReadOnly(
        SandboxScopeDescriptor scope,
        IReadOnlyList<EnvironmentMountInfo> expectedMounts)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(expectedMounts);

        if (scope.SecurityTier == SandboxSecurityTier.RestrictedReadOnly ||
            scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            return true;
        }

        var normalizedWorkDir = VirtualMountEntry.NormalizeVirtualPath(scope.DefaultWorkingDirectory);
        EnvironmentMountInfo? bestMatch = null;
        var bestLength = -1;

        foreach (var mount in expectedMounts)
        {
            if (string.IsNullOrWhiteSpace(mount.ContainerPath))
            {
                continue;
            }

            var normalizedMountPath = VirtualMountEntry.NormalizeVirtualPath(mount.ContainerPath);
            var isExact = string.Equals(normalizedWorkDir, normalizedMountPath, StringComparison.OrdinalIgnoreCase);
            var prefixWithSlash = normalizedMountPath.EndsWith('/') ? normalizedMountPath : normalizedMountPath + "/";
            var isPrefix = normalizedWorkDir.StartsWith(prefixWithSlash, StringComparison.OrdinalIgnoreCase);

            if ((isExact || isPrefix) && normalizedMountPath.Length > bestLength)
            {
                bestLength = normalizedMountPath.Length;
                bestMatch = mount;
            }
        }

        return bestMatch?.IsReadOnly ?? false;
    }

    private static string BuildPosixScript(
        SandboxScopeDescriptor scope,
        IReadOnlyList<EnvironmentMountInfo> expectedMounts,
        ExecutionTier effectiveTier,
        EnvironmentDoctorContext context,
        bool isWindows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("set +e");

        // 1. Identity, Runtime Context, $HOME & /workspace writability
        sb.AppendLine($"echo \"{IdentityMarker}\"");
        sb.AppendLine("echo \"UID=$(id -u 2>/dev/null || echo unknown)\"");
        sb.AppendLine("echo \"GID=$(id -g 2>/dev/null || echo unknown)\"");
        sb.AppendLine("echo \"USER=$(id -un 2>/dev/null || echo unknown)\"");
        sb.AppendLine("echo \"HOME=${HOME:-unset}\"");
        sb.AppendLine("[ -n \"$HOME\" ] && [ -w \"$HOME\" ] && echo \"HOME_WRITABLE=1\" || echo \"HOME_WRITABLE=0\"");
        var isBaseOnly = context.IsBaseOnlyScope;
        var workspaceExpectedRo = ResolveExpectedWorkspaceReadOnly(scope, expectedMounts);
        sb.AppendLine($"echo \"{IsBaseImageKey}={(isBaseOnly ? "1" : "0")}\"");
        sb.AppendLine($"echo {ShellQuoting.QuotePosix($"{WorkspacePathKey}={scope.DefaultWorkingDirectory}")}");
        sb.AppendLine($"echo \"{WorkspaceExpectedRoKey}={(workspaceExpectedRo ? "1" : "0")}\"");
        if (context.RuntimeFlavor.HasValue)
        {
            sb.AppendLine($"echo {ShellQuoting.QuotePosix($"RUNTIME_FLAVOR={context.RuntimeFlavor.Value}")}");
        }
        if (!string.IsNullOrWhiteSpace(context.ContainerArchitecture))
        {
            sb.AppendLine($"echo {ShellQuoting.QuotePosix($"CONTAINER_ARCH={context.ContainerArchitecture}")}");
        }
        sb.AppendLine($"echo \"ROOTLESS={(context.IsRootless ? "1" : "0")}\"");
        sb.AppendLine($"echo \"SELINUX={(context.IsSelinuxEnforcing ? "1" : "0")}\"");
        if (!string.IsNullOrWhiteSpace(context.ContainerImage))
        {
            sb.AppendLine($"echo {ShellQuoting.QuotePosix($"IMAGE={context.ContainerImage}")}");
        }

        if (effectiveTier == ExecutionTier.ContainerSandbox)
        {
            var wsPath = ShellQuoting.QuotePosix(scope.DefaultWorkingDirectory);
            sb.AppendLine($"[ -w {wsPath} ] && echo \"{WorkspaceWritableKey}=1\" || echo \"{WorkspaceWritableKey}=0\"");
        }

        // 2. /tmp & package caches (including /cache/cargo, /cache/ms-playwright, and npm/pnpm /tmp fallbacks)
        sb.AppendLine($"echo \"{TmpCachesMarker}\"");
        if (effectiveTier == ExecutionTier.ContainerSandbox)
        {
            sb.AppendLine($"echo \"CARGO_CACHE_EXPECTED={(context.IncludeCargoCache ? "1" : "0")}\"");
        }
        var storagePathsToProbe = effectiveTier == ExecutionTier.ContainerSandbox
            ? ContainerStorageProbePaths
            : [ContainerStorageProbePaths[0]];
        var quotedStoragePaths = string.Join(' ', storagePathsToProbe.Select(ShellQuoting.QuotePosix));
        sb.AppendLine($"for d in {quotedStoragePaths}; do");
        sb.AppendLine("  if [ ! -e \"$d\" ]; then echo \"DIR|$d|MISSING\";");
        sb.AppendLine("  elif [ -w \"$d\" ]; then echo \"DIR|$d|RW\";");
        sb.AppendLine("  else echo \"DIR|$d|RO\"; fi");
        sb.AppendLine("done");

        // 3. Virtual mount & named volume integrity
        sb.AppendLine($"echo \"{MountsMarker}\"");
        if (effectiveTier == ExecutionTier.ContainerSandbox)
        {
            var mountsToCheck = SelectMountsToProbe(scope, expectedMounts, effectiveTier, context, isWindows);
            foreach (var mount in mountsToCheck)
            {
                var expectedMode = mount.IsReadOnly ? "RO" : "RW";
                var probePath = mount.ContainerPath;
                var quotedPath = ShellQuoting.QuotePosix(probePath);
                var missingPayload = ShellQuoting.QuotePosix($"MOUNT|{probePath}|{expectedMode}|MISSING");
                var rwPayload = ShellQuoting.QuotePosix($"MOUNT|{probePath}|{expectedMode}|RW");
                var roPayload = ShellQuoting.QuotePosix($"MOUNT|{probePath}|{expectedMode}|RO");
                sb.AppendLine(
                    $"if [ ! -e {quotedPath} ]; then echo {missingPayload}; " +
                    $"elif [ -w {quotedPath} ]; then echo {rwPayload}; " +
                    $"else echo {roPayload}; fi");
            }
        }
        else
        {
            sb.AppendLine($"echo \"{MountsSkippedKey}={effectiveTier}\"");
        }

        // 4. Git & worktree status
        sb.AppendLine($"echo \"{GitMarker}\"");
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            sb.AppendLine("echo \"GIT_SKIPPED=nightwatch\"");
        }
        else
        {
            sb.AppendLine("if git rev-parse --is-inside-work-tree >/dev/null 2>&1; then");
            sb.AppendLine("  echo \"GIT_WORKTREE=true\"");
            sb.AppendLine("  echo \"GIT_DIR=$(git rev-parse --git-dir 2>&1)\"");
            sb.AppendLine("  git status --short --branch 2>&1");
            sb.AppendLine("else");
            sb.AppendLine("  echo \"GIT_WORKTREE=false\"");
            sb.AppendLine("  git status 2>&1");
            sb.AppendLine("fi");
        }

        // 5. Stack image, primary SDKs, companion tools & Android/MAUI probes
        sb.AppendLine($"echo \"{ToolsMarker}\"");
        if (!string.IsNullOrWhiteSpace(context.ContainerImage))
        {
            sb.AppendLine($"echo {ShellQuoting.QuotePosix($"IMAGE={context.ContainerImage}")}");
            sb.AppendLine($"echo {ShellQuoting.QuotePosix($"IMAGE_FRESHNESS={context.FormatImageFreshness()}")}");
            if (context.ImageCreatedAtUtc.HasValue)
            {
                sb.AppendLine($"echo {ShellQuoting.QuotePosix($"IMAGE_CREATED={context.ImageCreatedAtUtc.Value:O}")}");
            }
        }
        sb.AppendLine("echo \"DOTNET_ROLL_FORWARD=${DOTNET_ROLL_FORWARD:-unset}\"");
        sb.AppendLine("echo \"CARGO_HOME=${CARGO_HOME:-unset}\"");

        var toolsToCheck = BuildToolsListForContext(context);
        var quotedTools = string.Join(' ', toolsToCheck.Select(ShellQuoting.QuotePosix));
        sb.AppendLine($"for cmd in {quotedTools}; do");
        sb.AppendLine("  loc=$(command -v \"$cmd\" 2>/dev/null || true)");
        sb.AppendLine("  echo \"TOOL|$cmd|$loc\"");
        sb.AppendLine("done");

        var checkDotnet = !isBaseOnly && (context.Stacks.Count == 0 || context.HasStack(CodeStack.DotNet));
        if (checkDotnet)
        {
            sb.AppendLine("if command -v dotnet >/dev/null 2>&1; then");
            sb.AppendLine("  echo \"DOTNET_INFO_BEGIN\"");
            sb.AppendLine("  dotnet --info 2>&1");
            sb.AppendLine("  echo \"DOTNET_INFO_END\"");
            sb.AppendLine("fi");
        }

        if (!isBaseOnly)
        {
            sb.AppendLine("if command -v node >/dev/null 2>&1; then echo \"VER|node|$(node -v 2>&1)\"; fi");
            sb.AppendLine("if command -v java >/dev/null 2>&1; then echo \"VER|java|$(java -version 2>&1 | tr '\\n' ' ')\"; fi");
            sb.AppendLine("if command -v rustc >/dev/null 2>&1; then echo \"VER|rustc|$(rustc --version 2>&1)\"; fi");
            sb.AppendLine("if command -v cargo >/dev/null 2>&1; then echo \"VER|cargo|$(cargo --version 2>&1)\"; fi");
            sb.AppendLine("if command -v go >/dev/null 2>&1; then echo \"VER|go|$(go version 2>&1)\"; fi");
            sb.AppendLine("if command -v uv >/dev/null 2>&1; then echo \"VER|uv|$(uv --version 2>&1)\"; fi");
        }

        if (!isBaseOnly && context.HasAndroidOrMaui)
        {
            sb.AppendLine("echo \"ANDROID_CHECK=1\"");
            if (context.DotnetWorkloads.Count > 0)
            {
                sb.AppendLine($"echo {ShellQuoting.QuotePosix($"REQUESTED_WORKLOADS={string.Join(',', context.DotnetWorkloads)}")}");
            }
            sb.AppendLine("echo \"JAVA_HOME=${JAVA_HOME:-unset}\"");
            sb.AppendLine("echo \"ANDROID_HOME=${ANDROID_HOME:-unset}\"");
            sb.AppendLine("if command -v dotnet >/dev/null 2>&1; then");
            sb.AppendLine("  echo \"WORKLOADS_BEGIN\"");
            sb.AppendLine("  dotnet workload list 2>&1");
            sb.AppendLine("  echo \"WORKLOADS_END\"");
            sb.AppendLine("fi");
            sb.AppendLine("for acmd in sdkmanager adb; do");
            sb.AppendLine("  aloc=$(command -v \"$acmd\" 2>/dev/null || true)");
            sb.AppendLine("  echo \"TOOL|$acmd|$aloc\"");
            sb.AppendLine("done");
            sb.AppendLine("SDK_DIR=\"${ANDROID_HOME:-/opt/android-sdk}\"");
            sb.AppendLine("[ -x \"$SDK_DIR/cmdline-tools/latest/bin/sdkmanager\" ] && echo \"ANDROID_SDKMANAGER=1\" || echo \"ANDROID_SDKMANAGER=0\"");
            sb.AppendLine("[ -x \"$SDK_DIR/platform-tools/adb\" ] && echo \"ANDROID_ADB=1\" || echo \"ANDROID_ADB=0\"");
            sb.AppendLine("if [ -d \"$SDK_DIR/licenses\" ] && [ -n \"$(ls -A \"$SDK_DIR/licenses\" 2>/dev/null)\" ]; then echo \"ANDROID_LICENSES=1\"; else echo \"ANDROID_LICENSES=0\"; fi");
            sb.AppendLine("android_plats=$(ls -1d \"$SDK_DIR/platforms\"/android-* 2>/dev/null | xargs -r -n1 basename | tr '\\n' ',' | sed 's/,$//')");
            sb.AppendLine("echo \"ANDROID_PLATFORMS=${android_plats}\"");
            var wsDirQuoted = ShellQuoting.QuotePosix(scope.DefaultWorkingDirectory);
            var findExpr = $"find {wsDirQuoted} -maxdepth 4 \\( -name bin -o -name obj -o -name .git -o -name node_modules \\) -prune -o \\( -name '*.csproj' -o -name 'Directory.Build.props' \\) -type f -print0 2>/dev/null";
            sb.AppendLine("MAUI_HAS_USE=0; MAUI_HAS_ANDROID=0; MAUI_HAS_PLAIN=0");
            sb.AppendLine($"if [ -d {wsDirQuoted} ]; then");
            sb.AppendLine($"  {findExpr} | xargs -0 -r grep -Eil '<UseMaui([^>]*)?>[[:space:]]*true[[:space:]]*</UseMaui>' | grep -q . && MAUI_HAS_USE=1");
            sb.AppendLine($"  {findExpr} | xargs -0 -r grep -Eil '<TargetFrameworks?([^>]*)?>[^<]*net[0-9]+\\.[0-9]+-android' | grep -q . && MAUI_HAS_ANDROID=1");
            sb.AppendLine($"  {findExpr} | xargs -0 -r grep -Eil '<TargetFrameworks?([^>]*)?>[^<]*net[0-9]+\\.[0-9]+([[:space:]]*[;<]|$)' | grep -q . && MAUI_HAS_PLAIN=1");
            sb.AppendLine("fi");
            sb.AppendLine("if [ \"$MAUI_HAS_USE\" = \"1\" ] && [ \"$MAUI_HAS_ANDROID\" = \"1\" ] && [ \"$MAUI_HAS_PLAIN\" = \"1\" ]; then echo \"MAUI_MULTI_TFM_PLAIN_NET=1\"; else echo \"MAUI_MULTI_TFM_PLAIN_NET=0\"; fi");
        }

        // 6. libicu & globalization readiness
        sb.AppendLine($"echo \"{IcuMarker}\"");
        sb.AppendLine("echo \"INVARIANT=${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT:-unset}\"");
        sb.AppendLine("echo \"LANG=${LANG:-unset}\"");
        sb.AppendLine("echo \"LC_ALL=${LC_ALL:-unset}\"");
        sb.AppendLine("icu_lib=$(ldconfig -p 2>/dev/null | grep -i libicu | head -n 3 | tr '\\n' ';')");
        sb.AppendLine("if [ -z \"$icu_lib\" ]; then icu_lib=$(find /usr/lib /lib -maxdepth 3 -name 'libicu*' 2>/dev/null | head -n 3 | tr '\\n' ';'); fi");
        sb.AppendLine("echo \"ICU_LIB=$icu_lib\"");
        if (checkDotnet)
        {
            sb.AppendLine("dotnet --list-sdks 2>&1");
            sb.AppendLine("dotnet nuget list source 2>&1");
        }

        // 7. Custom environment variable presence checks (never echo values)
        var customEnvNames = GetExpectedCustomEnvVarNames(scope);
        if (customEnvNames.Count > 0)
        {
            sb.AppendLine($"echo \"{CustomEnvMarker}\"");
            foreach (var varName in customEnvNames)
            {
                var setPayload = ShellQuoting.QuotePosix($"{CustomEnvLinePrefix}|{varName}|{CustomEnvSetToken}");
                var missingPayload = ShellQuoting.QuotePosix($"{CustomEnvLinePrefix}|{varName}|{CustomEnvMissingToken}");
                sb.AppendLine($"[ -n \"${{{varName}+x}}\" ] && echo {setPayload} || echo {missingPayload}");
            }
        }

        return sb.ToString().Replace("\r\n", "\n").Replace("\r", "\n");
    }

    private static string BuildWindowsBareHostScript(
        SandboxScopeDescriptor scope,
        IReadOnlyList<EnvironmentMountInfo> expectedMounts,
        ExecutionTier effectiveTier,
        EnvironmentDoctorContext context)
    {
        static string QuotePs(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

        var statements = new List<string>
        {
            $"Write-Output {QuotePs(IdentityMarker)}",
            "Write-Output ('UID=' + $env:USERNAME)",
            "Write-Output 'GID=windows'",
            "Write-Output ('USER=' + $env:USERNAME)",
            "Write-Output ('HOME=' + $env:USERPROFILE)",
            "$hw='0'; try { $tf=Join-Path $env:USERPROFILE ('.ncf-doc-' + [guid]::NewGuid().ToString('N')); [IO.File]::WriteAllText($tf,''); Remove-Item -Force $tf -ErrorAction SilentlyContinue; $hw='1' } catch {}; Write-Output ('HOME_WRITABLE=' + $hw)",
            $"Write-Output {QuotePs(TmpCachesMarker)}",
            "$tmp=$env:TEMP; if (-not $tmp) { $tmp=$env:TMP }; if (-not $tmp -or -not (Test-Path -LiteralPath $tmp)) { Write-Output 'DIR|/tmp|MISSING' } else { $tw='RO'; try { $tf=Join-Path $tmp ('.ncf-doc-' + [guid]::NewGuid().ToString('N')); [IO.File]::WriteAllText($tf,''); Remove-Item -Force $tf -ErrorAction SilentlyContinue; $tw='RW' } catch {}; Write-Output ('DIR|/tmp|' + $tw) }",
            $"Write-Output {QuotePs(MountsMarker)}"
        };

        if (effectiveTier == ExecutionTier.ContainerSandbox)
        {
            foreach (var mount in SelectMountsToProbe(scope, expectedMounts, effectiveTier, context, isWindows: true))
            {
                var probePath = !string.IsNullOrWhiteSpace(mount.HostPath) ? mount.HostPath : mount.ContainerPath;
                if (string.IsNullOrWhiteSpace(probePath))
                {
                    continue;
                }

                var expectedMode = mount.IsReadOnly ? "RO" : "RW";
                var quotedPath = QuotePs(probePath);
                var prefix = QuotePs($"MOUNT|{probePath}|{expectedMode}|");
                statements.Add(
                    $"if (-not (Test-Path -LiteralPath {quotedPath})) {{ Write-Output ({prefix} + 'MISSING') }} " +
                    $"else {{ $item=Get-Item -LiteralPath {quotedPath}; $ro=((-not $item.PSIsContainer) -and (($item.Attributes -band [IO.FileAttributes]::ReadOnly) -ne 0)); Write-Output ({prefix} + $(if ($ro) {{ 'RO' }} else {{ 'RW' }})) }}");
            }
        }
        else
        {
            statements.Add($"Write-Output {QuotePs($"{MountsSkippedKey}={effectiveTier}")}");
        }

        statements.Add($"Write-Output {QuotePs(GitMarker)}");
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            statements.Add("Write-Output 'GIT_SKIPPED=nightwatch'");
        }
        else
        {
            statements.Add(
                "$wt=(git rev-parse --is-inside-work-tree 2>$null); " +
                "if ($LASTEXITCODE -eq 0 -and $wt -eq 'true') { Write-Output 'GIT_WORKTREE=true'; $gd=(git rev-parse --git-dir 2>&1); Write-Output ('GIT_DIR=' + $gd); git status --short --branch 2>&1 } " +
                "else { Write-Output 'GIT_WORKTREE=false'; git status 2>&1 }");
        }

        statements.Add($"Write-Output {QuotePs(ToolsMarker)}");
        statements.Add("Write-Output ('DOTNET_ROLL_FORWARD=' + $(if ($env:DOTNET_ROLL_FORWARD) { $env:DOTNET_ROLL_FORWARD } else { 'unset' }))");
        var toolsArray = string.Join(',', AllProbedTools.Select(QuotePs));
        statements.Add(
            $"foreach ($c in @({toolsArray})) {{ $cmd=Get-Command $c -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source; Write-Output ('TOOL|' + $c + '|' + $cmd) }}");

        statements.Add($"Write-Output {QuotePs(IcuMarker)}");
        statements.Add("Write-Output ('INVARIANT=' + $(if ($env:DOTNET_SYSTEM_GLOBALIZATION_INVARIANT) { $env:DOTNET_SYSTEM_GLOBALIZATION_INVARIANT } else { 'unset' }))");
        statements.Add("Write-Output ('LANG=' + $(if ($env:LANG) { $env:LANG } else { 'unset' }))");
        statements.Add("Write-Output ('LC_ALL=' + $(if ($env:LC_ALL) { $env:LC_ALL } else { 'unset' }))");
        statements.Add($"Write-Output {QuotePs($"ICU_LIB={WindowsNativeIcuToken}")}");
        statements.Add("dotnet --list-sdks 2>&1; dotnet nuget list source 2>&1");
        var customEnvNames = GetExpectedCustomEnvVarNames(scope);
        if (customEnvNames.Count > 0)
        {
            statements.Add($"Write-Output {QuotePs(CustomEnvMarker)}");
            foreach (var varName in customEnvNames)
            {
                var quotedName = QuotePs(varName);
                statements.Add(
                    $"if ($null -ne [Environment]::GetEnvironmentVariable({quotedName})) {{ Write-Output {QuotePs($"{CustomEnvLinePrefix}|{varName}|{CustomEnvSetToken}")} }} " +
                    $"else {{ Write-Output {QuotePs($"{CustomEnvLinePrefix}|{varName}|{CustomEnvMissingToken}")} }}");
            }
        }

        statements.Add("exit 0");

        var scriptBody = string.Join("; ", statements);
        return $"powershell.exe -NoProfile -NonInteractive -Command \"{scriptBody}\"";
    }

    private static List<string> BuildToolsListForContext(EnvironmentDoctorContext context)
    {
        if (context.IsBaseOnlyScope)
        {
            return [.. BaseCoreTools];
        }

        var list = new List<string>(AllProbedTools);
        foreach (var runtimeTool in StackRuntimeTools)
        {
            if (context.Stacks.Count == 0)
            {
                list.Add(runtimeTool);
                continue;
            }

            var include = runtimeTool switch
            {
                "node" => context.HasStack(CodeStack.Node),
                "java" => context.HasStack(CodeStack.Jvm) || context.HasAndroidOrMaui,
                "rustc" or "cargo" => context.HasStack(CodeStack.Rust),
                "go" => context.HasStack(CodeStack.Go),
                "uv" => context.HasStack(CodeStack.Python),
                _ => false
            };

            if (include && !list.Contains(runtimeTool, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(runtimeTool);
            }
        }

        return list;
    }

    private static ExecutionTier MapExecutionTier(ExecutionMode mode) => mode switch
    {
        ExecutionMode.ContainerSandbox => ExecutionTier.ContainerSandbox,
        ExecutionMode.WslDirect => ExecutionTier.WslDirect,
        _ => ExecutionTier.BareHost
    };

    public static IReadOnlyList<EnvironmentDoctorCheckItem> ParseOutput(
        string output,
        string error,
        int exitCode,
        SandboxScopeDescriptor scope,
        ExecutionTier? runtimeTier = null) =>
        ParseOutput(output, error, exitCode, scope, runtimeTier, expectedMounts: null, context: null);

    public static IReadOnlyList<EnvironmentDoctorCheckItem> ParseOutput(
        string output,
        string error,
        int exitCode,
        SandboxScopeDescriptor scope,
        ExecutionTier? runtimeTier,
        IReadOnlyList<EnvironmentMountInfo>? expectedMounts,
        EnvironmentDoctorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var effectiveTier = runtimeTier ?? MapExecutionTier(scope.ExecutionMode);
        var sections = SplitSections(output ?? string.Empty);
        if (sections.Count == 0)
        {
            var diagnostic = string.IsNullOrWhiteSpace(error) ? output : $"{output}\n{error}".Trim();
            return
            [
                new EnvironmentDoctorCheckItem(
                    Category: "Execution",
                    Name: "Doctor Probe",
                    Status: DoctorCheckStatus.Failed,
                    Summary: $"Doctor diagnostic probe produced no structured output (exit code {exitCode}).",
                    DiagnosticOutput: string.IsNullOrWhiteSpace(diagnostic) ? null : diagnostic)
            ];
        }

        var identityKv = sections.TryGetValue(IdentityMarker, out var idLinesForFlags)
            ? ParseKeyValues(idLinesForFlags)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var isBaseOnly =
            context?.IsBaseOnlyScope == true ||
            scope.ScopeKind == SandboxScopeKind.SystemNightwatch ||
            identityKv.GetValueOrDefault(IsBaseImageKey) == "1";

        var workspaceExpectedRo =
            identityKv.TryGetValue(WorkspaceExpectedRoKey, out var expectedRoRaw)
                ? expectedRoRaw == "1"
                : (expectedMounts != null
                    ? ResolveExpectedWorkspaceReadOnly(scope, expectedMounts)
                    : scope.SecurityTier == SandboxSecurityTier.RestrictedReadOnly ||
                      scope.ScopeKind == SandboxScopeKind.SystemNightwatch);

        var results = new List<EnvironmentDoctorCheckItem>();

        if (sections.TryGetValue(IdentityMarker, out var identityLines))
        {
            results.Add(ParseIdentity(identityLines, scope, workspaceExpectedRo));
        }

        if (sections.TryGetValue(TmpCachesMarker, out var storageLines))
        {
            results.Add(ParseStorage(storageLines, scope.SecurityTier, effectiveTier));
        }

        if (sections.TryGetValue(MountsMarker, out var mountLines))
        {
            results.Add(ParseMounts(mountLines, effectiveTier));
        }

        if (sections.TryGetValue(GitMarker, out var gitLines))
        {
            results.Add(ParseGit(gitLines, scope));
        }

        if (sections.TryGetValue(ToolsMarker, out var toolLines))
        {
            results.Add(ParseTools(toolLines, isBaseOnly));
        }

        if (sections.TryGetValue(IcuMarker, out var icuLines))
        {
            results.Add(ParseIcu(icuLines, isBaseOnly));
        }

        if (sections.TryGetValue(CustomEnvMarker, out var customEnvLines))
        {
            results.Add(ParseCustomEnv(customEnvLines));
        }

        if (exitCode != 0)
        {
            results.Add(new EnvironmentDoctorCheckItem(
                Category: "Execution",
                Name: "Doctor Probe",
                Status: DoctorCheckStatus.Failed,
                Summary: $"Doctor diagnostic probe exited abnormally (exit code {exitCode}).",
                DiagnosticOutput: string.IsNullOrWhiteSpace(error) ? null : error.Trim()));
        }

        return results;
    }

    private static IReadOnlyList<EnvironmentMountInfo> SelectMountsToProbe(
        SandboxScopeDescriptor scope,
        IReadOnlyList<EnvironmentMountInfo> expectedMounts,
        ExecutionTier effectiveTier,
        EnvironmentDoctorContext context,
        bool isWindows)
    {
        if (effectiveTier != ExecutionTier.ContainerSandbox)
        {
            return Array.Empty<EnvironmentMountInfo>();
        }

        var useWsl = isWindows && scope.ExecutionMode != ExecutionMode.BareHost;

        var selected = expectedMounts
            .Where(m => m.ContainerPath.StartsWith(SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase) ||
                        m.ContainerPath.StartsWith(SandboxMountTable.NightwatchVirtualRoot, StringComparison.OrdinalIgnoreCase) ||
                        m.ContainerPath.StartsWith("/clone", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(m => m.ContainerPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (selected.Count == 0 && scope.MountTable.Entries.Count > 0)
        {
            var isRestricted = scope.SecurityTier == SandboxSecurityTier.RestrictedReadOnly;
            selected = scope.MountTable.Entries
                .Select(e => new EnvironmentMountInfo(
                    useWsl && !string.IsNullOrWhiteSpace(e.WslTargetDirectoryPath) ? e.WslTargetDirectoryPath : e.HostDirectoryPath,
                    e.VirtualMountPath,
                    e.IsReadOnly || (isRestricted && !e.AllowWriteInReadOnlyScope)))
                .DistinctBy(m => m.ContainerPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else if (selected.Count == 0)
        {
            selected = expectedMounts
                .DistinctBy(m => m.ContainerPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        void EnsureNamedVolumeProbe(string containerPath, bool isReadOnly)
        {
            if (selected.All(m => !string.Equals(m.ContainerPath, containerPath, StringComparison.OrdinalIgnoreCase)))
            {
                selected.Add(new EnvironmentMountInfo(containerPath, containerPath, isReadOnly));
            }
        }

        if (scope.ScopeKind != SandboxScopeKind.SystemNightwatch && !scope.IsTriageScope())
        {
            foreach (var refEntry in scope.MountTable.Entries
                .Where(e => SandboxMountTable.IsVirtualReferenceMountPath(e.VirtualMountPath))
                .OrderBy(e => e.VirtualMountPath, StringComparer.OrdinalIgnoreCase))
            {
                if (selected.All(m => !string.Equals(m.ContainerPath, refEntry.VirtualMountPath, StringComparison.OrdinalIgnoreCase)))
                {
                    selected.Add(new EnvironmentMountInfo(
                        useWsl && !string.IsNullOrWhiteSpace(refEntry.WslTargetDirectoryPath)
                            ? refEntry.WslTargetDirectoryPath
                            : refEntry.HostDirectoryPath,
                        refEntry.VirtualMountPath,
                        IsReadOnly: true));
                }
            }
        }

        if (context.IncludePlaywrightDeps)
        {
            EnsureNamedVolumeProbe(ContainerExecutorOptions.ContainerPlaywrightCachePath, isReadOnly: false);
        }

        if (context.HasAndroidOrMaui)
        {
            EnsureNamedVolumeProbe(ContainerExecutorOptions.ContainerAndroidSdkPath, isReadOnly: false);
        }

        if (context.IncludeAcpTools)
        {
            EnsureNamedVolumeProbe(ContainerExecutorOptions.HostAgyContainerBinaryPath, isReadOnly: true);
        }

        if (context.IncludeGeminiConfig)
        {
            EnsureNamedVolumeProbe(ContainerExecutorOptions.ContainerGeminiConfigPath, isReadOnly: false);
        }

        return selected;
    }

    private static Dictionary<string, List<string>> SplitSections(string output)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? currentMarker = null;

        foreach (var rawLine in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line is IdentityMarker or TmpCachesMarker or MountsMarker or GitMarker or ToolsMarker or IcuMarker or CustomEnvMarker)
            {
                currentMarker = line;
                if (!sections.ContainsKey(currentMarker))
                {
                    sections[currentMarker] = [];
                }
                continue;
            }

            if (currentMarker != null)
            {
                sections[currentMarker].Add(line);
            }
        }

        return sections;
    }

    private static EnvironmentDoctorCheckItem ParseIdentity(
        List<string> lines,
        SandboxScopeDescriptor scope,
        bool workspaceExpectedRo)
    {
        var kv = ParseKeyValues(lines);
        var uid = kv.GetValueOrDefault("UID", "unknown");
        var gid = kv.GetValueOrDefault("GID", "unknown");
        var user = kv.GetValueOrDefault("USER", "unknown");
        var home = kv.GetValueOrDefault("HOME", "unset");
        var homeWritable = kv.GetValueOrDefault(HomeWritableKey, "0") == "1";
        var runtimeFlavor = kv.GetValueOrDefault("RUNTIME_FLAVOR", string.Empty);
        var arch = kv.GetValueOrDefault("CONTAINER_ARCH", string.Empty);
        var isRootless = kv.GetValueOrDefault("ROOTLESS", "0") == "1";
        var isSelinux = kv.GetValueOrDefault("SELINUX", "0") == "1";
        var hasWorkspaceWritable = kv.TryGetValue(WorkspaceWritableKey, out var wsRaw);
        var workspaceWritable = wsRaw == "1";
        var wsPath = kv.TryGetValue(WorkspacePathKey, out var emittedWsPath) && !string.IsNullOrWhiteSpace(emittedWsPath)
            ? emittedWsPath
            : scope.DefaultWorkingDirectory;

        var hints = new List<string>();
        var workspaceDenied = hasWorkspaceWritable && !workspaceWritable && !workspaceExpectedRo;
        if (workspaceDenied)
        {
            if (isSelinux)
            {
                hints.Add("SELinux enforcing detected: ensure --security-opt label=disable or :z/:Z relabeling is active.");
            }
            if (isRootless)
            {
                hints.Add("Rootless runtime detected: verify UID/GID mapping or --userns=keep-id for Podman.");
            }
            if (hints.Count == 0)
            {
                hints.Add("Verify host directory ownership matches container uid:gid.");
            }
        }

        var status = (!homeWritable || workspaceDenied) ? DoctorCheckStatus.Failed : DoctorCheckStatus.Passed;
        var contextParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(runtimeFlavor)) contextParts.Add(runtimeFlavor);
        if (!string.IsNullOrWhiteSpace(arch)) contextParts.Add(arch);
        if (isRootless) contextParts.Add("rootless");
        if (isSelinux) contextParts.Add("SELinux");
        var contextSuffix = contextParts.Count > 0 ? $" [{string.Join(", ", contextParts)}]" : string.Empty;

        string summary;
        if (!homeWritable)
        {
            summary = $"uid={uid} gid={gid} ({user}), HOME={home} is not writable{contextSuffix}";
        }
        else if (workspaceDenied)
        {
            summary = $"uid={uid} gid={gid} ({user}), {wsPath} is not writable{contextSuffix}. {string.Join(' ', hints)}";
        }
        else
        {
            var wsNote = hasWorkspaceWritable
                ? (workspaceWritable
                    ? $", {wsPath} writable"
                    : $", {wsPath} read-only (expected for {scope.ScopeKind})")
                : string.Empty;
            summary = $"uid={uid} gid={gid} ({user}), HOME={home} (writable){wsNote}{contextSuffix}";
        }

        return new EnvironmentDoctorCheckItem(
            "Identity",
            "User, Runtime & HOME",
            status,
            summary,
            string.Join('\n', lines));
    }

    private static EnvironmentDoctorCheckItem ParseStorage(
        List<string> lines,
        SandboxSecurityTier securityTier,
        ExecutionTier effectiveTier)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var parts = line.Split('|');
            if (parts.Length >= 3 && parts[0] == "DIR")
            {
                entries[parts[1]] = parts[2];
            }
        }

        var tmpState = entries.GetValueOrDefault("/tmp", "MISSING");
        var warnings = new List<string>();
        var infoNotes = new List<string>();
        var failures = new List<string>();

        if (tmpState == "MISSING")
        {
            failures.Add("/tmp missing");
        }
        else if (tmpState == "RO")
        {
            if (securityTier == SandboxSecurityTier.RestrictedReadOnly)
            {
                warnings.Add("/tmp is read-only (RestrictedReadOnly)");
            }
            else
            {
                failures.Add("/tmp is read-only");
            }
        }

        if (effectiveTier == ExecutionTier.ContainerSandbox)
        {
            var kv = ParseKeyValues(lines);
            var cargoCacheExpected = !kv.TryGetValue("CARGO_CACHE_EXPECTED", out var cargoFlag) || cargoFlag != "0";

            void CheckCache(string path, string? fallbackPath = null, bool optionalWhenUnmounted = false)
            {
                if (!entries.TryGetValue(path, out var state))
                {
                    if (!optionalWhenUnmounted &&
                        path is ContainerExecutorOptions.ContainerNuGetCachePath or ContainerExecutorOptions.ContainerNpmCachePath)
                    {
                        warnings.Add($"{path}=MISSING");
                    }
                    return;
                }

                if (state == "RW")
                {
                    return;
                }

                if (optionalWhenUnmounted && state == "MISSING")
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(fallbackPath) &&
                    entries.TryGetValue(fallbackPath, out var fbState) &&
                    fbState == "RW")
                {
                    if (state == "RO")
                    {
                        infoNotes.Add($"{path}={state} (fallback {fallbackPath}=RW ready)");
                        return;
                    }

                    warnings.Add($"{path}={state} (fallback {fallbackPath}=RW ready)");
                    return;
                }

                warnings.Add($"{path}={state}");
            }

            CheckCache(ContainerExecutorOptions.ContainerNuGetCachePath);
            CheckCache(ContainerExecutorOptions.ContainerNpmCachePath, ContainerExecutorOptions.FallbackNpmCachePath);
            CheckCache(ContainerExecutorOptions.ContainerPnpmStorePath, ContainerExecutorOptions.FallbackPnpmStorePath);
            CheckCache(ContainerExecutorOptions.ContainerCargoCachePath, optionalWhenUnmounted: !cargoCacheExpected);
            CheckCache(ContainerExecutorOptions.ContainerPlaywrightCachePath, optionalWhenUnmounted: true);
        }

        var status = failures.Count > 0
            ? DoctorCheckStatus.Failed
            : (warnings.Count > 0 ? DoctorCheckStatus.Warning : DoctorCheckStatus.Passed);

        var summary = status switch
        {
            DoctorCheckStatus.Passed => effectiveTier == ExecutionTier.ContainerSandbox
                ? (infoNotes.Count > 0
                    ? $"/tmp and package caches are writable (fallback active: {string.Join(", ", infoNotes)})."
                    : "/tmp and package caches (/cache/nuget, /cache/npm, /cache/pnpm, /cache/cargo, /cache/ms-playwright) are writable.")
                : "Temporary storage is writable.",
            DoctorCheckStatus.Warning => infoNotes.Count > 0
                ? $"Storage warnings: {string.Join(", ", warnings)}; fallback active: {string.Join(", ", infoNotes)}."
                : $"Storage warnings: {string.Join(", ", warnings)}.",
            _ => $"Storage failures: {string.Join(", ", failures.Concat(warnings))}."
        };

        return new EnvironmentDoctorCheckItem(
            "Storage",
            "/tmp & Package Caches",
            status,
            summary,
            string.Join('\n', lines));
    }

    private static EnvironmentDoctorCheckItem ParseMounts(List<string> lines, ExecutionTier effectiveTier)
    {
        var kv = ParseKeyValues(lines);
        var mismatches = new List<string>();
        var checkedCount = 0;

        foreach (var line in lines)
        {
            var parts = line.Split('|');
            if (parts.Length < 4 || parts[0] != "MOUNT")
            {
                continue;
            }

            checkedCount++;
            var path = parts[1];
            var expected = parts[2];
            var actual = parts[3];

            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                mismatches.Add($"{path} (expected {expected}, actual {actual})");
            }
        }

        if (checkedCount == 0)
        {
            if (effectiveTier != ExecutionTier.ContainerSandbox || kv.ContainsKey(MountsSkippedKey))
            {
                return new EnvironmentDoctorCheckItem(
                    "Mounts",
                    "Virtual Mount Integrity",
                    DoctorCheckStatus.Passed,
                    "Container virtual mount checks skipped outside ContainerSandbox.",
                    string.Join('\n', lines));
            }

            return new EnvironmentDoctorCheckItem(
                "Mounts",
                "Virtual Mount Integrity",
                DoctorCheckStatus.Warning,
                "No virtual mounts were probed.",
                string.Join('\n', lines));
        }

        var status = mismatches.Count == 0 ? DoctorCheckStatus.Passed : DoctorCheckStatus.Failed;
        var summary = mismatches.Count == 0
            ? $"All {checkedCount} virtual mount(s) match expected :ro/:rw permissions."
            : $"Mount mismatch: {string.Join(", ", mismatches)}.";

        return new EnvironmentDoctorCheckItem(
            "Mounts",
            "Virtual Mount Integrity",
            status,
            summary,
            string.Join('\n', lines));
    }

    private static EnvironmentDoctorCheckItem ParseGit(List<string> lines, SandboxScopeDescriptor scope)
    {
        var kv = ParseKeyValues(lines);
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch ||
            kv.ContainsKey("GIT_SKIPPED"))
        {
            return new EnvironmentDoctorCheckItem(
                "Git",
                "Git & Worktree Status",
                DoctorCheckStatus.Passed,
                "Git worktree check skipped for System Nightwatch scope.",
                string.Join('\n', lines));
        }

        var isWorktree = string.Equals(kv.GetValueOrDefault("GIT_WORKTREE"), "true", StringComparison.OrdinalIgnoreCase);
        if (!isWorktree)
        {
            return new EnvironmentDoctorCheckItem(
                "Git",
                "Git & Worktree Status",
                DoctorCheckStatus.Failed,
                "Working directory is not a valid Git worktree.",
                string.Join('\n', lines));
        }

        var gitDir = kv.GetValueOrDefault("GIT_DIR", ".git");
        var branchLine = lines.FirstOrDefault(l => l.StartsWith("## ", StringComparison.Ordinal));
        var summary = string.IsNullOrWhiteSpace(branchLine)
            ? $"Valid Git worktree (git-dir: {gitDir})."
            : $"Valid Git worktree ({branchLine[3..].Trim()}, git-dir: {gitDir}).";

        return new EnvironmentDoctorCheckItem(
            "Git",
            "Git & Worktree Status",
            DoctorCheckStatus.Passed,
            summary,
            string.Join('\n', lines));
    }

    private static EnvironmentDoctorCheckItem ParseTools(List<string> lines, bool isBaseOnly)
    {
        var kv = ParseKeyValues(lines);
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var parts = line.Split('|');
            if (parts.Length >= 3 && parts[0] == "TOOL")
            {
                found[parts[1]] = parts[2].Trim();
            }
        }

        var requiredCoreTools = isBaseOnly ? BaseCoreTools : CoreTools;
        var missingCore = requiredCoreTools.Where(t => string.IsNullOrWhiteSpace(found.GetValueOrDefault(t))).ToList();
        var missingCompanion = isBaseOnly
            ? []
            : CompanionTools
                .Where(t => found.ContainsKey(t) && string.IsNullOrWhiteSpace(found[t]))
                .ToList();

        var androidCheckRequested = kv.GetValueOrDefault("ANDROID_CHECK") == "1";
        var androidWarnings = new List<string>();
        if (androidCheckRequested)
        {
            if (string.IsNullOrWhiteSpace(kv.GetValueOrDefault("JAVA_HOME")) || kv.GetValueOrDefault("JAVA_HOME") == "unset")
            {
                androidWarnings.Add("JAVA_HOME unset");
            }
            if (string.IsNullOrWhiteSpace(kv.GetValueOrDefault("ANDROID_HOME")) || kv.GetValueOrDefault("ANDROID_HOME") == "unset")
            {
                androidWarnings.Add("ANDROID_HOME unset");
            }
            foreach (var acmd in new[] { "sdkmanager", "adb" })
            {
                if (found.ContainsKey(acmd) && string.IsNullOrWhiteSpace(found[acmd]))
                {
                    androidWarnings.Add($"{acmd} missing");
                }
            }

            if (kv.TryGetValue("ANDROID_SDKMANAGER", out var sdkMgrOk) && sdkMgrOk == "0")
            {
                androidWarnings.Add("Android SDK cmdline-tools missing");
            }
            if (kv.TryGetValue("ANDROID_ADB", out var adbOk) && adbOk == "0")
            {
                androidWarnings.Add("Android SDK platform-tools/adb missing");
            }
            if (kv.TryGetValue("ANDROID_LICENSES", out var licensesOk) && licensesOk == "0")
            {
                androidWarnings.Add("Android SDK licenses missing");
            }
            if (kv.TryGetValue("ANDROID_PLATFORMS", out var platformsRaw) && string.IsNullOrWhiteSpace(platformsRaw))
            {
                androidWarnings.Add("Android SDK platforms/android-* missing");
            }

            var beginIdx = lines.FindIndex(l => string.Equals(l.Trim(), "WORKLOADS_BEGIN", StringComparison.Ordinal));
            var endIdx = lines.FindIndex(l => string.Equals(l.Trim(), "WORKLOADS_END", StringComparison.Ordinal));
            var workloadsText = beginIdx >= 0 && endIdx > beginIdx
                ? string.Join('\n', lines.Skip(beginIdx + 1).Take(endIdx - beginIdx - 1))
                : string.Empty;

            if (kv.TryGetValue("REQUESTED_WORKLOADS", out var reqWorkloadsRaw) &&
                !string.IsNullOrWhiteSpace(reqWorkloadsRaw))
            {
                foreach (var workload in reqWorkloadsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!workloadsText.Contains(workload, StringComparison.OrdinalIgnoreCase))
                    {
                        androidWarnings.Add($"workload '{workload}' missing");
                    }
                }
            }

            if (kv.GetValueOrDefault("MAUI_MULTI_TFM_PLAIN_NET") == "1" &&
                !workloadsText.Contains("maui-tizen", StringComparison.OrdinalIgnoreCase))
            {
                androidWarnings.Add("multi-targeted MAUI uses plain net* alongside net*-android without 'maui-tizen' workload (to resolve NETSDK1147 on Linux, add \"maui-tizen\" to container.dotnetWorkloads in .nightcodeforge/config.json)");
            }
        }

        var image = kv.GetValueOrDefault("IMAGE");
        var imageFreshness = kv.GetValueOrDefault("IMAGE_FRESHNESS");
        var isImageStale = string.Equals(imageFreshness, "Stale (>30d)", StringComparison.OrdinalIgnoreCase);
        var rollForward = kv.GetValueOrDefault("DOTNET_ROLL_FORWARD");
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(image))
        {
            metaParts.Add(!string.IsNullOrWhiteSpace(imageFreshness)
                ? $"image={image} [{imageFreshness}]"
                : $"image={image}");
        }
        if (!string.IsNullOrWhiteSpace(rollForward) && rollForward != "unset") metaParts.Add($"DOTNET_ROLL_FORWARD={rollForward}");
        var metaSuffix = metaParts.Count > 0 ? $" ({string.Join(", ", metaParts)})" : string.Empty;

        var hasWarnings = missingCompanion.Count > 0 || androidWarnings.Count > 0 || isImageStale;
        var status = missingCore.Count > 0
            ? DoctorCheckStatus.Failed
            : (hasWarnings ? DoctorCheckStatus.Warning : DoctorCheckStatus.Passed);

        var warningDetails = new List<string>();
        if (isImageStale)
        {
            warningDetails.Add("container image is stale (>30d)");
        }
        if (missingCompanion.Count > 0)
        {
            warningDetails.Add($"missing companion tool(s): {string.Join(", ", missingCompanion)}");
        }
        if (androidWarnings.Count > 0)
        {
            warningDetails.Add($"Android/MAUI: {string.Join(", ", androidWarnings)}");
        }

        var summary = status switch
        {
            DoctorCheckStatus.Passed => isBaseOnly
                ? $"All base container tools ({string.Join(", ", BaseCoreTools)}) are available on PATH{metaSuffix}."
                : $"All core SDKs and companion tools are available on PATH{metaSuffix}.",
            DoctorCheckStatus.Warning => $"Core tools available{metaSuffix}; {string.Join("; ", warningDetails)}.",
            _ => $"Missing core tool(s): {string.Join(", ", missingCore)}{metaSuffix}." +
                 (warningDetails.Count > 0 ? $" {string.Join("; ", warningDetails)}." : string.Empty)
        };

        return new EnvironmentDoctorCheckItem(
            "Toolchains",
            "SDKs & Companion Tools",
            status,
            summary,
            string.Join('\n', lines));
    }

    private static EnvironmentDoctorCheckItem ParseIcu(List<string> lines, bool isBaseOnly)
    {
        var kv = ParseKeyValues(lines);
        var invariant = kv.GetValueOrDefault("INVARIANT", "unset");
        var lang = kv.GetValueOrDefault("LANG", "unset");
        var icuLib = kv.GetValueOrDefault("ICU_LIB", string.Empty);

        var isInvariant = string.Equals(invariant, "1", StringComparison.Ordinal) ||
                          string.Equals(invariant, "true", StringComparison.OrdinalIgnoreCase);
        var hasIcuError = lines.Any(l =>
            l.Contains("Couldn't find a valid ICU package", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("globalization-invariant mode", StringComparison.OrdinalIgnoreCase));
        var hasDotnetInfo = lines.Any(l =>
            l.Contains(".NET SDK", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("Host:", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("RID:", StringComparison.OrdinalIgnoreCase) ||
            SdkVersionLineRegex().IsMatch(l));

        DoctorCheckStatus status;
        string summary;
        if (isInvariant || hasIcuError)
        {
            status = DoctorCheckStatus.Failed;
            summary = isInvariant
                ? $"DOTNET_SYSTEM_GLOBALIZATION_INVARIANT={invariant} disables ICU globalization."
                : "dotnet reported a missing ICU globalization package.";
        }
        else if (!isBaseOnly && !hasDotnetInfo)
        {
            status = DoctorCheckStatus.Failed;
            summary = "dotnet runtime/SDK probe failed or produced no installed SDK output.";
        }
        else if (!string.IsNullOrWhiteSpace(icuLib))
        {
            status = DoctorCheckStatus.Passed;
            summary = $"libicu detected ({icuLib.TrimEnd(';')}), LANG={lang}.";
        }
        else
        {
            status = DoctorCheckStatus.Warning;
            summary = isBaseOnly
                ? $"Base image globalization check completed (LANG={lang}), but libicu was not found via ldconfig/standard paths."
                : $"dotnet SDK probe succeeded (LANG={lang}), but libicu was not found via ldconfig/standard paths.";
        }

        return new EnvironmentDoctorCheckItem(
            "Globalization",
            isBaseOnly ? "ICU Readiness" : ".NET & ICU Readiness",
            status,
            summary,
            string.Join('\n', lines));
    }

    private static IReadOnlyList<string> GetExpectedCustomEnvVarNames(SandboxScopeDescriptor scope)
    {
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch ||
            scope.IsTriageScope() ||
            scope.CustomEnvironmentVariables.Count == 0)
        {
            return Array.Empty<string>();
        }

        return scope.CustomEnvironmentVariables
            .Select(e => e.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name) && ValidEnvVarNameRegex().IsMatch(name))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
    }

    private static EnvironmentDoctorCheckItem ParseCustomEnv(List<string> lines)
    {
        var setNames = new List<string>();
        var missingNames = new List<string>();

        foreach (var line in lines)
        {
            var parts = line.Split('|');
            if (parts.Length < 3 || parts[0] != CustomEnvLinePrefix)
            {
                continue;
            }

            var name = parts[1].Trim();
            var state = parts[2].Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (string.Equals(state, CustomEnvSetToken, StringComparison.OrdinalIgnoreCase))
            {
                setNames.Add(name);
            }
            else
            {
                missingNames.Add(name);
            }
        }

        var status = missingNames.Count == 0
            ? DoctorCheckStatus.Passed
            : DoctorCheckStatus.Failed;
        var summary = missingNames.Count == 0
            ? $"All {setNames.Count} custom environment variable(s) are defined (values hidden)."
            : $"Missing custom environment variable(s): {string.Join(", ", missingNames)} ({setNames.Count} set).";

        return new EnvironmentDoctorCheckItem(
            CustomEnvCategory,
            CustomEnvCheckName,
            status,
            summary,
            string.Join('\n', lines));
    }

    private static Dictionary<string, string> ParseKeyValues(IEnumerable<string> lines)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var idx = line.IndexOf('=');
            if (idx > 0)
            {
                dict[line[..idx].Trim()] = line[(idx + 1)..].Trim();
            }
        }
        return dict;
    }
}
