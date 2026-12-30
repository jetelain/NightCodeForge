namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when a sandbox environment variable, secret definition, reference mount, or binding violates domain invariants.
/// </summary>
public sealed class SandboxCustomizationValidationException : Exception
{
    public SandboxCustomizationValidationException(string message)
        : base(message)
    {
    }

    public SandboxCustomizationValidationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when a requested sandbox customization definition, binding, or referenced target workspace does not exist.
/// </summary>
public sealed class SandboxCustomizationNotFoundException : Exception
{
    public SandboxCustomizationNotFoundException(string message)
        : base(message)
    {
    }

    public SandboxCustomizationNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
