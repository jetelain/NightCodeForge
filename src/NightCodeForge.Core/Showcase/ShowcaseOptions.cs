namespace NightCodeForge.Core.Showcase;

/// <summary>
/// Configuration options and well-known filenames for Frozen Showcase Host Mode.
/// </summary>
public sealed class ShowcaseOptions
{
    public const string SectionName = "Showcase";
    public const string DefaultMainDbFileName = "nightcodeforge.db";
    public const string DefaultHangfireDbFileName = "nightcodeforge_hangfire.db";
    public const string DefaultOverlayFileName = "showcase-overlay.json";
    public const string DefaultAttachmentsDirectoryName = "attachments";
    public const string DefaultLogsDirectoryName = "logs";
    public const string DefaultTempFolderName = "nightcodeforge-showcase";
    public const string WorkspaceAttachmentsSegment = "wks";

    public bool Enabled { get; set; }
    public string? Directory { get; set; }
    public string? OverlayPath { get; set; }
    public string? ConfigPath { get; set; }
}
