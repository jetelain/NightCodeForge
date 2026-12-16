using System.Runtime.CompilerServices;

namespace NightCodeForge.Benchmark.Cli.Hosting;

/// <summary>
/// Shared thread-safe in-memory settings update helper for standalone benchmark service stubs.
/// </summary>
internal static class InMemorySettingsStubHelper
{
    internal static Task UpdateAsync<T>(
        object gate,
        T incoming,
        Func<T, T> clone,
        Action<T> assign,
        Action<T>? onChanged,
        CancellationToken cancellationToken,
        [CallerArgumentExpression(nameof(incoming))] string? incomingParamName = null) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(incoming, incomingParamName);

        T snapshot;
        lock (gate)
        {
            var stored = clone(incoming);
            assign(stored);
            snapshot = clone(stored);
        }

        onChanged?.Invoke(snapshot);
        return Task.CompletedTask;
    }
}
