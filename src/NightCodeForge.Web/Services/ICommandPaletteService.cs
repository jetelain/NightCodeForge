namespace NightCodeForge.Web.Services;

/// <summary>
/// Builds and executes global Command Palette entries across navigation, workspaces, tasks, and actions.
/// </summary>
public interface ICommandPaletteService
{
    /// <summary>
    /// Builds the full catalog of currently available Command Palette items for the active circuit context.
    /// </summary>
    Task<IReadOnlyList<CommandPaletteItem>> BuildItemsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the chosen Command Palette item, guarding against disabled actions and invalid standby resumes.
    /// </summary>
    Task<CommandPaletteExecutionResult> ExecuteAsync(
        CommandPaletteItem item,
        string currentUri,
        Action<string> navigate,
        CancellationToken cancellationToken = default);
}
