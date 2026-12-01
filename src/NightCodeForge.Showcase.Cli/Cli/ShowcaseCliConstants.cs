namespace NightCodeForge.Showcase.Cli.Cli;

/// <summary>
/// Shared CLI constants, command identifiers, flags, and default timeouts for <c>ncf-showcase</c>.
/// </summary>
public static class ShowcaseCliConstants
{
    public const string ToolName = "ncf-showcase";
    public const string ToolDisplayName = "NightCodeForge Showcase CLI";
    public const string DefaultVersion = "1.0.0";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsageError = 2;

    public const int MinPort = 1;
    public const int MaxPort = 65535;
    public const int MinShotTimeoutSeconds = 1;
    public const int MaxShotTimeoutSeconds = 3600;

    public const string CommandSnapshot = "snapshot";
    public const string CommandCapture = "capture";
    public const string CommandServe = "serve";
    public const string CommandRun = "run";
    public const string CommandHelp = "help";
    public const string CommandVersion = "version";

    public const string FlagHelp = "--help";
    public const string FlagHelpShort = "-h";
    public const string FlagVersion = "--version";
    public const string FlagVersionShort = "-v";

    // snapshot & run options
    public const string FlagSourceDb = "--source-db";
    public const string FlagRecipe = "--recipe";
    public const string FlagOutDir = "--out-dir";
    public const string FlagAttachmentsDir = "--attachments-dir";
    public const string FlagGatewayUrl = "--gateway-url";
    public const string FlagReferenceNow = "--reference-now";

    // capture, serve & run options
    public const string FlagBundle = "--bundle";
    public const string FlagShots = "--shots";
    public const string FlagOut = "--out";
    public const string FlagWebDll = "--web-dll";
    public const string FlagWebProject = "--web-project";
    public const string FlagPort = "--port";
    public const string FlagHeaded = "--headed";
    public const string FlagTimeout = "--timeout";
    public const string FlagKeepBundle = "--keep-bundle";

    // Default filenames & timing
    public const string DefaultRecipeFileName = "showcase-recipe.json";
    public const string DefaultShotsFileName = "showcase-shots.json";
    public const string DefaultCaptureReportFileName = "capture-report.json";
    public const int DefaultHostStartupTimeoutSeconds = 45;
    public const int DefaultShotTimeoutSeconds = 30;
    public const int DefaultStabilizeMs = 250;
    public const int DefaultReferenceNowBufferMinutes = 2;
    public const int DefaultMaxWorkspaces = 2;
    public const int DefaultMaxTasksPerWorkspace = 20;
    public const int DefaultGatewayProbeTimeoutSeconds = 5;
}
