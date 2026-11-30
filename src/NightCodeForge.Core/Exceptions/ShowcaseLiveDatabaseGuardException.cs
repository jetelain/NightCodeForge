namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown at startup when showcase host mode resolves a database path pointing to a default live database.
/// </summary>
public class ShowcaseLiveDatabaseGuardException : InvalidOperationException
{
    public ShowcaseLiveDatabaseGuardException()
        : base("Showcase mode refused to start against a default live database path.")
    {
    }

    public ShowcaseLiveDatabaseGuardException(string message)
        : base(message)
    {
    }

    public ShowcaseLiveDatabaseGuardException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
