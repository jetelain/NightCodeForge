using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KeySharp;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Infrastructure.Configuration;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Persisted salted PBKDF2-SHA512 fallback verifier for the optional owner passphrase.
/// </summary>
public sealed record OwnerPassphraseRecord(
    string Algorithm,
    int Iterations,
    string SaltBase64,
    string HashBase64,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Storage coordinate and verification contract for the optional owner passphrase used on <c>/login</c>.
/// Stores the passphrase in the OS keyring via <c>Pmad.KeySharp</c> when available; otherwise persists a
/// salted PBKDF2-SHA512 verifier in <c>&lt;ContentRoot&gt;/config/owner-passphrase.json</c>.
/// </summary>
public interface IOwnerPassphraseService
{
    bool IsConfigured();
    string GetStorageBackendDescription();
    Task SetPassphraseAsync(string passphrase, CancellationToken cancellationToken);
    Task ClearPassphraseAsync(CancellationToken cancellationToken);
    bool VerifyPassphrase(string? candidatePassphrase);
}

public sealed class OwnerPassphraseService : IOwnerPassphraseService
{
    public const int MinimumPassphraseLength = 8;
    public const int MinimumPbkdf2Iterations = 10_000;
    public const int Pbkdf2Iterations = 210_000;
    public const int SaltSizeBytes = 16;
    public const int HashSizeBytes = 64;
    public const string AlgorithmName = "PBKDF2-SHA512";

    public const string KeyringPackage = "NightCodeForge";
    public const string KeyringService = "NightCodeForge.WebUi";
    public const string KeyringUsername = "owner-passphrase";

    public const string BackendKeyring = "OS Keyring (Pmad.KeySharp)";
    public const string BackendKeyringUnavailable = "OS Keyring (temporarily unavailable)";
    public const string BackendPbkdf2File = "PBKDF2-SHA512 verifier file (config/owner-passphrase.json)";
    public const string BackendNone = "Not configured";

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly string _verifierFilePath;
    private readonly ILogger<OwnerPassphraseService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Func<bool> _keyringProbe;
    private readonly Func<string?> _keyringRead;
    private readonly Action<string> _keyringWrite;
    private readonly Action _keyringDelete;
    private readonly object _lock = new();
    private bool? _keyringAvailableCache;

    [ActivatorUtilitiesConstructor]
    public OwnerPassphraseService(
        IHostEnvironment hostEnvironment,
        TimeProvider timeProvider,
        ILogger<OwnerPassphraseService> logger)
        : this(
            Path.Combine(
                hostEnvironment.ContentRootPath,
                HostConfigurationSources.UserConfigDirectoryName,
                HostConfigurationSources.OwnerPassphraseFileName),
            timeProvider,
            logger,
            DefaultKeyringProbe,
            DefaultKeyringRead,
            DefaultKeyringWrite,
            DefaultKeyringDelete)
    {
    }

    internal OwnerPassphraseService(
        string verifierFilePath,
        TimeProvider timeProvider,
        ILogger<OwnerPassphraseService> logger,
        Func<bool> keyringProbe,
        Func<string?> keyringRead,
        Action<string> keyringWrite,
        Action keyringDelete)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifierFilePath);
        _verifierFilePath = verifierFilePath;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _keyringProbe = keyringProbe ?? throw new ArgumentNullException(nameof(keyringProbe));
        _keyringRead = keyringRead ?? throw new ArgumentNullException(nameof(keyringRead));
        _keyringWrite = keyringWrite ?? throw new ArgumentNullException(nameof(keyringWrite));
        _keyringDelete = keyringDelete ?? throw new ArgumentNullException(nameof(keyringDelete));
    }

    public bool IsConfigured()
    {
        lock (_lock)
        {
            if (IsKeyringAvailableLocked())
            {
                var (stored, _) = TryReadKeyringLocked();
                if (!string.IsNullOrEmpty(stored))
                {
                    return true;
                }
            }

            return File.Exists(_verifierFilePath);
        }
    }

    public string GetStorageBackendDescription()
    {
        lock (_lock)
        {
            var keyringReadFailed = false;
            if (IsKeyringAvailableLocked())
            {
                var (stored, readFailed) = TryReadKeyringLocked();
                if (!string.IsNullOrEmpty(stored))
                {
                    return BackendKeyring;
                }

                keyringReadFailed = readFailed;
            }

            if (File.Exists(_verifierFilePath))
            {
                return BackendPbkdf2File;
            }

            return keyringReadFailed ? BackendKeyringUnavailable : BackendNone;
        }
    }

    public async Task SetPassphraseAsync(string passphrase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < MinimumPassphraseLength)
        {
            throw new ArgumentException(
                $"Owner passphrase must be at least {MinimumPassphraseLength} characters long.",
                nameof(passphrase));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (IsKeyringAvailable())
        {
            lock (_lock)
            {
                try
                {
                    _keyringWrite(passphrase);
                    DeleteVerifierFileLocked();
                    _logger.LogInformation("Owner passphrase updated in OS keyring.");
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "OS keyring write failed for owner passphrase; clearing any stale keyring entry before falling back to PBKDF2-SHA512 verifier file.");
                    try
                    {
                        _keyringDelete();
                    }
                    catch (Exception deleteEx)
                    {
                        throw new InvalidOperationException(
                            "Failed to update owner passphrase in OS keyring and could not remove the stale keyring entry; refusing to leave inconsistent verifiers.",
                            deleteEx);
                    }
                }
            }
        }

        var record = ComputeRecord(passphrase, _timeProvider.GetUtcNow());
        var directory = Path.GetDirectoryName(_verifierFilePath);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(record, SerializerOptions);
        var tempPath = $"{_verifierFilePath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        TryRestrictPermissions(tempPath, _logger);
        File.Move(tempPath, _verifierFilePath, overwrite: true);
        TryRestrictPermissions(_verifierFilePath, _logger);

        _logger.LogInformation("Owner passphrase verifier saved to {Path}.", _verifierFilePath);
    }

    public Task ClearPassphraseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            if (IsKeyringAvailableLocked())
            {
                try
                {
                    _keyringDelete();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete owner passphrase from OS keyring.");
                }
            }

            DeleteVerifierFileLocked();
        }

        _logger.LogInformation("Owner passphrase cleared.");
        return Task.CompletedTask;
    }

    public bool VerifyPassphrase(string? candidatePassphrase)
    {
        if (string.IsNullOrEmpty(candidatePassphrase))
        {
            return false;
        }

        lock (_lock)
        {
            if (IsKeyringAvailableLocked())
            {
                var (stored, _) = TryReadKeyringLocked();
                if (!string.IsNullOrEmpty(stored))
                {
                    var expectedBytes = Encoding.UTF8.GetBytes(stored);
                    var candidateBytes = Encoding.UTF8.GetBytes(candidatePassphrase);
                    return CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);
                }
            }

            if (!File.Exists(_verifierFilePath))
            {
                return false;
            }

            try
            {
                var json = File.ReadAllText(_verifierFilePath, Encoding.UTF8);
                var record = JsonSerializer.Deserialize<OwnerPassphraseRecord>(json);
                if (record is null ||
                    !string.Equals(record.Algorithm, AlgorithmName, StringComparison.Ordinal) ||
                    record.Iterations < MinimumPbkdf2Iterations)
                {
                    return false;
                }

                var salt = Convert.FromBase64String(record.SaltBase64);
                var expectedHash = Convert.FromBase64String(record.HashBase64);
                var actualHash = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(candidatePassphrase),
                    salt,
                    record.Iterations,
                    HashAlgorithmName.SHA512,
                    expectedHash.Length);

                return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to read or verify owner passphrase verifier at {Path}.", _verifierFilePath);
                return false;
            }
        }
    }

    public static OwnerPassphraseRecord ComputeRecord(string passphrase, DateTimeOffset utcNow)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA512,
            HashSizeBytes);

        return new OwnerPassphraseRecord(
            Algorithm: AlgorithmName,
            Iterations: Pbkdf2Iterations,
            SaltBase64: Convert.ToBase64String(salt),
            HashBase64: Convert.ToBase64String(hash),
            UpdatedAtUtc: utcNow);
    }

    private bool IsKeyringAvailable()
    {
        lock (_lock)
        {
            return IsKeyringAvailableLocked();
        }
    }

    private bool IsKeyringAvailableLocked() => _keyringAvailableCache ??= _keyringProbe();

    private (string? Value, bool ReadFailed) TryReadKeyringLocked()
    {
        try
        {
            return (_keyringRead(), false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed reading owner passphrase from OS keyring.");
            return (null, true);
        }
    }

    private void DeleteVerifierFileLocked()
    {
        if (!File.Exists(_verifierFilePath))
        {
            return;
        }

        try
        {
            File.Delete(_verifierFilePath);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Failed to delete owner passphrase verifier file at {Path}.", _verifierFilePath);
        }
    }

    private static void TryRestrictPermissions(string path, ILogger logger)
    {
        try
        {
            SecretFilePermissions.ApplyOwnerOnly(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            logger.LogWarning(ex, "Could not enforce owner-only permissions on owner passphrase verifier file '{Path}'.", path);
        }
    }

    private static bool DefaultKeyringProbe() => Keyring.IsAvailable();

    private static string? DefaultKeyringRead()
    {
        try
        {
            return Keyring.GetPassword(KeyringPackage, KeyringService, KeyringUsername);
        }
        catch (KeyringException ex) when (ex.Type == ErrorType.NotFound)
        {
            return null;
        }
    }

    private static void DefaultKeyringWrite(string value) =>
        Keyring.SetPassword(KeyringPackage, KeyringService, KeyringUsername, value);

    private static void DefaultKeyringDelete()
    {
        try
        {
            Keyring.DeletePassword(KeyringPackage, KeyringService, KeyringUsername);
        }
        catch (KeyringException ex) when (ex.Type == ErrorType.NotFound)
        {
            // Nothing to delete.
        }
    }
}
