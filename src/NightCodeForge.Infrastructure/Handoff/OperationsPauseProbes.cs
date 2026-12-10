using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Reads live pause status from <see cref="IOperationsControlService"/> in hosted web processes.
/// </summary>
public sealed class OperationsControlPauseProbe : IOperationsPauseProbe
{
    private readonly IOperationsControlService _operationsControlService;

    public OperationsControlPauseProbe(IOperationsControlService operationsControlService)
    {
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
    }

    public Task<bool> IsPausedAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_operationsControlService.IsPaused);
}

/// <summary>
/// Reads persisted <c>Operations.IsPaused</c> directly from SQLite for offline CLI contexts.
/// </summary>
public sealed class DatabaseOperationsPauseProbe : IOperationsPauseProbe
{
    private readonly IOperationsStateStore _operationsStateStore;

    public DatabaseOperationsPauseProbe(IOperationsStateStore operationsStateStore)
    {
        _operationsStateStore = operationsStateStore ?? throw new ArgumentNullException(nameof(operationsStateStore));
    }

    public Task<bool> IsPausedAsync(CancellationToken cancellationToken = default) =>
        _operationsStateStore.GetIsPausedAsync(cancellationToken);
}
