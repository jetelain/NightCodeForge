namespace NightCodeForge.Showcase.Cli.Exceptions;

/// <summary>
/// Domain exception raised when showcase CLI validation, snapshot curation, host startup, or Playwright capture fails.
/// </summary>
public sealed class ShowcaseCliException : Exception
{
    public ShowcaseCliException(string message) : base(message)
    {
    }

    public ShowcaseCliException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
