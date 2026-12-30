using KeySharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Security;
using NightCodeForge.Infrastructure.Showcase;

namespace NightCodeForge.Infrastructure.Tests.Security;

public sealed class KeySharpSandboxSecretStoreTests
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }

    private sealed class FakeKeyringBackend : IKeyringBackend
    {
        public bool Available { get; set; } = true;
        public ErrorType? NextWriteError { get; set; }
        public ErrorType? NextDeleteError { get; set; }
        public Dictionary<(string Package, string Service, string Account), string> Entries { get; } = new();

        public bool IsAvailable() => Available;

        public KeyringReadResult GetPassword(string package, string service, string username)
        {
            if (!Available)
            {
                return new KeyringReadResult(ErrorType.Unavailable, null, "Keyring offline", null);
            }

            return Entries.TryGetValue((package, service, username), out var val)
                ? new KeyringReadResult(ErrorType.NoError, val, null, null)
                : new KeyringReadResult(ErrorType.NotFound, null, null, null);
        }

        public KeyringWriteResult SetPassword(string package, string service, string username, string password)
        {
            if (!Available)
            {
                return new KeyringWriteResult(ErrorType.Unavailable, "Keyring offline", null);
            }

            if (NextWriteError.HasValue)
            {
                var err = NextWriteError.Value;
                NextWriteError = null;
                return new KeyringWriteResult(err, $"Backend error {err}", null);
            }

            Entries[(package, service, username)] = password;
            return new KeyringWriteResult(ErrorType.NoError, null, null);
        }

        public KeyringWriteResult DeletePassword(string package, string service, string username)
        {
            if (!Available)
            {
                return new KeyringWriteResult(ErrorType.Unavailable, "Keyring offline", null);
            }

            if (NextDeleteError.HasValue)
            {
                var err = NextDeleteError.Value;
                NextDeleteError = null;
                return new KeyringWriteResult(err, $"Backend error {err}", null);
            }

            return Entries.Remove((package, service, username))
                ? new KeyringWriteResult(ErrorType.NoError, null, null)
                : new KeyringWriteResult(ErrorType.NotFound, null, null);
        }
    }

    [Fact]
    public void GlobalAndWorkspaceCoordinates_AreStrictlyIsolated_AndEmitSecretChanged()
    {
        var backend = new FakeKeyringBackend();
        var logger = new CapturingLogger<KeySharpSandboxSecretStore>();
        var store = new KeySharpSandboxSecretStore(
            logger,
            ApiKeySecretConstants.DefaultPackage,
            SandboxCustomizationConstants.DefaultKeyringService,
            backend);

        var events = new List<SandboxSecretChangedEventArgs>();
        store.SecretChanged += (_, e) => events.Add(e);

        var ws1 = Guid.NewGuid();
        var ws2 = Guid.NewGuid();

        store.SetGlobalSecret("SHARED_LIC", "global-super-secret-value-1");
        store.SetWorkspaceSecret(ws1, "SHARED_LIC", "ws1-super-secret-value-2");
        store.SetWorkspaceSecret(ws2, "SHARED_LIC", "ws2-super-secret-value-3");

        Assert.Equal("global-super-secret-value-1", backend.Entries[(ApiKeySecretConstants.DefaultPackage, "sandbox-env", "global:SHARED_LIC")]);
        Assert.Equal("ws1-super-secret-value-2", backend.Entries[(ApiKeySecretConstants.DefaultPackage, "sandbox-env", $"ws:{ws1:N}:SHARED_LIC")]);
        Assert.Equal("ws2-super-secret-value-3", backend.Entries[(ApiKeySecretConstants.DefaultPackage, "sandbox-env", $"ws:{ws2:N}:SHARED_LIC")]);

        Assert.Equal("global-super-secret-value-1", store.GetGlobalSecret("SHARED_LIC"));
        Assert.Equal("ws1-super-secret-value-2", store.GetWorkspaceSecret(ws1, "SHARED_LIC"));
        Assert.Equal("ws2-super-secret-value-3", store.GetWorkspaceSecret(ws2, "SHARED_LIC"));

        var snap1 = store.GetKnownActiveSecrets();
        Assert.Contains("global-super-secret-value-1", snap1);
        Assert.Contains("ws1-super-secret-value-2", snap1);
        Assert.Contains("ws2-super-secret-value-3", snap1);

        // Deleting ws1 leaves global and ws2 untouched and swaps snapshot reference
        store.DeleteWorkspaceSecret(ws1, "SHARED_LIC");
        Assert.Null(store.GetWorkspaceSecret(ws1, "SHARED_LIC"));
        Assert.False(store.HasWorkspaceSecret(ws1, "SHARED_LIC"));
        Assert.True(store.HasGlobalSecret("SHARED_LIC"));
        Assert.True(store.HasWorkspaceSecret(ws2, "SHARED_LIC"));

        var snap2 = store.GetKnownActiveSecrets();
        Assert.NotSame(snap1, snap2);
        Assert.DoesNotContain("ws1-super-secret-value-2", snap2);

        Assert.Equal(4, events.Count);
        Assert.Equal(new SandboxSecretChangedEventArgs(SandboxSecretScope.Global, null, "SHARED_LIC"), events[0]);
        Assert.Equal(new SandboxSecretChangedEventArgs(SandboxSecretScope.Workspace, ws1, "SHARED_LIC"), events[1]);
        Assert.Equal(new SandboxSecretChangedEventArgs(SandboxSecretScope.Workspace, ws2, "SHARED_LIC"), events[2]);
        Assert.Equal(new SandboxSecretChangedEventArgs(SandboxSecretScope.Workspace, ws1, "SHARED_LIC"), events[3]);

        // Ensure raw secret values never appear in logs
        var allLogs = string.Join('\n', logger.Messages);
        Assert.DoesNotContain("global-super-secret-value-1", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("ws1-super-secret-value-2", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("ws2-super-secret-value-3", allLogs, StringComparison.Ordinal);
    }

    [Fact]
    public void UnavailableKeyring_FailsFastOnMutations_WithoutLeakingRawSecrets()
    {
        var backend = new FakeKeyringBackend { Available = false };
        var logger = new CapturingLogger<KeySharpSandboxSecretStore>();
        var store = new KeySharpSandboxSecretStore(
            logger,
            ApiKeySecretConstants.DefaultPackage,
            SandboxCustomizationConstants.DefaultKeyringService,
            backend);

        const string secret = "never-leak-this-raw-secret-999";
        Assert.False(store.IsKeyringAvailable());
        Assert.Null(store.GetGlobalSecret("MY_TOKEN"));

        var setEx = Assert.Throws<SecretStoreException>(() => store.SetGlobalSecret("MY_TOKEN", secret));
        Assert.DoesNotContain(secret, setEx.Message, StringComparison.Ordinal);

        Assert.Throws<SecretStoreException>(() => store.DeleteGlobalSecret("MY_TOKEN"));
        Assert.Throws<SecretStoreException>(() => store.SetWorkspaceSecret(Guid.NewGuid(), "MY_TOKEN", secret));
        Assert.Throws<SecretStoreException>(() => store.DeleteWorkspaceSecret(Guid.NewGuid(), "MY_TOKEN"));

        var allLogs = string.Join('\n', logger.Messages);
        Assert.DoesNotContain(secret, allLogs, StringComparison.Ordinal);
    }

    [Fact]
    public void BackendWriteFailure_ThrowsSecretStoreException_WithoutLeakingSecret()
    {
        var backend = new FakeKeyringBackend { Available = true, NextWriteError = ErrorType.GenericError };
        var logger = new CapturingLogger<KeySharpSandboxSecretStore>();
        var store = new KeySharpSandboxSecretStore(
            logger,
            ApiKeySecretConstants.DefaultPackage,
            SandboxCustomizationConstants.DefaultKeyringService,
            backend);

        const string secret = "super-sensitive-backend-error-value";
        var ex = Assert.Throws<SecretStoreException>(() => store.SetGlobalSecret("FAIL_KEY", secret));
        Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, string.Join('\n', logger.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public void ShowcaseSandboxSecretStore_IsStrictlyIsolatedAndReadOnly()
    {
        var store = new ShowcaseSandboxSecretStore(NullLogger<ShowcaseSandboxSecretStore>.Instance);
        var wsUid = Guid.NewGuid();

        Assert.False(store.IsKeyringAvailable());
        Assert.Null(store.GetGlobalSecret("ANY_KEY"));
        Assert.False(store.HasGlobalSecret("ANY_KEY"));
        Assert.Null(store.GetWorkspaceSecret(wsUid, "ANY_KEY"));
        Assert.False(store.HasWorkspaceSecret(wsUid, "ANY_KEY"));
        Assert.Empty(store.GetKnownActiveSecrets());

        Assert.Throws<ShowcaseReadOnlyOperationException>(() => store.SetGlobalSecret("ANY_KEY", "secret"));
        Assert.Throws<ShowcaseReadOnlyOperationException>(() => store.DeleteGlobalSecret("ANY_KEY"));
        Assert.Throws<ShowcaseReadOnlyOperationException>(() => store.SetWorkspaceSecret(wsUid, "ANY_KEY", "secret"));
        Assert.Throws<ShowcaseReadOnlyOperationException>(() => store.DeleteWorkspaceSecret(wsUid, "ANY_KEY"));
    }
}
