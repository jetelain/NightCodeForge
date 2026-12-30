using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Transparent decorator around IProcessRunner capturing CLI start, real-time output preview,
/// execution duration, exit codes, and failure states across all process invocations in the system.
/// </summary>
public class TelemetryProcessRunner : IProcessRunner
{
    private const int MaxRawPreviewBytes = 4096;
    private const int MaxTelemetryPreviewLength = 2_000;
    private const int MaxBufferedOutputChars = 10_000;

    private static readonly HashSet<string> SecretEnvironmentKeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        SecurityConstants.DiffGuardApiKeyEnvironmentVariable,
        "OPENAI_API_KEY",
        "ANTHROPIC_API_KEY",
        "GEMINI_API_KEY",
        "GOOGLE_API_KEY",
        "AZURE_OPENAI_API_KEY",
        "GITHUB_TOKEN",
        "GH_TOKEN"
    };

    private static readonly string[] SecretEnvironmentKeySuffixes =
    [
        "_API_KEY",
        "_TOKEN",
        "_SECRET",
        "_PASSWORD"
    ];

    private readonly IProcessRunner _innerRunner;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly ISecretRedactor _secretRedactor;
    private readonly ILogger<TelemetryProcessRunner> _logger;

    internal IProcessRunner InnerRunner => _innerRunner;

    public TelemetryProcessRunner(
        IProcessRunner innerRunner,
        IOperationsTelemetryService telemetryService,
        ISecretRedactor secretRedactor,
        ILogger<TelemetryProcessRunner> logger)
    {
        _innerRunner = innerRunner ?? throw new ArgumentNullException(nameof(innerRunner));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ProcessExecutionResult Run(ProcessStartSpec spec)
    {
        using var scope = BeginTelemetryScope(spec);
        try
        {
            var result = _innerRunner.Run(spec);
            scope.RecordCompleted(result);
            return result;
        }
        catch (Exception ex)
        {
            scope.RecordFailed(ex, isAsync: false);
            throw;
        }
    }

    public async Task<ProcessExecutionResult> RunAsync(ProcessStartSpec spec, CancellationToken cancellationToken = default)
    {
        using var scope = BeginTelemetryScope(spec);
        try
        {
            var result = await _innerRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
            scope.RecordCompleted(result);
            return result;
        }
        catch (Exception ex)
        {
            scope.RecordFailed(ex, isAsync: true);
            throw;
        }
    }

    private TelemetryRunScope BeginTelemetryScope(ProcessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var commandId = Guid.NewGuid().ToString("N");
        var envSecrets = ExtractSecretValues(spec.EnvironmentVariables);
        var cmdLine = RedactTelemetryOutput(FormatCommandLine(spec), envSecrets);
        var workingDir = ResolveWorkingDirectory(spec);
        var startTime = DateTime.UtcNow;

        var runningRecord = new ShellCommandRecord(
            CommandId: commandId,
            CommandLine: cmdLine,
            WorkingDirectory: workingDir,
            StartTime: startTime,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null);

        _telemetryService.RecordShellCommandStarted(runningRecord);
        return new TelemetryRunScope(this, spec, runningRecord, commandId, cmdLine, envSecrets);
    }

    private sealed class TelemetryRunScope : IDisposable
    {
        private readonly TelemetryProcessRunner _owner;
        private readonly ProcessStartSpec _spec;
        private readonly ShellCommandRecord _runningRecord;
        private readonly string _commandId;
        private readonly string _cmdLine;
        private readonly IReadOnlyList<string> _envSecrets;
        private readonly Stopwatch _stopwatch;
        private readonly Action<string>? _originalStdOut;
        private readonly Action<string>? _originalStdErr;
        private readonly StringBuilder _outBuilder = new();
        private readonly StringBuilder _errBuilder = new();

        public TelemetryRunScope(
            TelemetryProcessRunner owner,
            ProcessStartSpec spec,
            ShellCommandRecord runningRecord,
            string commandId,
            string cmdLine,
            IReadOnlyList<string> envSecrets)
        {
            _owner = owner;
            _spec = spec;
            _runningRecord = runningRecord;
            _commandId = commandId;
            _cmdLine = cmdLine;
            _envSecrets = envSecrets;
            _stopwatch = Stopwatch.StartNew();
            _originalStdOut = spec.OnStandardOutput;
            _originalStdErr = spec.OnStandardError;

            spec.OnStandardOutput = line =>
            {
                var redactedLine = _owner.RedactTelemetryOutput(line, _envSecrets);
                if (_outBuilder.Length < MaxBufferedOutputChars)
                {
                    _outBuilder.AppendLine(redactedLine);
                }
                _owner._telemetryService.UpdateShellCommandOutput(_commandId, redactedLine + "\n", false);
                _originalStdOut?.Invoke(line);
            };

            spec.OnStandardError = line =>
            {
                var redactedLine = _owner.RedactTelemetryOutput(line, _envSecrets);
                if (_errBuilder.Length < MaxBufferedOutputChars)
                {
                    _errBuilder.AppendLine(redactedLine);
                }
                _owner._telemetryService.UpdateShellCommandOutput(_commandId, redactedLine + "\n", true);
                _originalStdErr?.Invoke(line);
            };
        }

        public void RecordCompleted(ProcessExecutionResult result)
        {
            _stopwatch.Stop();

            var outPreview = !string.IsNullOrEmpty(result.StandardOutput)
                ? Truncate(_owner.RedactTelemetryOutput(result.StandardOutput, _envSecrets), MaxTelemetryPreviewLength)
                : Truncate(_outBuilder.ToString(), MaxTelemetryPreviewLength);

            var errPreview = !string.IsNullOrEmpty(result.StandardError)
                ? Truncate(_owner.RedactTelemetryOutput(result.StandardError, _envSecrets), MaxTelemetryPreviewLength)
                : Truncate(_errBuilder.ToString(), MaxTelemetryPreviewLength);

            var completedRecord = _runningRecord with
            {
                DurationMs = _stopwatch.Elapsed.TotalMilliseconds,
                ExitCode = result.ExitCode,
                OutputPreview = outPreview,
                ErrorPreview = errPreview,
                Status = result.ExitCode == 0 ? ShellCommandStatus.Completed : ShellCommandStatus.Failed
            };

            _owner._telemetryService.RecordShellCommandCompleted(completedRecord);
        }

        public void RecordFailed(Exception ex, bool isAsync)
        {
            _stopwatch.Stop();
            var redactedError = _owner.RedactTelemetryOutput(ex.Message, _envSecrets);
            var failedRecord = _runningRecord with
            {
                DurationMs = _stopwatch.Elapsed.TotalMilliseconds,
                ExitCode = -1,
                ErrorPreview = redactedError,
                Status = ShellCommandStatus.Failed
            };

            _owner._telemetryService.RecordShellCommandCompleted(failedRecord);
            if (isAsync)
            {
                _owner._logger.LogDebug(
                    "Intercepted failure running async shell command {CommandId}: {Cmd} ({Error})",
                    _commandId,
                    _cmdLine,
                    redactedError);
            }
            else
            {
                _owner._logger.LogDebug(
                    "Intercepted failure running shell command {CommandId}: {Cmd} ({Error})",
                    _commandId,
                    _cmdLine,
                    redactedError);
            }
        }

        public void Dispose()
        {
            _spec.OnStandardOutput = _originalStdOut;
            _spec.OnStandardError = _originalStdErr;
        }
    }

    public async Task<ProcessRawExecutionResult> RunRawAsync(ProcessStartSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var commandId = Guid.NewGuid().ToString("N");
        var envSecrets = ExtractSecretValues(spec.EnvironmentVariables);
        var cmdLine = RedactTelemetryOutput(FormatCommandLine(spec), envSecrets);
        var workingDir = ResolveWorkingDirectory(spec);
        var startTime = DateTime.UtcNow;

        var runningRecord = new ShellCommandRecord(
            CommandId: commandId,
            CommandLine: cmdLine,
            WorkingDirectory: workingDir,
            StartTime: startTime,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null);

        _telemetryService.RecordShellCommandStarted(runningRecord);
        var sw = Stopwatch.StartNew();

        try
        {
            var result = await _innerRunner.RunRawAsync(spec, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            var outPreview = RedactTelemetryOutput(FormatRawOutputPreview(result.StandardOutputBytes), envSecrets);
            var errPreview = !string.IsNullOrEmpty(result.StandardError)
                ? Truncate(RedactTelemetryOutput(result.StandardError, envSecrets), MaxTelemetryPreviewLength)
                : string.Empty;

            var completedRecord = runningRecord with
            {
                DurationMs = sw.Elapsed.TotalMilliseconds,
                ExitCode = result.ExitCode,
                OutputPreview = outPreview,
                ErrorPreview = errPreview,
                Status = result.ExitCode == 0 ? ShellCommandStatus.Completed : ShellCommandStatus.Failed
            };

            _telemetryService.RecordShellCommandCompleted(completedRecord);
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var redactedError = RedactTelemetryOutput(ex.Message, envSecrets);
            var failedRecord = runningRecord with
            {
                DurationMs = sw.Elapsed.TotalMilliseconds,
                ExitCode = -1,
                ErrorPreview = redactedError,
                Status = ShellCommandStatus.Failed
            };

            _telemetryService.RecordShellCommandCompleted(failedRecord);
            _logger.LogDebug("Intercepted failure running raw async shell command {CommandId}: {Cmd} ({Error})", commandId, cmdLine, redactedError);
            throw;
        }
    }

    private static string FormatRawOutputPreview(byte[] standardOutputBytes)
    {
        if (standardOutputBytes.Length == 0)
        {
            return string.Empty;
        }

        if (BinaryContentDetector.IsBinary(standardOutputBytes, BinaryContentDetector.DefaultRawByteSampleSize) ||
            !BinaryContentDetector.TryDecodeTextPreview(standardOutputBytes, MaxRawPreviewBytes, out var decoded, out _))
        {
            return $"[binary output: {standardOutputBytes.Length} bytes]";
        }

        return Truncate(GitCredentialRedactor.Redact(decoded), MaxTelemetryPreviewLength);
    }

    public async IAsyncEnumerable<ProcessStreamChunk> RunStreamingAsync(
        ProcessStartSpec spec,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);

        if (IsPersistentSidecarLogTail(spec))
        {
            await foreach (var chunk in _innerRunner.RunStreamingAsync(spec, cancellationToken).WithCancellation(cancellationToken))
            {
                yield return chunk;
            }
            yield break;
        }

        var commandId = Guid.NewGuid().ToString("N");
        var envSecrets = ExtractSecretValues(spec.EnvironmentVariables);
        var cmdLine = RedactTelemetryOutput(FormatCommandLine(spec), envSecrets);
        var workingDir = ResolveWorkingDirectory(spec);
        var startTime = DateTime.UtcNow;

        var runningRecord = new ShellCommandRecord(
            CommandId: commandId,
            CommandLine: cmdLine,
            WorkingDirectory: workingDir,
            StartTime: startTime,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null);

        _telemetryService.RecordShellCommandStarted(runningRecord);
        var sw = Stopwatch.StartNew();

        var outBuilder = new StringBuilder();
        var errBuilder = new StringBuilder();
        int? finalExitCode = null;
        bool completionRecorded = false;
        bool naturalCompletion = false;

        IAsyncEnumerator<ProcessStreamChunk>? enumerator = null;
        try
        {
            enumerator = _innerRunner.RunStreamingAsync(spec, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var failedRecord = runningRecord with
            {
                DurationMs = sw.Elapsed.TotalMilliseconds,
                ExitCode = -1,
                ErrorPreview = RedactTelemetryOutput(ex.Message, envSecrets),
                Status = ShellCommandStatus.Failed
            };
            _telemetryService.RecordShellCommandCompleted(failedRecord);
            throw;
        }

        try
        {
            while (true)
            {
                ProcessStreamChunk chunk;
                try
                {
                    if (!await enumerator.MoveNextAsync())
                    {
                        break;
                    }
                    chunk = enumerator.Current;
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    var failedRecord = runningRecord with
                    {
                        DurationMs = sw.Elapsed.TotalMilliseconds,
                        ExitCode = finalExitCode ?? -1,
                        OutputPreview = Truncate(outBuilder.ToString(), 2_000),
                        ErrorPreview = RedactTelemetryOutput(ex.Message, envSecrets),
                        Status = ShellCommandStatus.Failed
                    };
                    completionRecorded = true;
                    _telemetryService.RecordShellCommandCompleted(failedRecord);
                    throw;
                }

                if (chunk.Kind == ProcessStreamKind.StandardOutput)
                {
                    var redactedText = RedactTelemetryOutput(chunk.Text, envSecrets);
                    if (outBuilder.Length < 10_000)
                    {
                        outBuilder.Append(redactedText);
                    }
                    _telemetryService.UpdateShellCommandOutput(commandId, redactedText, false);
                }
                else if (chunk.Kind == ProcessStreamKind.StandardError)
                {
                    var redactedText = RedactTelemetryOutput(chunk.Text, envSecrets);
                    if (errBuilder.Length < 10_000)
                    {
                        errBuilder.Append(redactedText);
                    }
                    _telemetryService.UpdateShellCommandOutput(commandId, redactedText, true);
                }
                else if (chunk.Kind == ProcessStreamKind.Exit)
                {
                    finalExitCode = chunk.ExitCode;
                }

                yield return chunk;
            }

            naturalCompletion = true;
        }
        finally
        {
            if (enumerator != null)
            {
                await enumerator.DisposeAsync();
            }

            if (!completionRecorded)
            {
                sw.Stop();
                var exitCode = finalExitCode ?? (naturalCompletion ? 0 : -1);
                var status = exitCode == 0 ? ShellCommandStatus.Completed : ShellCommandStatus.Failed;

                var completedRecord = runningRecord with
                {
                    DurationMs = sw.Elapsed.TotalMilliseconds,
                    ExitCode = exitCode,
                    OutputPreview = Truncate(outBuilder.ToString(), 2_000),
                    ErrorPreview = Truncate(errBuilder.ToString(), 2_000),
                    Status = status
                };

                _telemetryService.RecordShellCommandCompleted(completedRecord);
            }
        }
    }

    public IProcessStreamSession StartSession(ProcessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        if (IsPersistentInteractiveShellSession(spec))
        {
            // Suppress persistent interactive wrapper sessions (e.g. container REPL bash sessions)
            // from telemetry to keep the Active Operations console transparent to real developer commands.
            return _innerRunner.StartSession(spec);
        }

        var commandId = Guid.NewGuid().ToString("N");
        var envSecrets = ExtractSecretValues(spec.EnvironmentVariables);
        var cmdLine = RedactTelemetryOutput(FormatCommandLine(spec), envSecrets);
        var workingDir = ResolveWorkingDirectory(spec);
        var startTime = DateTime.UtcNow;

        var runningRecord = new ShellCommandRecord(
            CommandId: commandId,
            CommandLine: cmdLine,
            WorkingDirectory: workingDir,
            StartTime: startTime,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null);

        _telemetryService.RecordShellCommandStarted(runningRecord);
        var sw = Stopwatch.StartNew();

        var innerSession = _innerRunner.StartSession(spec);
        return new TelemetryProcessStreamSession(innerSession, runningRecord, _telemetryService, _secretRedactor, _logger, sw, envSecrets);
    }

    private static bool IsPersistentInteractiveShellSession(ProcessStartSpec spec)
    {
        if (spec.ArgumentList != null)
        {
            var args = spec.ArgumentList.ToList();
            bool hasBash = args.Any(a => string.Equals(a, "bash", StringComparison.OrdinalIgnoreCase) || a.EndsWith("/bash", StringComparison.OrdinalIgnoreCase));
            bool hasNoProfile = args.Any(a => string.Equals(a, "--noprofile", StringComparison.OrdinalIgnoreCase));
            bool hasNoRc = args.Any(a => string.Equals(a, "--norc", StringComparison.OrdinalIgnoreCase));
            if (hasBash && hasNoProfile && hasNoRc)
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(spec.Arguments))
        {
            var tokens = spec.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool hasBash = tokens.Any(a => string.Equals(a, "bash", StringComparison.OrdinalIgnoreCase) || a.EndsWith("/bash", StringComparison.OrdinalIgnoreCase));
            bool hasNoProfile = tokens.Any(a => string.Equals(a, "--noprofile", StringComparison.OrdinalIgnoreCase));
            bool hasNoRc = tokens.Any(a => string.Equals(a, "--norc", StringComparison.OrdinalIgnoreCase));
            if (hasBash && hasNoProfile && hasNoRc)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPersistentSidecarLogTail(ProcessStartSpec spec)
    {
        var executable = GetExecutableBaseName(spec.FileName);
        if (string.IsNullOrEmpty(executable))
        {
            return false;
        }

        List<string> tokens;
        if (spec.ArgumentList != null)
        {
            tokens = spec.ArgumentList.ToList();
        }
        else if (!string.IsNullOrWhiteSpace(spec.Arguments))
        {
            tokens = TokenizeArguments(spec.Arguments);
        }
        else
        {
            return false;
        }

        if (tokens.Count == 0)
        {
            return false;
        }

        var index = 0;
        if (string.Equals(executable, "wsl", StringComparison.OrdinalIgnoreCase))
        {
            index = AdvancePastWslPrefix(tokens);
            if (index < 0 || index >= tokens.Count)
            {
                return false;
            }

            executable = GetExecutableBaseName(tokens[index]);
            index++;
        }

        if (!string.Equals(executable, "docker", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(executable, "podman", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (index >= tokens.Count || !string.Equals(tokens[index], "logs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        index++;
        bool sawFollow = false;

        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (string.Equals(token, "-f", StringComparison.Ordinal) ||
                string.Equals(token, "--follow", StringComparison.OrdinalIgnoreCase))
            {
                sawFollow = true;
                index++;
                continue;
            }

            if (IsLogFlagWithValue(token))
            {
                index += 2;
                continue;
            }

            if (IsLogFlagInlineValue(token) ||
                string.Equals(token, "-t", StringComparison.Ordinal) ||
                string.Equals(token, "--timestamps", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }

            return sawFollow &&
                   index == tokens.Count - 1 &&
                   token.StartsWith(ContainerEgressConstants.SidecarContainerPrefix, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string GetExecutableBaseName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        var trimmed = fileName.Trim().Trim('"');
        var separatorIndex = trimmed.LastIndexOfAny(['/', '\\']);
        var name = separatorIndex >= 0 ? trimmed[(separatorIndex + 1)..] : trimmed;
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static int AdvancePastWslPrefix(IReadOnlyList<string> tokens)
    {
        var index = 0;
        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (string.Equals(token, "--exec", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "-e", StringComparison.Ordinal) ||
                string.Equals(token, "--", StringComparison.Ordinal))
            {
                return index + 1;
            }

            if (string.Equals(token, "-d", StringComparison.Ordinal) ||
                string.Equals(token, "--distribution", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "-u", StringComparison.Ordinal) ||
                string.Equals(token, "--user", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "--cd", StringComparison.OrdinalIgnoreCase))
            {
                index += 2;
                continue;
            }

            if (token.StartsWith('-'))
            {
                index++;
                continue;
            }

            return index;
        }

        return -1;
    }

    private static bool IsLogFlagWithValue(string token) =>
        string.Equals(token, "--tail", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "-n", StringComparison.Ordinal) ||
        string.Equals(token, "--since", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "--until", StringComparison.OrdinalIgnoreCase);

    private static bool IsLogFlagInlineValue(string token) =>
        token.StartsWith("--tail=", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("--since=", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("--until=", StringComparison.OrdinalIgnoreCase);

    private static List<string> TokenizeArguments(string arguments)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        char? quote = null;

        for (var i = 0; i < arguments.Length; i++)
        {
            var ch = arguments[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value)
                {
                    quote = null;
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static string FormatCommandLine(ProcessStartSpec spec)
    {
        if (spec.ArgumentList != null && spec.ArgumentList.Any())
        {
            var redactedArgs = GitCredentialRedactor.RedactArguments(spec.ArgumentList);
            return GitCredentialRedactor.Redact($"{spec.FileName} {string.Join(" ", redactedArgs)}".Trim());
        }
        if (!string.IsNullOrWhiteSpace(spec.Arguments))
        {
            return GitCredentialRedactor.Redact($"{spec.FileName} {spec.Arguments}".Trim());
        }
        return GitCredentialRedactor.Redact(spec.FileName);
    }

    private static string ResolveWorkingDirectory(ProcessStartSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.WorkingDirectory))
        {
            return spec.WorkingDirectory;
        }
        return Environment.CurrentDirectory;
    }

    private static IReadOnlyList<string> ExtractSecretValues(IReadOnlyDictionary<string, string>? envVars)
    {
        if (envVars == null || envVars.Count == 0)
        {
            return Array.Empty<string>();
        }

        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kvp in envVars)
        {
            if (string.IsNullOrWhiteSpace(kvp.Value))
            {
                continue;
            }

            if (SecretEnvironmentKeyNames.Contains(kvp.Key) ||
                SecretEnvironmentKeySuffixes.Any(suffix => kvp.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            {
                secrets.Add(kvp.Value);
            }
        }

        return secrets.Count == 0
            ? Array.Empty<string>()
            : secrets.OrderByDescending(s => s.Length).ToList();
    }

    private string RedactTelemetryOutput(string text, IReadOnlyList<string> envSecrets) =>
        RedactTelemetryOutput(text, _secretRedactor, envSecrets);

    private static string RedactTelemetryOutput(string text, ISecretRedactor secretRedactor, IReadOnlyList<string> envSecrets)
    {
        var redacted = GitCredentialRedactor.Redact(text);
        redacted = secretRedactor.Redact(redacted);
        if (string.IsNullOrEmpty(redacted) || envSecrets.Count == 0)
        {
            return redacted;
        }

        foreach (var secret in envSecrets)
        {
            redacted = redacted.Replace(secret, GitCredentialRedactor.RedactedPlaceholder, StringComparison.Ordinal);
        }

        return redacted;
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxLength ? text : text[..maxLength] + "...";
    }

    private sealed class TelemetryProcessStreamSession : IProcessStreamSession
    {
        private readonly IProcessStreamSession _innerSession;
        private readonly ShellCommandRecord _record;
        private readonly IOperationsTelemetryService _telemetryService;
        private readonly ISecretRedactor _secretRedactor;
        private readonly ILogger<TelemetryProcessRunner> _logger;
        private readonly Stopwatch _sw;
        private readonly IReadOnlyList<string> _envSecrets;
        private readonly object _outputLock = new();
        private readonly StringBuilder _outBuilder = new();
        private readonly StringBuilder _errBuilder = new();
        private int _completed;
        private volatile bool _wasKilled;

        public TelemetryProcessStreamSession(
            IProcessStreamSession innerSession,
            ShellCommandRecord record,
            IOperationsTelemetryService telemetryService,
            ISecretRedactor secretRedactor,
            ILogger<TelemetryProcessRunner> logger,
            Stopwatch sw,
            IReadOnlyList<string> envSecrets)
        {
            _innerSession = innerSession;
            _record = record;
            _telemetryService = telemetryService;
            _secretRedactor = secretRedactor;
            _logger = logger;
            _sw = sw;
            _envSecrets = envSecrets;
        }

        public int? ExitCode => _innerSession.ExitCode;
        public bool HasExited => _innerSession.HasExited;
        public StreamWriter StandardInput => _innerSession.StandardInput;
        public StreamReader StandardOutput => _innerSession.StandardOutput;
        public StreamReader StandardError => _innerSession.StandardError;

        public async IAsyncEnumerable<ProcessStreamChunk> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                await foreach (var chunk in _innerSession.ReadAllAsync(cancellationToken))
                {
                    if (chunk.Kind == ProcessStreamKind.StandardOutput)
                    {
                        var redactedText = RedactTelemetryOutput(chunk.Text, _secretRedactor, _envSecrets);
                        lock (_outputLock)
                        {
                            if (_outBuilder.Length < 10_000) _outBuilder.Append(redactedText);
                        }
                        _telemetryService.UpdateShellCommandOutput(_record.CommandId, redactedText, false);
                    }
                    else if (chunk.Kind == ProcessStreamKind.StandardError)
                    {
                        var redactedText = RedactTelemetryOutput(chunk.Text, _secretRedactor, _envSecrets);
                        lock (_outputLock)
                        {
                            if (_errBuilder.Length < 10_000) _errBuilder.Append(redactedText);
                        }
                        _telemetryService.UpdateShellCommandOutput(_record.CommandId, redactedText, true);
                    }

                    yield return chunk;
                }
            }
            finally
            {
                FinishTelemetry();
            }
        }

        public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return await _innerSession.WaitForExitAsync(cancellationToken);
            }
            finally
            {
                FinishTelemetry();
            }
        }

        public void Kill()
        {
            _wasKilled = true;
            try
            {
                _innerSession.Kill();
            }
            finally
            {
                FinishTelemetry();
            }
        }

        public void Dispose()
        {
            try
            {
                FinishTelemetry();
            }
            finally
            {
                _innerSession.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                FinishTelemetry();
            }
            finally
            {
                await _innerSession.DisposeAsync();
            }
        }

        private void FinishTelemetry()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 1) return;
            _sw.Stop();

            int? innerCode = null;
            try
            {
                innerCode = _innerSession.ExitCode;
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "Unable to read exit code for shell command {CommandId}; inner session is already disposed.", _record.CommandId);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogDebug(ex, "Unable to read exit code for shell command {CommandId}; inner process is unavailable.", _record.CommandId);
            }
            int exitCode;
            ShellCommandStatus status;

            if (_wasKilled)
            {
                exitCode = innerCode ?? -1;
                status = ShellCommandStatus.Failed;
            }
            else if (innerCode.HasValue)
            {
                exitCode = innerCode.Value;
                status = exitCode == 0 ? ShellCommandStatus.Completed : ShellCommandStatus.Failed;
            }
            else
            {
                // Process did not exit normally (abrupt close / disposed)
                exitCode = -1;
                status = ShellCommandStatus.Failed;
            }

            string outputPreview;
            string errorPreview;
            lock (_outputLock)
            {
                outputPreview = Truncate(_outBuilder.ToString(), 2_000);
                errorPreview = Truncate(_errBuilder.ToString(), 2_000);
            }

            var completedRecord = _record with
            {
                DurationMs = _sw.Elapsed.TotalMilliseconds,
                ExitCode = exitCode,
                OutputPreview = outputPreview,
                ErrorPreview = errorPreview,
                Status = status
            };

            _telemetryService.RecordShellCommandCompleted(completedRecord);
        }
    }
}
