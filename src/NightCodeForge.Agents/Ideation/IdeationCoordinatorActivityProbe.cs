using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Agents.Ideation;

/// <summary>
/// Reports active streaming ideation turns from <see cref="IIdeationConversationCoordinator"/>.
/// </summary>
public sealed class IdeationCoordinatorActivityProbe : IIdeationActivityProbe
{
    private readonly IIdeationConversationCoordinator _coordinator;

    public IdeationCoordinatorActivityProbe(IIdeationConversationCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    public bool HasActiveTurn => _coordinator.HasActiveTurn;
}
