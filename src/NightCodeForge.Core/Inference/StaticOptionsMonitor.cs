using Microsoft.Extensions.Options;

namespace NightCodeForge.Core.Inference;

/// <summary>
/// Read-only <see cref="IOptionsMonitor{TOptions}"/> adapter wrapping a fixed options instance
/// for legacy static helpers and standalone CLI utilities.
/// </summary>
public sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
{
    public StaticOptionsMonitor(T currentValue)
    {
        CurrentValue = currentValue ?? throw new ArgumentNullException(nameof(currentValue));
    }

    public T CurrentValue { get; }

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => NoOpDisposable.Instance;

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
