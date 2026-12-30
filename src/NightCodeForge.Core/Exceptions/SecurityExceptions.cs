namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Exception thrown when SARIF 2.1.0 output is missing, unreadable, or malformed.
/// </summary>
public class SarifParseException : Exception
{
    public SarifParseException(string message) : base(message)
    {
    }

    public SarifParseException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Exception thrown when a required security scanning CLI tool is unavailable and skipping is disallowed.
/// </summary>
public class SecurityToolUnavailableException : Exception
{
    public string ToolCommand { get; }

    public SecurityToolUnavailableException(string message, string toolCommand) : base(message)
    {
        ToolCommand = toolCommand;
    }

    public SecurityToolUnavailableException(string message, string toolCommand, Exception innerException)
        : base(message, innerException)
    {
        ToolCommand = toolCommand;
    }
}

/// <summary>
/// Exception thrown when executing a security scanner fails or times out unexpectedly.
/// </summary>
public class SecurityScanExecutionException : Exception
{
    public int? ExitCode { get; }

    public SecurityScanExecutionException(string message, int? exitCode = null) : base(message)
    {
        ExitCode = exitCode;
    }

    public SecurityScanExecutionException(string message, int? exitCode, Exception innerException)
        : base(message, innerException)
    {
        ExitCode = exitCode;
    }
}

/// <summary>
/// Exception thrown when executing the DiffGuard security guardrail CLI fails, times out, or is misconfigured.
/// </summary>
public class SecurityGuardrailExecutionException : SecurityScanExecutionException
{
    public SecurityGuardrailExecutionException(string message, int? exitCode = null)
        : base(message, exitCode)
    {
    }

    public SecurityGuardrailExecutionException(string message, int? exitCode, Exception innerException)
        : base(message, exitCode, innerException)
    {
    }
}

/// <summary>
/// Exception thrown when security configuration values (e.g., severity thresholds or timeouts) are invalid.
/// </summary>
public class SecurityConfigurationException : Exception
{
    public SecurityConfigurationException(string message) : base(message)
    {
    }

    public SecurityConfigurationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Exception thrown when <c>mdfetch</c> safety configuration values or persisted JSON are invalid.
/// </summary>
public class MarkdownFetchSafetyConfigurationException : SecurityConfigurationException
{
    public MarkdownFetchSafetyConfigurationException(string message) : base(message)
    {
    }

    public MarkdownFetchSafetyConfigurationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Exception thrown when container egress proxy configuration values, domain patterns, or persisted JSON are invalid.
/// </summary>
public class ContainerEgressConfigurationException : SecurityConfigurationException
{
    public ContainerEgressConfigurationException(string message) : base(message)
    {
    }

    public ContainerEgressConfigurationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Exception thrown when managing an Envoy egress proxy sidecar container or its <c>iptables</c> rules fails.
/// </summary>
public class EnvoySidecarException : Exception
{
    public EnvoySidecarException(string message) : base(message)
    {
    }

    public EnvoySidecarException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
