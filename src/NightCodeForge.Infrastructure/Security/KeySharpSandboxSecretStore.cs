using KeySharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Security;

/// <summary>
/// Thread-safe, cached OS keyring store for agent-accessible sandbox environment variable secrets
/// backed by <see cref="Keyring"/> (<c>Pmad.KeySharp</c>).
/// Coordinates: package <see cref="ApiKeySecretConstants.DefaultPackage"/>,
/// service <see cref="SandboxCustomizationConstants.DefaultKeyringService"/>,
/// global key <c>global:{Name}</c>, workspace key <c>ws:{WorkspaceUid:N}:{Name}</c>.
/// Never logs or embeds raw secret values in exceptions.
/// </summary>
public sealed class KeySharpSandboxSecretStore : ISandboxSecretStore
{
    private readonly ILogger<KeySharpSandboxSecretStore> _logger;
    private readonly string _package;
    private readonly string _service;
    private readonly IKeyringBackend _backend;

    private readonly object _lock = new();
    private readonly Dictionary<string, string?> _cache = new(StringComparer.Ordinal);
    private volatile string[] _cachedSecrets = Array.Empty<string>();
    private bool? _isAvailable;
    private int _unavailableWarningLogged;

    public event EventHandler<SandboxSecretChangedEventArgs>? SecretChanged;

    [ActivatorUtilitiesConstructor]
    public KeySharpSandboxSecretStore(ILogger<KeySharpSandboxSecretStore> logger)
        : this(
            logger,
            ApiKeySecretConstants.DefaultPackage,
            SandboxCustomizationConstants.DefaultKeyringService,
            KeySharpKeyringBackend.Instance)
    {
    }

    internal KeySharpSandboxSecretStore(
        ILogger<KeySharpSandboxSecretStore> logger,
        string package,
        string service,
        IKeyringBackend backend)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentException.ThrowIfNullOrWhiteSpace(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));

        _package = package;
        _service = service;
    }

    public bool IsKeyringAvailable()
    {
        lock (_lock)
        {
            return _isAvailable ??= _backend.IsAvailable();
        }
    }

    public string? GetGlobalSecret(string name)
    {
        var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(name);
        var accountKey = SandboxCustomizationConstants.BuildGlobalSecretAccountKey(validatedName);
        return GetSecretCore(accountKey, $"global sandbox secret '{validatedName}'");
    }

    public bool HasGlobalSecret(string name) =>
        !string.IsNullOrEmpty(GetGlobalSecret(name));

    public void SetGlobalSecret(string name, string secretValue)
    {
        var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(name);
        var validatedValue = SandboxCustomizationValidator.ValidateSecretValue(secretValue);
        var accountKey = SandboxCustomizationConstants.BuildGlobalSecretAccountKey(validatedName);

        SetSecretCore(accountKey, validatedValue, $"global sandbox secret '{validatedName}'");
        RaiseSecretChanged(SandboxSecretScope.Global, workspaceUid: null, validatedName);
    }

    public void DeleteGlobalSecret(string name)
    {
        var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(name);
        var accountKey = SandboxCustomizationConstants.BuildGlobalSecretAccountKey(validatedName);

        DeleteSecretCore(accountKey, $"global sandbox secret '{validatedName}'");
        RaiseSecretChanged(SandboxSecretScope.Global, workspaceUid: null, validatedName);
    }

    public string? GetWorkspaceSecret(Guid workspaceUid, string name)
    {
        if (workspaceUid == Guid.Empty)
        {
            throw new ArgumentException("Workspace Uid must not be empty.", nameof(workspaceUid));
        }

        var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(name);
        var accountKey = SandboxCustomizationConstants.BuildWorkspaceSecretAccountKey(workspaceUid, validatedName);
        return GetSecretCore(accountKey, $"workspace '{workspaceUid:N}' sandbox secret '{validatedName}'");
    }

    public bool HasWorkspaceSecret(Guid workspaceUid, string name) =>
        !string.IsNullOrEmpty(GetWorkspaceSecret(workspaceUid, name));

    public void SetWorkspaceSecret(Guid workspaceUid, string name, string secretValue)
    {
        if (workspaceUid == Guid.Empty)
        {
            throw new ArgumentException("Workspace Uid must not be empty.", nameof(workspaceUid));
        }

        var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(name);
        var validatedValue = SandboxCustomizationValidator.ValidateSecretValue(secretValue);
        var accountKey = SandboxCustomizationConstants.BuildWorkspaceSecretAccountKey(workspaceUid, validatedName);

        SetSecretCore(accountKey, validatedValue, $"workspace '{workspaceUid:N}' sandbox secret '{validatedName}'");
        RaiseSecretChanged(SandboxSecretScope.Workspace, workspaceUid, validatedName);
    }

    public void DeleteWorkspaceSecret(Guid workspaceUid, string name)
    {
        if (workspaceUid == Guid.Empty)
        {
            throw new ArgumentException("Workspace Uid must not be empty.", nameof(workspaceUid));
        }

        var validatedName = SandboxCustomizationValidator.ValidateEnvVarName(name);
        var accountKey = SandboxCustomizationConstants.BuildWorkspaceSecretAccountKey(workspaceUid, validatedName);

        DeleteSecretCore(accountKey, $"workspace '{workspaceUid:N}' sandbox secret '{validatedName}'");
        RaiseSecretChanged(SandboxSecretScope.Workspace, workspaceUid, validatedName);
    }

    public IReadOnlyCollection<string> GetKnownActiveSecrets() => _cachedSecrets;

    private string? GetSecretCore(string accountKey, string credentialDescription)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(accountKey, out var cachedValue))
            {
                return cachedValue;
            }

            if (!TryReadFromBackendLocked(accountKey, credentialDescription, out var value))
            {
                return null;
            }

            _cache[accountKey] = value;
            if (!string.IsNullOrEmpty(value))
            {
                RebuildCachedSecretsLocked();
            }
            return value;
        }
    }

    private void SetSecretCore(string accountKey, string secretValue, string credentialDescription)
    {
        lock (_lock)
        {
            EnsureAvailableForMutationLocked($"save {credentialDescription}");
            var result = _backend.SetPassword(_package, _service, accountKey, secretValue);
            if (result.ErrorType != ErrorType.NoError)
            {
                if (result.ErrorType == ErrorType.Unavailable)
                {
                    _isAvailable = false;
                }

                throw CreateAndLogKeyringException("save", "in", credentialDescription, result.ErrorType, result.ErrorMessage, result.Exception);
            }

            _isAvailable = true;
            _cache[accountKey] = secretValue;
            RebuildCachedSecretsLocked();
        }
    }

    private void DeleteSecretCore(string accountKey, string credentialDescription)
    {
        lock (_lock)
        {
            EnsureAvailableForMutationLocked($"delete {credentialDescription}");
            var result = _backend.DeletePassword(_package, _service, accountKey);
            if (result.ErrorType != ErrorType.NoError && result.ErrorType != ErrorType.NotFound)
            {
                if (result.ErrorType == ErrorType.Unavailable)
                {
                    _isAvailable = false;
                }

                throw CreateAndLogKeyringException("delete", "in", credentialDescription, result.ErrorType, result.ErrorMessage, result.Exception);
            }

            _isAvailable = true;
            _cache[accountKey] = null;
            RebuildCachedSecretsLocked();
        }
    }

    private bool TryReadFromBackendLocked(string accountKey, string credentialDescription, out string? value)
    {
        _isAvailable ??= _backend.IsAvailable();
        if (!_isAvailable.Value)
        {
            LogUnavailableWarningOnce();
            value = null;
            return false;
        }

        var result = _backend.GetPassword(_package, _service, accountKey);
        switch (result.ErrorType)
        {
            case ErrorType.NoError:
                value = string.IsNullOrWhiteSpace(result.Value) ? null : result.Value;
                return true;
            case ErrorType.NotFound:
                value = null;
                return true;
            case ErrorType.Unavailable:
                _isAvailable = false;
                LogUnavailableWarningOnce();
                value = null;
                return false;
            default:
                throw CreateAndLogKeyringException("read", "from", credentialDescription, result.ErrorType, result.ErrorMessage, result.Exception);
        }
    }

    private void EnsureAvailableForMutationLocked(string operationDescription)
    {
        _isAvailable = _backend.IsAvailable();
        if (_isAvailable.Value)
        {
            return;
        }

        _logger.LogError(
            "OS keyring is unavailable; cannot {Operation}. Plaintext fallback is prohibited.",
            operationDescription);
        throw new SecretStoreException(
            $"Native OS keyring is unavailable on this system; cannot {operationDescription}.");
    }

    private SecretStoreException CreateAndLogKeyringException(
        string operation,
        string preposition,
        string credentialDescription,
        ErrorType errorType,
        string? errorMessage,
        Exception? exception)
    {
        var details = string.IsNullOrWhiteSpace(errorMessage) ? "Unknown keyring error." : errorMessage;
        _logger.LogError(
            exception,
            "Failed to {Operation} {CredentialDescription} {Preposition} OS keyring ({ErrorType}): {BackendMessage}",
            operation,
            credentialDescription,
            preposition,
            errorType,
            details);
        var message = $"Failed to {operation} {credentialDescription} {preposition} OS keyring ({errorType}): {details}";
        return exception != null
            ? new SecretStoreException(message, exception)
            : new SecretStoreException(message);
    }

    private void LogUnavailableWarningOnce()
    {
        if (Interlocked.Exchange(ref _unavailableWarningLogged, 1) == 0)
        {
            _logger.LogWarning(
                "Native OS keyring is unavailable on this host. Stored sandbox secrets cannot be read.");
        }
    }

    private void RebuildCachedSecretsLocked()
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in _cache.Values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                secrets.Add(value);
            }
        }

        _cachedSecrets = secrets.Count == 0 ? Array.Empty<string>() : secrets.ToArray();
    }

    private void RaiseSecretChanged(SandboxSecretScope scope, Guid? workspaceUid, string name)
    {
        var handler = SecretChanged;
        if (handler == null)
        {
            return;
        }

        var args = new SandboxSecretChangedEventArgs(scope, workspaceUid, name);
        foreach (var listener in handler.GetInvocationList().Cast<EventHandler<SandboxSecretChangedEventArgs>>())
        {
            try
            {
                listener(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unhandled exception in ISandboxSecretStore.SecretChanged subscriber for {Scope}/{Name}.",
                    scope,
                    name);
            }
        }
    }
}
