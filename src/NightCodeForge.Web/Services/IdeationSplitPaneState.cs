using System.Globalization;
using System.Text.Json;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Tracks desktop split-pane width, collapse/expand state, persistence payload serialization,
/// and smart auto-open behavior keyed by known proposal <see cref="IdeationProposalViewModel.ClientId"/> values.
/// </summary>
public sealed class IdeationSplitPaneState
{
    public const string StorageKey = "ncf.ideation.splitPane";
    public const string SaveJsFunction = "NightCodeForge.saveLocalStorageItem";
    public const string LoadJsFunction = "NightCodeForge.loadLocalStorageItem";

    public const double DefaultChatWidthPercent = 65.0;
    public const double MinChatWidthPercent = 40.0;
    public const double MaxChatWidthPercent = 80.0;

    private readonly HashSet<Guid> _knownProposalClientIds = [];
    private bool _hasPersistedPreference;

    private sealed record PersistedState(double ChatWidthPercent, bool IsCollapsed);

    public double ChatWidthPercent { get; private set; } = DefaultChatWidthPercent;

    public bool IsCollapsed { get; private set; } = true;

    public static double ClampWidthPercent(double percent)
    {
        if (double.IsNaN(percent) || double.IsInfinity(percent))
        {
            return DefaultChatWidthPercent;
        }

        return Math.Clamp(Math.Round(percent, 1), MinChatWidthPercent, MaxChatWidthPercent);
    }

    public void SetChatWidthPercent(double percent)
    {
        ChatWidthPercent = ClampWidthPercent(percent);
    }

    public void SetCollapsed(bool collapsed)
    {
        IsCollapsed = collapsed;
        _hasPersistedPreference = true;
    }

    public void ToggleCollapsed()
    {
        IsCollapsed = !IsCollapsed;
        _hasPersistedPreference = true;
    }

    public string FormatCssSplitValue() =>
        string.Create(CultureInfo.InvariantCulture, $"{ChatWidthPercent:0.#}%");

    /// <summary>
    /// Initializes known proposal IDs for a newly loaded workspace/session context
    /// and sets default collapsed state when no persisted preference exists.
    /// </summary>
    public void InitializeForProposals(IEnumerable<IdeationProposalViewModel> proposals)
    {
        ArgumentNullException.ThrowIfNull(proposals);

        _knownProposalClientIds.Clear();
        var hasPending = false;
        foreach (var proposal in proposals)
        {
            _knownProposalClientIds.Add(proposal.ClientId);
            if (!proposal.IsAdded)
            {
                hasPending = true;
            }
        }

        if (!_hasPersistedPreference)
        {
            IsCollapsed = !hasPending;
        }
    }

    /// <summary>
    /// Inspects the current proposal list and auto-opens the side pane if any unseen
    /// proposal <see cref="IdeationProposalViewModel.ClientId"/> appears.
    /// Subsequent calls with already-known IDs never override a manual collapse.
    /// </summary>
    public bool ObserveProposals(IEnumerable<IdeationProposalViewModel> proposals)
    {
        ArgumentNullException.ThrowIfNull(proposals);

        var discoveredNewProposal = false;
        var currentIds = new HashSet<Guid>();
        foreach (var proposal in proposals)
        {
            currentIds.Add(proposal.ClientId);
            if (_knownProposalClientIds.Add(proposal.ClientId))
            {
                discoveredNewProposal = true;
            }
        }

        _knownProposalClientIds.IntersectWith(currentIds);

        if (discoveredNewProposal)
        {
            IsCollapsed = false;
            return true;
        }

        return false;
    }

    public string ToStorageJson() =>
        JsonSerializer.Serialize(new PersistedState(ChatWidthPercent, IsCollapsed));

    /// <summary>
    /// Restores persisted split-pane state from JSON. Gracefully falls back to defaults
    /// when the payload is null, empty, or malformed.
    /// </summary>
    public void LoadFromStorageJson(string? json, int pendingProposalCount)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            ChatWidthPercent = DefaultChatWidthPercent;
            IsCollapsed = pendingProposalCount <= 0;
            _hasPersistedPreference = false;
            return;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<PersistedState>(json);
            if (parsed == null)
            {
                ChatWidthPercent = DefaultChatWidthPercent;
                IsCollapsed = pendingProposalCount <= 0;
                _hasPersistedPreference = false;
                return;
            }

            ChatWidthPercent = ClampWidthPercent(parsed.ChatWidthPercent);
            IsCollapsed = parsed.IsCollapsed;
            _hasPersistedPreference = true;
        }
        catch (JsonException)
        {
            ChatWidthPercent = DefaultChatWidthPercent;
            IsCollapsed = pendingProposalCount <= 0;
            _hasPersistedPreference = false;
        }
    }
}
