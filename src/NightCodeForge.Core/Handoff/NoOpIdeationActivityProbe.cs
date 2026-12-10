namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Default no-op ideation activity probe for contexts without an active ideation coordinator.
/// </summary>
public sealed class NoOpIdeationActivityProbe : IIdeationActivityProbe
{
    public static NoOpIdeationActivityProbe Instance { get; } = new();

    private NoOpIdeationActivityProbe()
    {
    }

    public bool HasActiveTurn => false;
}
