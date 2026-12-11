using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Execution result of a native Git CLI command.
/// </summary>
/// <param name="ExitCode">Process exit code (0 for success).</param>
/// <param name="StandardOutput">Captured standard output stream.</param>
/// <param name="StandardError">Captured standard error stream.</param>
/// <param name="Duration">Execution duration.</param>
public record GitCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration);

/// <summary>
/// Execution result of a native Git CLI command with unmodified raw standard output bytes.
/// </summary>
/// <param name="ExitCode">Process exit code (0 for success).</param>
/// <param name="StandardOutputBytes">Unmodified raw standard output bytes.</param>
/// <param name="StandardError">Captured standard error stream.</param>
/// <param name="Duration">Execution duration.</param>
public record GitRawCommandResult(
    int ExitCode,
    byte[] StandardOutputBytes,
    string StandardError,
    TimeSpan Duration);

/// <summary>
/// Exception thrown when a Git CLI command exits with a non-zero exit code.
/// </summary>
public class GitCommandException : Exception
{
    public string WorkingDirectory { get; }
    public string Arguments { get; }
    public IReadOnlyList<string> ArgumentsList { get; }
    public int ExitCode { get; }
    public string StandardOutput { get; }
    public string StandardError { get; }

    public GitCommandException(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        int exitCode,
        string standardOutput,
        string standardError)
        : base($"Git command 'git {string.Join(" ", GitCredentialRedactor.RedactArguments(argumentsList))}' failed with exit code {exitCode} in '{workingDirectory}'.\n{GitCredentialRedactor.Redact(standardError)}")
    {
        WorkingDirectory = workingDirectory;
        ArgumentsList = GitCredentialRedactor.RedactArguments(argumentsList);
        Arguments = string.Join(" ", ArgumentsList);
        ExitCode = exitCode;
        StandardOutput = GitCredentialRedactor.Redact(standardOutput);
        StandardError = GitCredentialRedactor.Redact(standardError);
    }

    public GitCommandException(
        string workingDirectory,
        string arguments,
        int exitCode,
        string standardOutput,
        string standardError)
        : this(workingDirectory, [GitCredentialRedactor.Redact(arguments)], exitCode, standardOutput, standardError)
    {
        Arguments = GitCredentialRedactor.Redact(arguments);
    }
}

/// <summary>
/// Native Git CLI command runner abstraction.
/// </summary>
public interface IGitCliRunner
{
    /// <summary>
    /// Executes a native Git CLI command asynchronously using an arguments list.
    /// </summary>
    /// <param name="workingDirectory">Repository working directory.</param>
    /// <param name="argumentsList">Git CLI arguments list (without leading 'git').</param>
    /// <param name="timeoutSeconds">Optional command timeout in seconds.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Execution result containing exit code, stdout, stderr, and duration.</returns>
    /// <exception cref="GitCommandException">Thrown if Git exits with a non-zero exit code.</exception>
    Task<GitCommandResult> ExecuteAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a native Git CLI command asynchronously with optional environment variables.
    /// </summary>
    Task<GitCommandResult> ExecuteAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, string>? environmentVariables,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, cancellationToken);

    /// <summary>
    /// Executes a native Git CLI command asynchronously with optional environment variables and target WSL distribution.
    /// </summary>
    Task<GitCommandResult> ExecuteAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? wslDistribution,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, environmentVariables, cancellationToken);

    /// <summary>
    /// Executes a native Git CLI command asynchronously and returns unmodified raw standard output bytes.
    /// </summary>
    /// <param name="workingDirectory">Repository working directory.</param>
    /// <param name="argumentsList">Git CLI arguments list (without leading 'git').</param>
    /// <param name="timeoutSeconds">Optional command timeout in seconds.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Execution result containing exit code, raw stdout bytes, stderr, and duration.</returns>
    /// <exception cref="GitCommandException">Thrown if Git exits with a non-zero exit code.</exception>
    Task<GitRawCommandResult> ExecuteRawAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a native Git CLI command asynchronously with optional environment variables,
    /// returning unmodified raw standard output bytes.
    /// </summary>
    Task<GitRawCommandResult> ExecuteRawAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, string>? environmentVariables,
        CancellationToken cancellationToken = default) =>
        ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, cancellationToken);

    /// <summary>
    /// Executes a native Git CLI command asynchronously with optional environment variables and target WSL distribution,
    /// returning unmodified raw standard output bytes.
    /// </summary>
    Task<GitRawCommandResult> ExecuteRawAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? wslDistribution,
        CancellationToken cancellationToken = default) =>
        ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, environmentVariables, cancellationToken);
}
