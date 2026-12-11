namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when the host Git CLI is missing, unexecutable, or older than the minimum supported version.
/// </summary>
public sealed class GitPrerequisiteException : Exception
{
    public GitPrerequisiteException(string message)
        : base(message)
    {
    }

    public GitPrerequisiteException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
