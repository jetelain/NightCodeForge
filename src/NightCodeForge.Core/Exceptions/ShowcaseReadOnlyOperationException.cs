namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when a mutating or external side-effect operation is invoked while running in frozen showcase host mode.
/// </summary>
public class ShowcaseReadOnlyOperationException : InvalidOperationException
{
    public ShowcaseReadOnlyOperationException()
        : base("This operation is disabled in frozen showcase mode.")
    {
    }

    public ShowcaseReadOnlyOperationException(string message)
        : base(message)
    {
    }

    public ShowcaseReadOnlyOperationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
