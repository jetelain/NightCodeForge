using Microsoft.Extensions.Configuration;
using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Cli.Handoff;

public enum HandoffSubcommand
{
    Status = 0,
    Export = 1,
    Import = 2,
    Bindings = 3,
    Reclaim = 4
}

public sealed class HandoffOptions
{
    public HandoffSubcommand Subcommand { get; set; }
    public string? InstallDir { get; set; }

    // Export options
    public string? OutputPath { get; set; }
    public string? SendToPeer { get; set; }
    public HandoffDirtyTreePolicy DirtyPolicy { get; set; } = HandoffDirtyTreePolicy.IncludeAsPatch;
    public bool BackupOnly { get; set; }

    // Import options
    public string? BundlePath { get; set; }
    public bool FromTaildrop { get; set; }
    public bool AutoBind { get; set; }
    public string? DefaultRepoRoot { get; set; }
    public bool ForceOverwriteActive { get; set; }
    public bool Resume { get; set; }
    public bool Stage { get; set; }

    // Reclaim options
    public bool Force { get; set; }
}

public sealed record HandoffResolvedInstance(
    string InstallRoot,
    string DefaultConnectionString,
    string HangfireConnectionString,
    string ConfigDirectory,
    string LogsDirectory,
    string LifecycleStateFilePath,
    IConfiguration Configuration) : IDisposable
{
    public void Dispose()
    {
        if (Configuration is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
