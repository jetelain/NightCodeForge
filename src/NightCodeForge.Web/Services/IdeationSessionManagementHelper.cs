using System.Globalization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure presentation and validation helper for Ideation model override selection,
/// session management actions, enriched session selector labels, and composer draft keying.
/// </summary>
public static class IdeationSessionManagementHelper
{
    public const string ModelOverrideInputId = "ideation-model-override-input";
    public const string ModelCatalogFilterIdPrefix = "ideation-model-override";
    public const string DefaultModelOptionValue = "";
    public const string DefaultModelOptionLabel = "Workspace profile default";
    public const string ManualModelPlaceholder = "Custom model ID (blank for workspace default)";
    public const string CatalogUnavailableHint = "Model catalog unavailable or empty. Enter a custom model ID or leave blank for workspace profile default.";

    public const int MaxSessionLabelTitleLength = 42;
    public const string DraftStorageKeyPrefix = "ncf.ideation.draft";
    public const string UnsavedSessionKeySegment = "new";

    public const string SaveDraftJsFunction = "NightCodeForge.saveSessionDraft";
    public const string LoadDraftJsFunction = "NightCodeForge.loadSessionDraft";
    public const string RemoveDraftJsFunction = "NightCodeForge.removeSessionDraft";

    /// <summary>
    /// Normalizes a raw model override value so empty or whitespace-only selections become <see langword="null"/>.
    /// </summary>
    public static string? NormalizeModelOverride(string? rawValue) =>
        string.IsNullOrWhiteSpace(rawValue) ? null : rawValue.Trim();

    /// <summary>
    /// Returns <see langword="true"/> when the model override control should render a free-text input
    /// instead of a catalog-backed dropdown.
    /// </summary>
    public static bool ShouldUseManualModelInput(
        IReadOnlyList<AvailableModelInfo>? catalogModels,
        bool catalogLoadFailed,
        bool userRequestedCustom) =>
        userRequestedCustom || catalogLoadFailed || catalogModels is null || catalogModels.Count == 0;

    /// <summary>
    /// Builds the placeholder text for the manual model override input.
    /// </summary>
    public static string BuildModelOverridePlaceholder(bool catalogLoadFailed, int catalogCount) =>
        catalogLoadFailed || catalogCount == 0
            ? DefaultModelOptionLabel
            : ManualModelPlaceholder;

    /// <summary>
    /// Validates and trims a proposed session title against <see cref="Conversation.MaxTitleLength"/>.
    /// </summary>
    public static bool TryValidateSessionTitle(
        string? rawTitle,
        out string normalizedTitle,
        out string? errorMessage)
    {
        try
        {
            normalizedTitle = Conversation.ValidateAndNormalizeTitle(rawTitle);
            errorMessage = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            normalizedTitle = string.Empty;
            var paramSuffix = string.IsNullOrEmpty(ex.ParamName)
                ? string.Empty
                : $" (Parameter '{ex.ParamName}')";
            errorMessage = ex.Message.EndsWith(paramSuffix, StringComparison.Ordinal) && paramSuffix.Length > 0
                ? ex.Message[..^paramSuffix.Length]
                : ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Formats a session option label with status icon, concise title, timestamp, and turn count.
    /// Example: <c>🟢 Auth refactor · Dec 19, 14:20 (6 turns)</c>.
    /// </summary>
    public static string FormatSessionOptionLabel(Conversation conversation, int turnCount)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var statusIcon = conversation.Status == StageExecutionStatus.Running ? "🟢" : "📁";
        var rawTitle = string.IsNullOrWhiteSpace(conversation.Title)
            ? $"Session #{conversation.Id}"
            : conversation.Title.Trim();
        var conciseTitle = rawTitle.Length > MaxSessionLabelTitleLength
            ? $"{rawTitle[..(MaxSessionLabelTitleLength - 1)].TrimEnd()}…"
            : rawTitle;
        var timestamp = conversation.StartedAt.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        var turnsLabel = FormatTurnCount(turnCount);

        return $"{statusIcon} {conciseTitle} · {timestamp} ({turnsLabel})";
    }

    /// <summary>
    /// Formats a conversation turn count label (<c>0 turns</c>, <c>1 turn</c>, <c>6 turns</c>).
    /// </summary>
    public static string FormatTurnCount(int turnCount)
    {
        var safeCount = Math.Max(0, turnCount);
        return safeCount == 1 ? "1 turn" : $"{safeCount} turns";
    }

    /// <summary>
    /// Returns <see langword="true"/> when deleting the session requires explicit user confirmation.
    /// </summary>
    public static bool RequiresDeleteConfirmation(int turnCount, int loadedMessageCount) =>
        turnCount > 0 || loadedMessageCount > 0;

    /// <summary>
    /// Builds the storage key used to persist unsent composer drafts per workspace and session.
    /// Uses <see cref="UnsavedSessionKeySegment"/> for unsaved sessions where <paramref name="conversationId"/> is <see langword="null"/>.
    /// </summary>
    public static string BuildDraftStorageKey(int workspaceId, int? conversationId)
    {
        var sessionSegment = conversationId.HasValue
            ? conversationId.Value.ToString(CultureInfo.InvariantCulture)
            : UnsavedSessionKeySegment;
        return $"{DraftStorageKeyPrefix}:{workspaceId.ToString(CultureInfo.InvariantCulture)}:{sessionSegment}";
    }
}
