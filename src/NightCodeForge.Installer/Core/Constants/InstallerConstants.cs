namespace NightCodeForge.Installer.Core.Constants;

using System.Collections.Immutable;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Models;

/// <summary>
/// Centralized constants for installer repositories, paths, binary names, OS registration,
/// provisioning commands, and timeouts.
/// </summary>
public static class InstallerConstants
{
    public const string NightCodeForgeRepository = "jetelain/NightCodeForge";
    public const string OllamaRouterRepository = "jetelain/OllamaRouter";
    public const string GitHubLatestReleaseUrlFormat = "https://api.github.com/repos/{0}/releases/latest";
    public const string GitHubReleasesListUrlFormat = "https://api.github.com/repos/{0}/releases?per_page=20";
    // codecondenser:ignore-string
    public const string GitHubApiAcceptHeader = "application/vnd.github+json";
    public const string HttpUserAgent = "NightCodeForge-Installer/1.0";
    // codecondenser:ignore-string
    public const string InvalidApiKeyFormatErrorMessage =
        "Invalid API key format. API keys must not contain line breaks, whitespace, or unsupported HTTP header characters.";

    public const string ComponentNightCodeForgeWeb = "NightCodeForge-Web";
    public const string ComponentOllamaRouter = "OllamaRouter";
    public const string Sha256SumsFileName = "SHA256SUMS.txt";
    public const string VersionFileName = "VERSION";
    public const string UnknownVersionPlaceholder = "0.0.0-unknown";
    public const string BundleDirectoryName = "bundle";
    public const string BackupDirectoryPrefix = ".backup-";
    public const string PartFileExtension = ".part";
    public const string LauncherConfigFileName = "launcher.conf";
    public const string UninstallManifestFileName = "uninstall-manifest.json";
    public const string UserConfigFileName = "config.json";
    public const string InstallerSubDirectoryName = "installer";
    public const string HandoffStateFileName = "handoff-state.json";
    public const string MachineBindingsFileName = "machine-bindings.json";
    public const string HandoffStagingDirectoryName = ".handoff-staging";
    public const string ExportsDirectoryName = "exports";
    public const string HandoffWebPath = "/handoff";
    public const string HandoffImportWebPath = "/handoff?tab=import";
    public const string WebHealthApiPath = "/api/handoff/health";
    public const string WebShutdownApiPath = "/api/handoff/shutdown";
    public const int WebServerReadinessTimeoutSeconds = 30;
    public const int WebServerHealthRequestTimeoutSeconds = 2;
    public const int WebServerGracefulShutdownRequestTimeoutSeconds = 2;
    public const int WebServerGracefulShutdownWaitSeconds = 10;
    public const int WebServerGracefulShutdownPollIntervalMs = 150;
    public const int WebServerMinHealthRequestTimeoutMs = 50;
    public const int WebServerReadinessPollIntervalMs = 250;
    public const int WebServerProcessExitGraceMs = 2000;
    public const string SecuritySectionName = "Security";
    public const string AirGappedModeKey = "AirGappedMode";
    public const string EnvAirGapped = "NCF_AIR_GAPPED";
    public const string LoopbackHostName = "localhost";
    public const string LoopbackIpv4Address = "127.0.0.1";
    public const string LoopbackIpv6Address = "::1";
    public const string HandoffStateStandby = "Standby";
    public const string HandoffStateActive = "Active";
    public const string UiStatusHandoffStandby = "🧳 Standby";

    public const string DefaultOllamaRouterEndpoint = "http://localhost:11434";
    public const string OllamaRouterInfoApiPath = "/api/router/info";
    public const string OllamaRouterRecommendationsApiPath = "/api/router/recommendations";
    public const int OllamaRouterRecommendationsTimeoutSeconds = 10;
    public const string LlmProviderSectionName = "LlmProvider";
    public const string LlmProviderTypeKey = "ProviderType";
    public const string LlmEndpointKey = "Endpoint";
    public const string LlmArchitectModelIdKey = "ArchitectModelId";
    public const string LlmCoderModelIdKey = "CoderModelId";
    public const string LlmDefaultModelIdKey = "DefaultModelId";
    public const string LlmLegacyModelIdKey = "ModelId";
    public const string LlmContextWindowTokensKey = "ContextWindowTokens";
    public const string OllamaRouterProviderTypeName = "OllamaRouter";
    public const string OllamaProviderTypeName = "Ollama";
    public const string OpenAiCompatibleProviderTypeName = "OpenAiCompatible";
    public const string OllamaTagsApiPath = "/api/tags";
    public const string LlmOpenAiCompatibleSectionName = "OpenAiCompatible";
    public const string LlmOpenAiOrganizationIdKey = "OrganizationId";
    public const string LlmOpenAiAllowedModelsKey = "AllowedModels";
    public const string LlmOpenAiAllowedModelIdKey = "ModelId";
    public const string LlmOpenAiDisplayNameKey = "DisplayName";
    public const string LlmOpenAiDefaultDiscoveredContextTokensKey = "DefaultDiscoveredContextTokens";
    public const string LlmLegacyApiKeyPropertyName = "ApiKey";
    public const int MinimumOllamaRouterContextWindowTokens = 32768;
    public const int DefaultOpenAiContextWindowTokens = 131072;
    public const int OpenAiDiscoveryTimeoutSeconds = 15;
    public const string KeyringPackageName = "NightCodeForge";
    public const string KeyringOpenAiCompatibleServiceName = "OpenAiCompatibleApiKey";
    public const string EnvOpenAiApiKey = "OPENAI_API_KEY";
    public const string DefaultOpenAiEndpoint = "https://api.openai.com/v1";

    public const string RoleBasic = "basic";
    public const string RoleAgenticChat = "agentic_chat";
    public const string RoleSoftwareArchitect = "software_architect";
    public const string RoleSeniorDeveloper = "senior_developer";
    public const string RoleJuniorDeveloper = "junior_developer";

    public const string OllamaRouterSetupCommand = "setup";
    public const string OllamaRouterStartCommand = "start";
    public const string OllamaRouterStopCommand = "stop";
    public const string OllamaRouterWizardFlag = "--wizard";
    public const string OllamaRouterWaitFlag = "--wait";
    public const string OllamaRouterProtocolOpenUri = "ollamarouter://open";
    public const string OllamaRouterProtocolWizardUri = "ollamarouter://wizard";
    public const string OllamaRouterProtocolScheme = "ollamarouter";

    public const string ConfigDirectoryName = "config";
    public const string DataDirectoryName = "data";
    public const string LogsDirectoryName = "logs";
    public const string BinDirectoryName = "bin";
    public const string SkillsDirectoryName = "skills";
    public const string StateDirectoryName = "state";
    public const string WorkspacesDirectoryName = "wks";

    public const string KeyUrls = "Urls";
    public const string KeyConnectionStrings = "ConnectionStrings";
    public const string KeyDefaultConnection = "DefaultConnection";
    public const string KeyHangfireConnection = "HangfireConnection";
    public const string KeyLogging = "Logging";
    public const string KeyLogLevel = "LogLevel";
    public const string KeyLogsDirectory = "LogsDirectory";
    public const string KeyOllamaRouter = "OllamaRouter";
    public const string KeyStateDirectory = "StateDirectory";
    public const string LogLevelDefaultKey = "Default";
    public const string LogLevelDefaultValue = "Warning";
    public const string LogLevelAppValue = "Information";

    public const string WebExeWindows = "NightCodeForge.Web.exe";
    public const string WebExeUnix = "NightCodeForge.Web";
    public const string WebDll = "NightCodeForge.Web.dll";
    public const string LauncherShortWindows = "ncf-web.exe";
    public const string LauncherShortUnix = "ncf-web";
    public const string LauncherLongWindows = "nightcodeforge-web.exe";
    public const string LauncherLongUnix = "nightcodeforge-web";
    public const string InstallerExeWindows = "NightCodeForge.Installer.exe";
    public const string InstallerExeUnix = "nightcodeforge-installer";

    public const string OllamaRouterServerWindows = "ollamarouter-server.exe";
    public const string OllamaRouterServerUnix = "ollamarouter-server";
    public const string OllamaRouterCliWindows = "ollamarouter.exe";
    public const string OllamaRouterCliUnix = "ollamarouter";
    public const string OllamaRouterAppWindows = "ollamarouter-app.exe";
    public const string OllamaRouterAppUnix = "ollamarouter-app";

    public const string AppSettingsFileName = "appsettings.json";
    public const string AppSettingsProductionFileName = "appsettings.Production.json";
    public const string DefaultWebUrls = "http://localhost:5270";
    public const string MainDatabaseFileName = "nightcodeforge.db";
    public const string HangfireDatabaseFileName = "nightcodeforge_hangfire.db";

    public const string EnvNightCodeForgeHome = "NIGHTCODEFORGE_HOME";
    public const string EnvOllamaRouterHome = "OLLAMAROUTER_HOME";

    public const string PathBlockLabelNightCodeForge = "NightCodeForge";
    public const string PathBlockLabelOllamaRouter = "OllamaRouter";

    public const string WslExecutable = "wsl.exe";
    public const string DotNetExecutable = "dotnet";
    public const string CmdExecutable = "cmd.exe";
    public const string PowerShellExecutable = "powershell.exe";
    public const string WingetExecutable = "winget";
    public const string GitExecutable = "git";
    public const string RipgrepExecutable = "rg";
    public const string BrewRipgrepPackage = "ripgrep";
    public const string BashExecutable = "bash";
    public const string ShExecutable = "sh";
    public const string SudoExecutable = "sudo";
    public const string PkexecExecutable = "pkexec";
    public const string BrewExecutable = "brew";
    public const string DockerExecutable = "docker";
    public const string PodmanExecutable = "podman";
    public const string ColimaExecutable = "colima";
    public const string OrbExecutable = "orb";
    public const string OpenExecutable = "open";
    public const string XdgOpenExecutable = "xdg-open";
    public const string XdgMimeExecutable = "xdg-mime";
    public const string RunAsVerb = "runas";
    public const string ExeExtension = ".exe";
    public const string CmdExtension = ".cmd";
    public const string BatExtension = ".bat";

    public const string EnvPathWindows = "Path";
    public const string EnvPathUnix = "PATH";
    public const string EnvPathExtWindows = "PATHEXT";
    public const string EnvUsernameWindows = "USERNAME";
    public const string EnvProgramFilesWindows = "ProgramFiles";
    public const string EnvProgramFilesX86Windows = "ProgramFiles(x86)";
    public const string EnvUserUnix = "USER";
    public const string RootUserUnix = "root";
    public const string NobodyUserUnix = "nobody";
    public const string EnvDisplayUnix = "DISPLAY";
    public const string EnvWaylandDisplayUnix = "WAYLAND_DISPLAY";

    public const string DotNetCliUiLanguageEnvVar = "DOTNET_CLI_UI_LANGUAGE";
    public const string DotNetCliUiLanguageEnglish = "en";
    public const string WslUtf8EnvVar = "WSL_UTF8";
    public const string WslEnvVar = "WSLENV";
    public const string DotNetToolsDirectoryName = "tools";
    public const string DotNetHomeDirectoryName = ".dotnet";
    public const string NuGetDirectoryName = ".nuget";
    public const string NuGetPackagesDirectoryName = "packages";
    public const string NuGetPackageIdHeaderPrefix = "Package Id";

    public const string UnixNightCodeForgeDirName = ".nightcodeforge";
    public const string UnixOllamaRouterDirName = ".ollamarouter";
    public const string DownloadCacheDirectoryName = "ncf-installer-downloads";
    public const string WebStageTempPrefix = "ncf-web-stage-";
    public const string OllamaRouterStageTempPrefix = "ncf-or-stage-";

    public const string WindowsEnvironmentRegistrySubKey = "Environment";
    public const string WindowsUninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NightCodeForge";
    public const string WindowsUninstallInstallLocationValueName = "InstallLocation";
    public const string WindowsOllamaRouterProtocolSubKey = @"Software\Classes\ollamarouter";
    public const string ApplicationDisplayName = "NightCodeForge";
    public const string PublisherName = "Pmad";
    public const string MacOsBundleIdentifier = "io.github.jetelain.nightcodeforge";
    public const string OllamaRouterProtocolDisplayName = "URL:OllamaRouter Protocol";
    public const string OllamaRouterDesktopEntryFileName = "ollamarouter.desktop";
    public const string OllamaRouterMimeType = "x-scheme-handler/ollamarouter";
    public const string NightCodeForgeDesktopEntryFileName = "nightcodeforge.desktop";
    public const string NightCodeForgeInstallerDesktopEntryFileName = "nightcodeforge-installer.desktop";
    public const string MacOsAppBundleName = "NightCodeForge.app";
    public const string WindowsShortcutFileName = "NightCodeForge.lnk";

    public const string UnixPathBlockStartPrefix = "# >>> NightCodeForge Installer PATH (";
    public const string UnixPathBlockEndPrefix = "# <<< NightCodeForge Installer PATH (";
    public const string UnixPathBlockSuffix = ") >>>";
    public const string UnixPathBlockEndSuffix = ") <<<";

    public const string DefaultWslDistro = "Ubuntu";
    public const string DefaultWslUserName = "ncf";
    public const string FallbackWslUserName = "ncfuser";
    public const string WslRestartRequiredMarker = "NCF_WSL_RESTART_REQUIRED=1";
    public const string WslRestartNotRequiredMarker = "NCF_WSL_RESTART_REQUIRED=0";
    public const int WslDockerReadinessTimeoutSeconds = 30;
    public const int WslDockerReadinessPollIntervalMs = 1000;
    public const string ExecutionEnvironmentSectionName = "ExecutionEnvironment";
    public const string DefaultWslDistributionKey = "DefaultWslDistribution";
    public const string DockerDesktopWslDistro = "docker-desktop";
    public const string DockerDesktopDataWslDistro = "docker-desktop-data";
    public const string DockerDesktopWslShimPathPrefix = "/mnt/wsl/docker-desktop";
    public static readonly Version MinimumRequiredGitVersion = new(2, 38, 0);
    public const int MinimumDotNetSdkMajorVersion = 10;
    public const string DotNet10PlusGrepPattern = "^[[:space:]]*[1-9][0-9]+\\.[0-9]+";
    public const string DotNet10Channel = "10.0";
    public const string WingetDotNet10PackageId = "Microsoft.DotNet.SDK.10";
    public const string WingetGitPackageId = "Git.Git";
    public const string GitForWindowsDownloadUrl = "https://git-scm.com/download/win";
    public const string DotNetInstallScriptUrl = "https://dot.net/v1/dotnet-install.ps1";
    public const string DotNetInstallUnixScriptUrl = "https://dot.net/v1/dotnet-install.sh";
    public const string DefaultUbuntuFallbackVersion = "24.04";
    public const string MicrosoftPackagesConfigDebUrlFormat =
        "https://packages.microsoft.com/config/{0}/{1}/packages-microsoft-prod.deb";

    public const int ExitCodeSuccess = 0;
    public const int ExitCodeError = 1;
    public const int ExitCodeTimeout = -1;
    public const int ExitCodeRebootRequired = 3010;

    public const int DefaultWebPort = 5270;
    public const int DoctorProbeTimeoutSeconds = 5;
    public const string SqliteFileHeaderMagic = "SQLite format 3\0";
    public const int SqliteHeaderBufferBytes = 4096;
    public const long BytesPerKilobyte = 1024L;
    public const int HttpStatusSuccessMin = 200;
    public const int HttpStatusSuccessMaxExclusive = 400;
    public const int WizardStepCount = 5;

    public const string DoctorCheckHostToolchain = "Host Toolchain (Git & .NET 10 SDK)";
    public const string DoctorCheckWsl2 = "WSL2 Subsystem";
    public const string DoctorCheckDocker = "Docker Daemon";
    public const string DoctorCheckOllamaRouter = "OllamaRouter Endpoint";
    public const string DoctorCheckOllama = "Ollama Endpoint";
    public const string DoctorCheckOpenAiCompatible = "OpenAI-Compatible Endpoint";
    public const string DoctorCheckWebPortFormat = "NightCodeForge Web (Port {0})";
    public const string DoctorCheckCompanionTools = "Companion Global Tools";
    public const string DoctorCheckDatabase = "Database Health";

    public const string UiStatusWebRunningFormat = "Running on port {0}";
    public const string UiStatusWebStopped = "Stopped";

    public static string FormatDoctorWebPortCheckName(int port) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, DoctorCheckWebPortFormat, port);

    public static string FormatUiStatusWebRunning(int port) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, UiStatusWebRunningFormat, port);

    public static int ExtractPortOrDefault(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url) &&
            Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
            uri.Port > 0)
        {
            return uri.Port;
        }

        return DefaultWebPort;
    }

    public const int OllamaRouterStopTimeoutSeconds = 30;
    public const int LauncherStopDelayMs = 300;
    public const int WebStopDelayMs = 500;
    public const int ProcessStopTimeoutSeconds = 5;
    public const int ProcessPostExitDrainTimeoutMs = 2000;
    public const int DeleteRetryAttempts = 6;
    public const int DeleteRetryDelayMs = 250;
    public const int ConfigFileMoveRetryAttempts = 5;
    public const int ConfigFileMoveRetryDelayMs = 100;
    public const int RouterPostWizardSyncAttempts = 3;
    public const int RouterPostWizardSyncDelayMs = 1000;
    public const int DeferredCleanupWaitTimeoutSeconds = 300;
    public const int DeferredCleanupRetryAttempts = 20;
    public const int DeferredCleanupRetryDelayMs = 250;
    public const int XdgMimeTimeoutMs = 5000;
    public const int DefaultHttpTimeoutSeconds = 300;
    public const int DownloadBufferSizeBytes = 81920;
    public const double DownloadProgressReportThresholdPercent = 2.0;
    public const int Sha256HexLength = 64;
    public const double DownloadMaxProgressPercent = 38.0;

    public const string RuntimeWinX64 = "win-x64";
    public const string RuntimeWinArm64 = "win-arm64";
    public const string RuntimeLinuxX64 = "linux-x64";
    public const string RuntimeLinuxArm64 = "linux-arm64";
    public const string RuntimeOsxX64 = "osx-x64";
    public const string RuntimeOsxArm64 = "osx-arm64";

    public const string ZipExtension = ".zip";
    public const string TarGzExtension = ".tar.gz";
    public const string OciTarExtension = ".tar";
    public const string NupkgExtension = ".nupkg";
    public const string ManagedBaseImageTarPrefix = "ncf-agent-base-v7-";
    public const string ManagedStackImageTarPrefix = "ncf-agent-";
    public const string ManagedStackImageTarVersionMarker = "-v7-";

    public const string AlreadyInstalledMarker = "is already installed";
    public const string NotInstalledMarker = "is not installed";
    public const string NotFoundMarker = "not found";
    public const string CannotFindFileMarker = "cannot find the file";
    public const string NoSuchFileMarker = "no such file or directory";
    public const string WslDistroNotFoundMarker = "no distribution with the supplied name";
    public const string WslNoDistrosMarker = "no installed distributions";
    public const string WslDistroNotFoundErrorCode = "WSL_E_DISTRO_NOT_FOUND";
    public const string DotNetCommandNotFoundMarker = "dotnet: command not found";
    public const string DotNetNotFoundMarker = "dotnet: not found";
    public const string CommandNotFoundMarker = "command not found";
    public const string ExecvpeDotNetFailedMarker = "execvpe dotnet failed";

    public static readonly IReadOnlyList<string> NightCodeForgeLauncherProcesses =
        ImmutableArray.Create("ncf-web", "nightcodeforge-web");

    public static readonly IReadOnlyList<string> NightCodeForgeWebProcesses =
        ImmutableArray.Create("NightCodeForge.Web");

    public static readonly IReadOnlyList<string> OllamaRouterProcesses =
        ImmutableArray.Create("ollamarouter-server", "OllamaRouter", "ollamarouter-app");

    public static readonly IReadOnlyList<string> NightCodeForgePreservedInstallItems =
        ImmutableArray.Create(
            ConfigDirectoryName,
            DataDirectoryName,
            LogsDirectoryName,
            WorkspacesDirectoryName,
            LauncherConfigFileName,
            InstallerSubDirectoryName,
            HandoffStagingDirectoryName,
            ExportsDirectoryName);

    public static readonly IReadOnlyList<string> NightCodeForgeKeepDataItems =
        ImmutableArray.Create(
            ConfigDirectoryName,
            DataDirectoryName,
            LogsDirectoryName,
            WorkspacesDirectoryName,
            LauncherConfigFileName,
            HandoffStagingDirectoryName,
            ExportsDirectoryName);

    public static readonly IReadOnlyList<string> OllamaRouterPreservedItems =
        ImmutableArray.Create(
            ConfigDirectoryName,
            StateDirectoryName,
            LogsDirectoryName);

    public static readonly IReadOnlyList<string> NightCodeForgeUnixExecutables =
        ImmutableArray.Create(
            WebExeUnix,
            LauncherShortUnix,
            LauncherLongUnix,
            InstallerExeUnix);

    public static readonly IReadOnlyList<string> OllamaRouterUnixExecutables =
        ImmutableArray.Create(
            OllamaRouterServerUnix,
            OllamaRouterCliUnix,
            OllamaRouterAppUnix);

    public static readonly IReadOnlyList<string> InstallerNativeLibraryFileNames =
        ImmutableArray.Create(
            "av_libglesv2.dll",
            "libHarfBuzzSharp.dll",
            "libSkiaSharp.dll",
            "skeychain.dll",
            "libHarfBuzzSharp.so",
            "libSkiaSharp.so",
            "libskeychain.so",
            "libAvaloniaNative.dylib",
            "libHarfBuzzSharp.dylib",
            "libSkiaSharp.dylib",
            "libskeychain.dylib");
}

/// <summary>
/// Canonical step keys and display titles used across Step 2 host/subsystem provisioning.
/// </summary>
public static class ProvisioningStepNames
{
    public const string Wsl2 = "WSL2";
    public const string Wsl2Distro = "WSL2 Distro";
    public const string HostDotNet = "Host .NET 10+ SDK";
    public const string SubsystemToolchain = "Subsystem Toolchain";
    public const string DockerEngine = "Docker Engine";
    public const string Git = "Git";
    public const string Ripgrep = "ripgrep";
    public const string DockerRuntime = "Docker Runtime";
}

/// <summary>
/// Canonical checklist item keys used across Step 3 software and companion tool deployment.
/// </summary>
public static class DeploymentComponentKeys
{
    public const string NightCodeForgeWeb = "component:nightcodeforge-web";
    public const string OllamaRouter = "component:ollamarouter";
    public const string CompanionToolPrefix = "tool:";

    public static string ForCompanionTool(string packageId) => CompanionToolPrefix + packageId;
}

/// <summary>
/// Built-in OpenAI-compatible provider presets surfaced during Step 4 AI setup.
/// </summary>
public static class OpenAiProviderPresetCatalog
{
    public static readonly OpenAiProviderPreset OpenAi = new(
        "openai",
        "OpenAI",
        InstallerConstants.DefaultOpenAiEndpoint,
        RequiresApiKey: true,
        SupportsOrganizationId: true,
        "Official OpenAI API (GPT-4o, o3, o4-mini).");

    public static readonly OpenAiProviderPreset OpenRouter = new(
        "openrouter",
        "OpenRouter",
        // codecondenser:ignore-string
        "https://openrouter.ai/api/v1",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "Unified gateway across Claude, Gemini, DeepSeek, Qwen, and OpenAI models.");

    public static readonly OpenAiProviderPreset DeepSeek = new(
        "deepseek",
        "DeepSeek",
        "https://api.deepseek.com/v1",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "DeepSeek API (deepseek-chat, deepseek-reasoner).");

    public static readonly OpenAiProviderPreset Mistral = new(
        "mistral",
        "Mistral AI",
        "https://api.mistral.ai/v1",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "Mistral La Plateforme API (Codestral, Devstral, Mistral Large).");

    public static readonly OpenAiProviderPreset Gemini = new(
        "gemini",
        "Google Gemini (OpenAI API)",
        "https://generativelanguage.googleapis.com/v1beta/openai",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "Google Gemini OpenAI-compatible REST endpoint.");

    public static readonly OpenAiProviderPreset Groq = new(
        "groq",
        "Groq",
        "https://api.groq.com/openai/v1",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "Ultra-low-latency Groq LPU inference endpoint.");

    public static readonly OpenAiProviderPreset XAi = new(
        "xai",
        "xAI (Grok)",
        "https://api.x.ai/v1",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "xAI Grok OpenAI-compatible API.");

    public static readonly OpenAiProviderPreset Together = new(
        "together",
        "Together AI",
        "https://api.together.xyz/v1",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "Together AI hosted open-weight models.");

    public static readonly OpenAiProviderPreset Fireworks = new(
        "fireworks",
        "Fireworks AI",
        "https://api.fireworks.ai/inference/v1",
        RequiresApiKey: true,
        SupportsOrganizationId: false,
        "Fireworks AI high-throughput serverless inference.");

    public static readonly OpenAiProviderPreset LmStudio = new(
        "lmstudio",
        "LM Studio (Local)",
        "http://localhost:1234/v1",
        RequiresApiKey: false,
        SupportsOrganizationId: false,
        "Local LM Studio OpenAI-compatible server.");

    public static readonly OpenAiProviderPreset Vllm = new(
        "vllm",
        "vLLM (Local)",
        "http://localhost:8000/v1",
        RequiresApiKey: false,
        SupportsOrganizationId: false,
        "Local or LAN vLLM OpenAI-compatible server.");

    public static readonly OpenAiProviderPreset CustomPreset = new(
        "custom",
        "Custom OpenAI-Compatible Endpoint",
        string.Empty,
        RequiresApiKey: false,
        SupportsOrganizationId: true,
        "Any custom OpenAI-compatible /v1 completions server (LiteLLM, Azure, self-hosted).");

    public static readonly IReadOnlyList<OpenAiProviderPreset> All = ImmutableArray.Create(
        OpenAi,
        OpenRouter,
        DeepSeek,
        Mistral,
        Gemini,
        Groq,
        XAi,
        Together,
        Fireworks,
        LmStudio,
        Vllm,
        CustomPreset);

    public static OpenAiProviderPreset FindByEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return CustomPreset;
        }

        var hasNormalizedInput = InstallerEndpointNormalizer.TryNormalizeEndpoint(endpoint, out var normalizedInput);
        var fallbackInput = endpoint.Trim().TrimEnd('/');

        foreach (var preset in All)
        {
            if (string.IsNullOrWhiteSpace(preset.DefaultEndpoint))
            {
                continue;
            }

            if (hasNormalizedInput &&
                InstallerEndpointNormalizer.TryNormalizeEndpoint(preset.DefaultEndpoint, out var normalizedPreset) &&
                string.Equals(normalizedPreset, normalizedInput, StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }

            if (string.Equals(preset.DefaultEndpoint.TrimEnd('/'), fallbackInput, StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }

        return CustomPreset;
    }
}

/// <summary>
/// Semantic status colors shared by Avalonia value converters.
/// </summary>
public static class InstallerThemeColors
{
    public const string SuccessHex = "#10B981";
    public const string WarningHex = "#F59E0B";
    public const string DangerHex = "#EF4444";
    public const string PrimaryHex = "#6366F1";
    public const string MutedHex = "#94A3B8";
}

/// <summary>
/// Named step indices for the 5-step OOBE Setup Wizard.
/// </summary>
public enum WizardStep
{
    Welcome = 0,
    Provisioning = 1,
    Software = 2,
    AiFleet = 3,
    Ready = 4
}

/// <summary>
/// Canonical catalog of companion .NET global tools pre-installed by the NightCodeForge installer.
/// </summary>
public static class CompanionToolCatalog
{
    public const string CommandNcf = "ncf";
    public const string PackageNcf = "NightCodeForge.Cli";

    public const string CommandNightCodeAssay = "nightcodeassay";
    public const string PackageNightCodeAssay = "NightCodeForge.Assay";

    public const string CommandCSharpNav = "csnav";
    public const string PackageCSharpNav = "Pmad.CSharpNav";

    public const string CommandMarkdownFetch = "mdfetch";
    public const string PackageMarkdownFetch = "Pmad.MarkdownFetch";

    public const string CommandCodeCondenser = "codecondenser";
    public const string PackageCodeCondenser = "Pmad.CodeCondenser";

    public static readonly IReadOnlyList<CompanionNuGetToolSpec> All =
    [
        new CompanionNuGetToolSpec(
            CommandNcf,
            PackageNcf,
            InstallOnHost: true,
            InstallInWsl: true,
            Description: "Deterministic repository preparation, onboarding (ncf init), and readiness audit (ncf audit)."),
        new CompanionNuGetToolSpec(
            CommandNightCodeAssay,
            PackageNightCodeAssay,
            InstallOnHost: true,
            InstallInWsl: false,
            Description: "Zero-VRAM Avalonia exploratory testing companion desktop app."),
        new CompanionNuGetToolSpec(
            CommandCSharpNav,
            PackageCSharpNav,
            InstallOnHost: true,
            InstallInWsl: true,
            Description: "C# symbol navigation and BCL/NuGet assembly decompiler for agents."),
        new CompanionNuGetToolSpec(
            CommandMarkdownFetch,
            PackageMarkdownFetch,
            InstallOnHost: true,
            InstallInWsl: true,
            Description: "Web documentation to LLM-ready Markdown converter for agents."),
        new CompanionNuGetToolSpec(
            CommandCodeCondenser,
            PackageCodeCondenser,
            InstallOnHost: true,
            InstallInWsl: true,
            Description: "C# structural clone detection and comment condensation CLI for agents.")
    ];
}
