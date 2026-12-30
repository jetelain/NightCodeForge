using System.Text;
using System.Text.Json;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;

namespace NightCodeForge.Core.Tests.Security;

public sealed class SecretRedactorTests
{
    private sealed class StubApiKeySecretStore : IApiKeySecretStore
    {
        private string[] _secrets = Array.Empty<string>();

        public event EventHandler<ApiKeySecretChangedEventArgs>? SecretChanged;

        public void SetSecrets(params string[] secrets)
        {
            _secrets = secrets.ToArray();
            SecretChanged?.Invoke(this, new ApiKeySecretChangedEventArgs(ApiKeySecretKind.OpenAiCompatible, "https://api.example.com/v1"));
        }

        public bool IsKeyringAvailable() => true;
        public string? GetOpenAiApiKey(string? endpoint) => _secrets.FirstOrDefault();
        public string? ResolveEffectiveOpenAiApiKey(string? endpoint) => _secrets.FirstOrDefault();
        public bool HasOpenAiApiKey(string? endpoint) => _secrets.Length > 0;
        public void SetOpenAiApiKey(string endpoint, string apiKey) => SetSecrets(apiKey);
        public void DeleteOpenAiApiKey(string endpoint) => SetSecrets();
        public string? GetOllamaWebSearchApiKey() => null;
        public string? ResolveEffectiveOllamaWebSearchApiKey() => null;
        public bool HasOllamaWebSearchApiKey() => false;
        public void SetOllamaWebSearchApiKey(string apiKey) { }
        public void DeleteOllamaWebSearchApiKey() { }
        public IReadOnlyCollection<string> GetKnownActiveSecrets() => _secrets;
    }

    private sealed class StubGitHubTokenStore : IGitHubTokenStore
    {
        private string[] _secrets = Array.Empty<string>();

        public event EventHandler? SecretChanged;

        public void SetSecrets(params string[] secrets)
        {
            _secrets = secrets.ToArray();
            SecretChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task<GitHubOAuthTokenPayload?> GetTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<GitHubOAuthTokenPayload?>(null);

        public Task SaveTokenAsync(GitHubOAuthTokenPayload payload, CancellationToken cancellationToken = default)
        {
            SetSecrets(payload.AccessToken);
            return Task.CompletedTask;
        }

        public Task ClearTokenAsync(CancellationToken cancellationToken = default)
        {
            SetSecrets();
            return Task.CompletedTask;
        }

        public Task<bool> HasTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_secrets.Length > 0);

        public IReadOnlyCollection<string> GetKnownActiveSecrets() => _secrets;
    }

    private sealed class StubSandboxSecretStore : ISandboxSecretStore
    {
        private string[] _secrets = Array.Empty<string>();

        public event EventHandler<SandboxSecretChangedEventArgs>? SecretChanged;

        public void SetSecrets(params string[] secrets)
        {
            _secrets = secrets.ToArray();
            SecretChanged?.Invoke(this, new SandboxSecretChangedEventArgs(SandboxSecretScope.Global, null, "TEST_SECRET"));
        }

        public bool IsKeyringAvailable() => true;
        public string? GetGlobalSecret(string name) => _secrets.FirstOrDefault();
        public bool HasGlobalSecret(string name) => _secrets.Length > 0;
        public void SetGlobalSecret(string name, string secretValue) => SetSecrets(secretValue);
        public void DeleteGlobalSecret(string name) => SetSecrets();
        public string? GetWorkspaceSecret(Guid workspaceUid, string name) => _secrets.FirstOrDefault();
        public bool HasWorkspaceSecret(Guid workspaceUid, string name) => _secrets.Length > 0;
        public void SetWorkspaceSecret(Guid workspaceUid, string name, string secretValue) => SetSecrets(secretValue);
        public void DeleteWorkspaceSecret(Guid workspaceUid, string name) => SetSecrets();
        public IReadOnlyCollection<string> GetKnownActiveSecrets() => _secrets;
    }

    [Fact]
    public void Redact_PreservesNullAndEmptyStrings_AndIsIdempotent()
    {
        var redactor = SecretRedactor.CreatePatternOnly();

        Assert.Null(redactor.Redact(null));
        Assert.Equal(string.Empty, redactor.Redact(string.Empty));
        Assert.False(redactor.ContainsSecret(null));
        Assert.False(redactor.ContainsSecret(string.Empty));

        const string sample = "Authorization: Bearer tok_1234567890abcdef";
        var once = redactor.Redact(sample);
        var twice = redactor.Redact(once);
        Assert.Equal(once, twice);
    }

    [Theory]
    [InlineData("Authorization: Bearer super_secret_token_987654", "Authorization: [REDACTED]")]
    [InlineData("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "Bearer [REDACTED]")]
    [InlineData("Bearer abc123def456ghi789", "Bearer [REDACTED]")]
    [InlineData("token=sk-proj-abc123def456ghi789jkl", "token=[REDACTED]")]
    [InlineData("key=sk-or-v1-0123456789abcdef0123456789abcdef", "key=[REDACTED]")]
    [InlineData("key=sk-ant-api03-abcdef1234567890xyz", "key=[REDACTED]")]
    [InlineData("pat=ghp_1234567890abcdefghijklmnopQRSTUV", "pat=[REDACTED]")]
    [InlineData("pat=github_pat_11ABCDEFG0123456789_xyz", "pat=[REDACTED]")]
    [InlineData("aws=AKIAIOSFODNN7EXAMPLE", "aws=[REDACTED]")]
    [InlineData("google=AIzaSyDaGmWKa4JsXZ-HjGw7ISLn_3namBGewQe", "google=[REDACTED]")]
    [InlineData("slack=xoxb-1234567890-1234567890-abcdefghij", "slack=[REDACTED]")]
    [InlineData("postgres://admin:S3cr3tP@ssw0rd@db.internal:5432/app", "postgres://admin:[REDACTED]@db.internal:5432/app")]
    [InlineData("Server=localhost;Database=app;Password=mySecretValue123;Encrypt=True", "Server=localhost;Database=app;Password=[REDACTED];Encrypt=True")]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=dev;AccountKey=base64SecretKeyValue==;EndpointSuffix=core.windows.net", "DefaultEndpointsProtocol=https;AccountName=dev;AccountKey=[REDACTED];EndpointSuffix=core.windows.net")]
    public void Redact_HighConfidenceCredentialPatterns_ReplacesSecretsDeterministically(string input, string expected)
    {
        var redactor = SecretRedactor.CreatePatternOnly();

        var actual = redactor.Redact(input);

        Assert.Equal(expected, actual);
        Assert.True(redactor.ContainsSecret(input));
    }

    [Fact]
    public void Redact_EnvAndDotnetUserSecretsOutput_RedactsValuesWhilePreservingKeys()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var input = string.Join('\n',
        [
            "OPENAI_API_KEY=custom-non-prefixed-openai-secret-value",
            "export GITHUB_CLIENT_SECRET=\"my-gh-secret-999\"",
            "DB_PASSWORD='plain-db-password'",
            "OpenAi:ApiKey = custom-user-secret-value",
            "GitHub:WebhookSecret = hook-secret-42",
            "ASPNETCORE_ENVIRONMENT=Production",
            "Logging:LogLevel:Default = Information"
        ]);

        var redacted = redactor.Redact(input);

        Assert.DoesNotContain("custom-non-prefixed-openai-secret-value", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("my-gh-secret-999", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("plain-db-password", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("custom-user-secret-value", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("hook-secret-42", redacted, StringComparison.Ordinal);

        Assert.Contains("OPENAI_API_KEY=[REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("export GITHUB_CLIENT_SECRET=\"[REDACTED]\"", redacted, StringComparison.Ordinal);
        Assert.Contains("DB_PASSWORD='[REDACTED]'", redacted, StringComparison.Ordinal);
        Assert.Contains("OpenAi:ApiKey = [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("GitHub:WebhookSecret = [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("ASPNETCORE_ENVIRONMENT=Production", redacted, StringComparison.Ordinal);
        Assert.Contains("Logging:LogLevel:Default = Information", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_PemPrivateKeyBlock_RedactsEntireBlock()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var input = "Found key:\n-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA123456\n-----END RSA PRIVATE KEY-----\nEnd.";

        var redacted = redactor.Redact(input);

        Assert.DoesNotContain("MIIEowIBAAKCAQEA123456", redacted, StringComparison.Ordinal);
        Assert.Contains("Found key:\n[REDACTED]\nEnd.", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_NormalCSharpCodeAndEnglishProse_LeavesContentUntouched()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var code = """
            using System;
            namespace Sample.Service;

            public sealed class TokenValidator
            {
                // Bearer authentication is handled via ASP.NET Core middleware.
                public string ApiKeyHeaderName => "X-Api-Key";
                public string Password { get; set; } = string.Empty;
                public bool Verify(string? input) => !string.IsNullOrWhiteSpace(input) && input.StartsWith("ok:");
            }
            """;

        var redacted = redactor.Redact(code);

        Assert.Equal(code, redacted);
        Assert.False(redactor.ContainsSecret(code));
    }

    [Fact]
    public void Redact_KnownSecretsFromStores_TracksRotationAndDeletionViaSecretChanged()
    {
        var apiKeyStore = new StubApiKeySecretStore();
        var gitHubStore = new StubGitHubTokenStore();
        var sandboxStore = new StubSandboxSecretStore();
        apiKeyStore.SetSecrets("custom-opaque-key-alpha-1234");
        gitHubStore.SetSecrets("gh-oauth-opaque-beta-5678");
        sandboxStore.SetSecrets("sbx-opaque-delta-4321");

        using var redactor = new SecretRedactor(apiKeyStore, gitHubStore, sandboxStore);

        var initial = redactor.Redact("API=custom-opaque-key-alpha-1234 GH=gh-oauth-opaque-beta-5678 SBX=sbx-opaque-delta-4321");
        Assert.Equal("API=[REDACTED] GH=[REDACTED] SBX=[REDACTED]", initial);

        // Rotate API key and sandbox secret, and clear GitHub token
        apiKeyStore.SetSecrets("custom-opaque-key-gamma-9999");
        gitHubStore.SetSecrets();
        sandboxStore.SetSecrets("sbx-opaque-epsilon-8765");

        var afterRotation = redactor.Redact("OLD=custom-opaque-key-alpha-1234 NEW=custom-opaque-key-gamma-9999 GH=gh-oauth-opaque-beta-5678 OLD_SBX=sbx-opaque-delta-4321 NEW_SBX=sbx-opaque-epsilon-8765");
        Assert.Contains("OLD=custom-opaque-key-alpha-1234", afterRotation, StringComparison.Ordinal);
        Assert.Contains("NEW=[REDACTED]", afterRotation, StringComparison.Ordinal);
        Assert.Contains("GH=gh-oauth-opaque-beta-5678", afterRotation, StringComparison.Ordinal);
        Assert.Contains("OLD_SBX=sbx-opaque-delta-4321", afterRotation, StringComparison.Ordinal);
        Assert.Contains("NEW_SBX=[REDACTED]", afterRotation, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamingSecretRedactorBuffer_SplitSecretAcrossSmallChunks_RedactsCompletelyWhileFlushingNormalProse()
    {
        var apiKeyStore = new StubApiKeySecretStore();
        apiKeyStore.SetSecrets("opaque-live-secret-987654");
        using var redactor = new SecretRedactor(apiKeyStore, new StubGitHubTokenStore(), new StubSandboxSecretStore());
        var buffer = new StreamingSecretRedactorBuffer(redactor);

        var normalChunk = buffer.Append("Inspecting workspace files now. ");
        Assert.Equal("Inspecting workspace files now. ", normalChunk);

        var combined = new StringBuilder(normalChunk);
        var secretPayload = "Found sk-proj-splitSecretValue123456 and opaque-live-secret-987654 in output.";
        for (int i = 0; i < secretPayload.Length; i += 3)
        {
            var piece = secretPayload.Substring(i, Math.Min(3, secretPayload.Length - i));
            combined.Append(buffer.Append(piece));
        }

        combined.Append(buffer.Flush());

        var result = combined.ToString();
        Assert.DoesNotContain("sk-proj-splitSecretValue123456", result, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-live-secret-987654", result, StringComparison.Ordinal);
        Assert.Equal("Inspecting workspace files now. Found [REDACTED] and [REDACTED] in output.", result);
    }

    [Fact]
    public async Task InMemoryAgentActivityStreamer_RedactsSplitDeltasAndStructuredMetadata()
    {
        var streamer = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());
        var received = new List<AgentActivityEvent>();

        using var cts = new CancellationTokenSource();
        var consumeTask = Task.Run(async () =>
        {
            await foreach (var evt in streamer.SubscribeAsync(taskId: 7, cancellationToken: cts.Token))
            {
                received.Add(evt);
                if (evt.Kind == AgentActivityKind.TurnCompleted)
                {
                    break;
                }
            }
        });

        // Wait briefly for subscription registration
        while (streamer.ActiveSubscriptionsCount == 0)
        {
            await Task.Delay(5);
        }

        const string secret = "ghp_SplitGitHubPatSecret1234567890";
        foreach (var chunk in new[] { "Token: ", "ghp_Split", "GitHubPat", "Secret1234567890", " done." })
        {
            await streamer.BroadcastAsync(new AgentActivityEvent("s1", 7, "impl", AgentActivityKind.MessageDelta, chunk, DateTime.UtcNow));
        }

        await streamer.BroadcastAsync(new AgentActivityEvent(
            "s1",
            7,
            "impl",
            AgentActivityKind.ToolCompleted,
            "bash: OPENAI_API_KEY=secret-env-val-999",
            DateTime.UtcNow,
            new Dictionary<string, object?> { ["extra"] = "Authorization: Bearer token-meta-123456789" }));

        await streamer.BroadcastAsync(new AgentActivityEvent(
            "s1",
            7,
            "impl",
            AgentActivityKind.TurnCompleted,
            "Summary with sk-proj-turnSummaryKey987654321",
            DateTime.UtcNow));

        await consumeTask.WaitAsync(TimeSpan.FromSeconds(5));

        var streamedText = string.Concat(received.Where(e => e.Kind == AgentActivityKind.MessageDelta).Select(e => e.Content));
        Assert.DoesNotContain(secret, streamedText, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", streamedText, StringComparison.Ordinal);

        var toolEvt = Assert.Single(received, e => e.Kind == AgentActivityKind.ToolCompleted);
        Assert.DoesNotContain("secret-env-val-999", toolEvt.Content, StringComparison.Ordinal);
        Assert.Equal("Authorization: [REDACTED]", toolEvt.Metadata!["extra"]);

        var turnEvt = Assert.Single(received, e => e.Kind == AgentActivityKind.TurnCompleted);
        Assert.DoesNotContain("sk-proj-turnSummaryKey987654321", turnEvt.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_CrlfEnvAndUserSecrets_RedactsValuesAndPreservesCrLf()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var input = "OpenAi:ApiKey = custom-crlf-user-secret\r\n" +
                    "GitHub:WebhookSecret = crlf-hook-secret-42\r\n" +
                    "OPENAI_API_KEY = crlf-spaced-env-secret\r\n" +
                    "Logging:LogLevel:Default = Information\r\n";

        var redacted = redactor.Redact(input);

        Assert.Equal(
            "OpenAi:ApiKey = [REDACTED]\r\n" +
            "GitHub:WebhookSecret = [REDACTED]\r\n" +
            "OPENAI_API_KEY = [REDACTED]\r\n" +
            "Logging:LogLevel:Default = Information\r\n",
            redacted);
    }

    [Fact]
    public void Redact_StandaloneNonSecretBooleanAndNullValues_LeavesUntouched()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var input = string.Join('\n',
        [
            "ENABLE_API_KEY=false",
            "REQUIRE_AUTH_TOKEN=true",
            "DEFAULT_API_KEY=null"
        ]);

        var redacted = redactor.Redact(input);

        Assert.Equal(input, redacted);
        Assert.False(redactor.ContainsSecret(input));
    }

    [Fact]
    public void Redact_JsonEscapedEnvAssignmentAndQuotedConnectionStrings_PreservesValidJsonAndQuotes()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var json = """{"command":"export OPENAI_API_KEY=\"my-opaque-secret-value\""}""";

        var redactedJson = redactor.Redact(json);

        Assert.DoesNotContain("my-opaque-secret-value", redactedJson, StringComparison.Ordinal);
        Assert.Equal("""{"command":"export OPENAI_API_KEY=\"[REDACTED]\""}""", redactedJson);
        using var parsed = JsonDocument.Parse(redactedJson);
        Assert.Equal("export OPENAI_API_KEY=\"[REDACTED]\"", parsed.RootElement.GetProperty("command").GetString());

        Assert.Equal(
            "Server=db;Password=\"[REDACTED]\";Encrypt=True",
            redactor.Redact("Server=db;Password=\"my;secret\";Encrypt=True"));
        Assert.Equal(
            "Server=db;Password='[REDACTED]';Encrypt=True",
            redactor.Redact("Server=db;Password='my;secret';Encrypt=True"));
        Assert.Equal(
            "Password=\"[REDACTED]\";Server=db",
            redactor.Redact("Password=\"leading;secret\";Server=db"));
    }

    [Fact]
    public void GetActiveSecretsSnapshot_CachesSameReferenceWhenStoresUnchanged_AndRefreshesOnSecretChanged()
    {
        var apiKeyStore = new StubApiKeySecretStore();
        var gitHubStore = new StubGitHubTokenStore();
        apiKeyStore.SetSecrets("opaque-cached-secret-alpha");
        gitHubStore.SetSecrets("opaque-cached-secret-beta");

        using var redactor = new SecretRedactor(apiKeyStore, gitHubStore, new StubSandboxSecretStore());

        var first = redactor.GetActiveSecretsSnapshot();
        var second = redactor.GetActiveSecretsSnapshot();
        Assert.Same(first, second);
        Assert.Equal(["opaque-cached-secret-alpha", "opaque-cached-secret-beta"], first);

        apiKeyStore.SetSecrets("opaque-cached-secret-gamma");
        var afterChange = redactor.GetActiveSecretsSnapshot();
        Assert.NotSame(first, afterChange);
        Assert.Equal(["opaque-cached-secret-gamma", "opaque-cached-secret-beta"], afterChange);
    }

    [Fact]
    public void StreamingSecretRedactorBuffer_LongPemBlockSplitBeforeClosingDashes_HoldsUntilEndAndRedactsCompletely()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var buffer = new StreamingSecretRedactorBuffer(redactor);
        var keyBody = new string('A', 620);
        var fullPem = $"Header\n-----BEGIN RSA PRIVATE KEY-----\n{keyBody}\n-----END RSA PRIVATE KEY-----\nFooter";
        var splitIndex = fullPem.LastIndexOf("-----", StringComparison.Ordinal);

        var part1 = buffer.Append(fullPem[..splitIndex]);
        Assert.Equal("Header\n", part1);

        var part2 = buffer.Append(fullPem[splitIndex..]);
        var remainder = buffer.Flush();
        var combined = part1 + part2 + remainder;

        Assert.DoesNotContain(keyBody, combined, StringComparison.Ordinal);
        Assert.Equal("Header\n[REDACTED]\nFooter", combined);
    }

    [Fact]
    public void StreamingSecretRedactorBuffer_HandlesSplitEnvAssignmentsConnectionStringsColonsAndCompletedActiveSecret()
    {
        var apiKeyStore = new StubApiKeySecretStore();
        const string activeSecret = "opaque-active-secret-token-1234";
        apiKeyStore.SetSecrets(activeSecret);
        using var redactor = new SecretRedactor(apiKeyStore, new StubGitHubTokenStore(), new StubSandboxSecretStore());
        var buffer = new StreamingSecretRedactorBuffer(redactor);

        // 1. Split inline env assignments
        var envCombined = new StringBuilder();
        envCombined.Append(buffer.Append("Run: OPENAI_API_KEY=super"));
        envCombined.Append(buffer.Append("secret123 "));
        envCombined.Append(buffer.Append("cmd: API_"));
        envCombined.Append(buffer.Append("KEY=mySecret999\n"));
        envCombined.Append(buffer.Flush());
        var envResult = envCombined.ToString();
        Assert.DoesNotContain("supersecret123", envResult, StringComparison.Ordinal);
        Assert.DoesNotContain("mySecret999", envResult, StringComparison.Ordinal);
        Assert.Equal("Run: OPENAI_API_KEY=[REDACTED] cmd: API_KEY=[REDACTED]\n", envResult);

        // 2. Split connection string with space after semicolon
        var connCombined = new StringBuilder();
        connCombined.Append(buffer.Append("Server=db; Password=sec"));
        connCombined.Append(buffer.Append("ret123;Encrypt=True"));
        connCombined.Append(buffer.Flush());
        Assert.Equal("Server=db; Password=[REDACTED];Encrypt=True", connCombined.ToString());

        // 3. Secret immediately after colon
        var colonCombined = new StringBuilder();
        colonCombined.Append(buffer.Append("token:sk-proj-"));
        colonCombined.Append(buffer.Append("abc123def456 end"));
        colonCombined.Append(buffer.Flush());
        Assert.Equal("token:[REDACTED] end", colonCombined.ToString());

        // 4. Completed active runtime secret flushes immediately when normal prose follows (no 256-char stall)
        var emittedSecret = buffer.Append($"Value={activeSecret} ");
        Assert.Equal("Value=[REDACTED] ", emittedSecret);
        var proseChunk = buffer.Append("Following prose flushes immediately without stalling.");
        Assert.Equal("Following prose flushes immediately without stalling.", proseChunk);
        Assert.Equal(string.Empty, buffer.Flush());
    }

    [Fact]
    public async Task InMemoryAgentActivityStreamer_FlushedDeltaBeforeToolCompleted_DoesNotInheritToolMetadata()
    {
        var streamer = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());
        var received = new List<AgentActivityEvent>();

        using var cts = new CancellationTokenSource();
        var consumeTask = Task.Run(async () =>
        {
            await foreach (var evt in streamer.SubscribeAsync(taskId: 8, cancellationToken: cts.Token))
            {
                received.Add(evt);
                if (evt.Kind == AgentActivityKind.TurnCompleted)
                {
                    break;
                }
            }
        });

        while (streamer.ActiveSubscriptionsCount == 0)
        {
            await Task.Delay(5);
        }

        // Send a partial trailing token that stays buffered (Bearer prefix), then ToolCompleted with tool metadata.
        await streamer.BroadcastAsync(new AgentActivityEvent(
            "s2",
            8,
            "plan",
            AgentActivityKind.MessageDelta,
            "Hello Bearer",
            DateTime.UtcNow,
            new Dictionary<string, object?> { ["origin"] = "delta-stage" }));

        await streamer.BroadcastAsync(new AgentActivityEvent(
            "s2",
            8,
            "impl",
            AgentActivityKind.ToolCompleted,
            "tool finished",
            DateTime.UtcNow,
            new Dictionary<string, object?> { [AgentActivityMetadataKeys.ToolName] = "bash" }));

        await streamer.BroadcastAsync(new AgentActivityEvent(
            "s2",
            8,
            "impl",
            AgentActivityKind.TurnCompleted,
            "done",
            DateTime.UtcNow));

        await consumeTask.WaitAsync(TimeSpan.FromSeconds(5));

        var messageDeltas = received.Where(e => e.Kind == AgentActivityKind.MessageDelta).ToList();
        Assert.NotEmpty(messageDeltas);
        Assert.Equal("Hello Bearer", string.Concat(messageDeltas.Select(m => m.Content)));
        Assert.All(messageDeltas, delta =>
        {
            Assert.Equal("plan", delta.StageId);
            Assert.False(delta.Metadata?.ContainsKey(AgentActivityMetadataKeys.ToolName) ?? false);
        });
    }

    [Fact]
    public void Redact_JsonEscapedAuthorizationAndExtraHeader_DoesNotConsumeClosingQuoteBackslash()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        const string json = """{"cmd":"git -c http.extraHeader=\"Authorization: Bearer headerSecret123\" fetch && curl -H \"Authorization: Bearer curlSecret456\" https://example.com"}""";

        var redacted = redactor.Redact(json);

        Assert.DoesNotContain("headerSecret123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("curlSecret456", redacted, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(redacted);
        var cmd = parsed.RootElement.GetProperty("cmd").GetString();
        Assert.NotNull(cmd);
        Assert.Contains("[REDACTED]", cmd, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactJson_RedactsNestedJsonAndMultilineSecrets_PreservesProtectedData_AndFallsBackForPlainText()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        const string jwtShapedProtectedData = "eyJhbGciOiJSUzI1NiJ9.eyJzaWciOiJvcGFxdWVfc2lnbmF0dXJlIn0.c2lnbmF0dXJlX3ZhbHVlXzEyMw";

        var innerHistory = JsonSerializer.Serialize(new[]
        {
            new
            {
                Role = "assistant",
                Contents = new object[]
                {
                    new
                    {
                        Type = "reasoning",
                        Text = "Thinking with sk-proj-innerThinkingSecret12345",
                        ProtectedData = jwtShapedProtectedData
                    },
                    new
                    {
                        Type = "call",
                        CallId = "call-1",
                        Name = "bash",
                        Arguments = new { command = "curl -H \"Authorization: Bearer nestedCallSecret999\" https://api.example.com" }
                    },
                    new
                    {
                        Type = "result",
                        CallId = "call-1",
                        Result = "OpenAi:ApiKey = nestedResultSecret1\nOPENAI_API_KEY=nestedResultSecret2"
                    }
                }
            }
        });

        var outerJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["RecoveredSerializedMemory"] = innerHistory,
            ["CleanField"] = "ordinary-value"
        });

        var redactedOuter = SecretRedactor.RedactJson(redactor, outerJson);

        Assert.DoesNotContain("innerThinkingSecret12345", redactedOuter, StringComparison.Ordinal);
        Assert.DoesNotContain("nestedCallSecret999", redactedOuter, StringComparison.Ordinal);
        Assert.DoesNotContain("nestedResultSecret1", redactedOuter, StringComparison.Ordinal);
        Assert.DoesNotContain("nestedResultSecret2", redactedOuter, StringComparison.Ordinal);
        Assert.Contains(jwtShapedProtectedData, redactedOuter, StringComparison.Ordinal);

        using var outerDoc = JsonDocument.Parse(redactedOuter);
        var recoveredInner = outerDoc.RootElement.GetProperty("RecoveredSerializedMemory").GetString();
        Assert.NotNull(recoveredInner);

        using var innerDoc = JsonDocument.Parse(recoveredInner);
        var contents = innerDoc.RootElement[0].GetProperty("Contents");
        Assert.Equal(jwtShapedProtectedData, contents[0].GetProperty("ProtectedData").GetString());
        Assert.Contains("[REDACTED]", contents[0].GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", contents[1].GetProperty("Arguments").GetProperty("command").GetString(), StringComparison.Ordinal);
        Assert.Contains("OpenAi:ApiKey = [REDACTED]\nOPENAI_API_KEY=[REDACTED]", contents[2].GetProperty("Result").GetString(), StringComparison.Ordinal);

        // Unchanged JSON returns exact original reference
        const string cleanJson = """{"Safe":"hello world"}""";
        Assert.Same(cleanJson, SecretRedactor.RedactJson(redactor, cleanJson));

        // Non-JSON plain text falls back to Redact
        const string plainOpaque = "session-id-sk-proj-plainSecret123456";
        Assert.Equal("session-id-[REDACTED]", SecretRedactor.RedactJson(redactor, plainOpaque));
    }

    [Fact]
    public void Redact_TokensEndingWithHyphen_RedactCompletelyWithoutTrailingHyphen()
    {
        var redactor = SecretRedactor.CreatePatternOnly();

        const string jwtEndingHyphen = "eyJhbGciOiJ.eyJzdWIiOiIx.sig_123-";
        const string skEndingHyphen = "sk-proj-abc12345-";
        const string googleEndingHyphen = "AIzaSyDaGmWKa4JsXZ-HjGw7ISLn_3namBG-";
        const string slackEndingHyphen = "xoxb-1234567890-abc-";

        Assert.Equal("[REDACTED]", redactor.Redact(jwtEndingHyphen));
        Assert.Equal("[REDACTED]", redactor.Redact(skEndingHyphen));
        Assert.Equal("[REDACTED]", redactor.Redact(googleEndingHyphen));
        Assert.Equal("[REDACTED]", redactor.Redact(slackEndingHyphen));
    }

    [Fact]
    public void RedactJson_AuthorizationHeaderProperty_RedactsAuthSchemesWhilePreservingProseAndPlaceholders()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["headers"] = new Dictionary<string, string>
            {
                ["Authorization"] = "Basic dXNlcjpwYXNzMTIz",
                ["X-Alt"] = "not-a-header"
            },
            ["altHeaders"] = new Dictionary<string, string>
            {
                ["authorization"] = "Token opaque_token_999"
            },
            ["prose"] = new Dictionary<string, string>
            {
                ["Authorization"] = "Required for admin endpoints",
                ["placeholder"] = "<your-token>"
            },
            ["template"] = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer ${API_TOKEN}"
            }
        });

        var redacted = SecretRedactor.RedactJson(redactor, json);

        Assert.DoesNotContain("dXNlcjpwYXNzMTIz", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque_token_999", redacted, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(redacted);
        Assert.Equal("Basic [REDACTED]", doc.RootElement.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal("Token [REDACTED]", doc.RootElement.GetProperty("altHeaders").GetProperty("authorization").GetString());
        Assert.Equal("Required for admin endpoints", doc.RootElement.GetProperty("prose").GetProperty("Authorization").GetString());
        Assert.Equal("Bearer ${API_TOKEN}", doc.RootElement.GetProperty("template").GetProperty("Authorization").GetString());
    }

    [Fact]
    public void RedactMetadata_RedactsNestedDictionariesArraysJsonStringsAndJsonElements_WithCopyOnWrite()
    {
        var redactor = SecretRedactor.CreatePatternOnly();

        var cleanMetadata = new Dictionary<string, object?>
        {
            ["count"] = 3,
            ["label"] = "safe-value",
            ["nested"] = new Dictionary<string, object?> { ["flag"] = true },
            ["items"] = new[] { "alpha", "beta" }
        };
        Assert.Same(cleanMetadata, SecretRedactor.RedactMetadata(redactor, cleanMetadata));

        using var elementDoc = JsonDocument.Parse("{\"Authorization\":\"Basic dXNlcjpwYXNz\",\"nested\":\"sk-proj-elemSecret123456\"}");
        var dirtyMetadata = new Dictionary<string, object?>
        {
            ["jsonString"] = "{\"cmd\":\"OpenAi:ApiKey = jsonStrSecret1\\nOPENAI_API_KEY = jsonStrSecret2\"}",
            ["nestedDict"] = new Dictionary<string, object?>
            {
                ["inner"] = "ghp_nestedDictPat1234567890"
            },
            ["array"] = new[] { "clean", "sk-proj-arraySecret123456" },
            ["list"] = new List<string> { "Bearer listBearerSecret123456" },
            ["jsonElement"] = elementDoc.RootElement.Clone()
        };

        var redacted = SecretRedactor.RedactMetadata(redactor, dirtyMetadata);
        Assert.NotNull(redacted);
        Assert.NotSame(dirtyMetadata, redacted);

        var redactedJsonString = Assert.IsType<string>(redacted!["jsonString"]);
        Assert.DoesNotContain("jsonStrSecret1", redactedJsonString, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonStrSecret2", redactedJsonString, StringComparison.Ordinal);
        using (var parsed = JsonDocument.Parse(redactedJsonString))
        {
            Assert.Contains("[REDACTED]", parsed.RootElement.GetProperty("cmd").GetString(), StringComparison.Ordinal);
        }

        var nested = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(redacted["nestedDict"]);
        Assert.Equal("[REDACTED]", nested["inner"]);

        var arr = Assert.IsType<string[]>(redacted["array"]);
        Assert.Equal(["clean", "[REDACTED]"], arr);

        var list = Assert.IsType<List<string>>(redacted["list"]);
        Assert.Equal(["Bearer [REDACTED]"], list);

        var el = Assert.IsType<JsonElement>(redacted["jsonElement"]);
        Assert.Equal("Basic [REDACTED]", el.GetProperty("Authorization").GetString());
        Assert.Equal("[REDACTED]", el.GetProperty("nested").GetString());
    }

    [Fact]
    public void StreamingSecretRedactorBuffer_LongJwtOver256Chars_RedactsCompletely()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var buffer = new StreamingSecretRedactorBuffer(redactor);

        var header = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9";
        var payload = "eyJ" + new string('a', 260);
        var signature = new string('b', 160);
        var longJwt = $"{header}.{payload}.{signature}";
        Assert.True(longJwt.Length > 400);

        var input = $"Prefix {longJwt} suffix.";
        var sb = new StringBuilder();
        for (int i = 0; i < input.Length; i += 3)
        {
            sb.Append(buffer.Append(input.Substring(i, Math.Min(3, input.Length - i))));
        }
        sb.Append(buffer.Flush());

        var result = sb.ToString();
        Assert.DoesNotContain(payload, result, StringComparison.Ordinal);
        Assert.DoesNotContain(signature, result, StringComparison.Ordinal);
        Assert.Equal("Prefix [REDACTED] suffix.", result);
    }

    [Fact]
    public void StreamingSecretRedactorBuffer_FlushResetsLineStart_AndHandlesSplitUserSecretsIndentedExportAndLeadingConnectionString()
    {
        var redactor = SecretRedactor.CreatePatternOnly();
        var buffer = new StreamingSecretRedactorBuffer(redactor);

        // 1. Flush after non-newline-terminated text, then stream line-start env & user-secrets assignments
        var first = buffer.Append("Tool pre-output without newline");
        first += buffer.Flush();
        Assert.Equal("Tool pre-output without newline", first);

        var afterFlush = new StringBuilder();
        foreach (var ch in "OPENAI_API_KEY = postFlushEnvSecret999\nOpenAi:ApiKey = postFlushUserSecret888\n")
        {
            afterFlush.Append(buffer.Append(ch.ToString()));
        }
        afterFlush.Append(buffer.Flush());
        var afterFlushText = afterFlush.ToString();
        Assert.DoesNotContain("postFlushEnvSecret999", afterFlushText, StringComparison.Ordinal);
        Assert.DoesNotContain("postFlushUserSecret888", afterFlushText, StringComparison.Ordinal);
        Assert.Equal("OPENAI_API_KEY = [REDACTED]\nOpenAi:ApiKey = [REDACTED]\n", afterFlushText);

        // 2. Indented export and split dotnet user-secrets list prefix
        var indentedAndColon = new StringBuilder();
        var stream2 = "  export API_KEY = indentedExportSecret777\n  OpenAi:ApiKey = splitColonSecret666\nNormal prose flushes cleanly. ";
        for (int i = 0; i < stream2.Length; i += 3)
        {
            indentedAndColon.Append(buffer.Append(stream2.Substring(i, Math.Min(3, stream2.Length - i))));
        }
        indentedAndColon.Append(buffer.Flush());
        var stream2Result = indentedAndColon.ToString();
        Assert.DoesNotContain("indentedExportSecret777", stream2Result, StringComparison.Ordinal);
        Assert.DoesNotContain("splitColonSecret666", stream2Result, StringComparison.Ordinal);
        Assert.Equal("  export API_KEY = [REDACTED]\n  OpenAi:ApiKey = [REDACTED]\nNormal prose flushes cleanly. ", stream2Result);

        // 3. Split leading connection string (at line start and after quote), while C# Password property remains intact
        var connBuffer = new StreamingSecretRedactorBuffer(redactor);
        var connInput = "Password=leadLineSecret123;Server=db.local\nvar cs = \"Password=leadQuotedSecret456;Server=db.local\";\npublic string Password { get; set; } = string.Empty;\n";
        var connOut = new StringBuilder();
        for (int i = 0; i < connInput.Length; i += 3)
        {
            connOut.Append(connBuffer.Append(connInput.Substring(i, Math.Min(3, connInput.Length - i))));
        }
        connOut.Append(connBuffer.Flush());
        var connText = connOut.ToString();
        Assert.DoesNotContain("leadLineSecret123", connText, StringComparison.Ordinal);
        Assert.DoesNotContain("leadQuotedSecret456", connText, StringComparison.Ordinal);
        Assert.Contains("Password=[REDACTED];Server=db.local", connText, StringComparison.Ordinal);
        Assert.Contains("\"Password=[REDACTED];Server=db.local\"", connText, StringComparison.Ordinal);
        Assert.Contains("public string Password { get; set; } = string.Empty;", connText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InMemoryAgentActivityStreamer_PostToolCompletedLineStartEnvSecret_IsRedacted()
    {
        var streamer = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());
        var received = new List<AgentActivityEvent>();

        using var cts = new CancellationTokenSource();
        var consumeTask = Task.Run(async () =>
        {
            await foreach (var evt in streamer.SubscribeAsync(taskId: 19, cancellationToken: cts.Token))
            {
                received.Add(evt);
                if (evt.Kind == AgentActivityKind.TurnCompleted)
                {
                    break;
                }
            }
        });

        while (streamer.ActiveSubscriptionsCount == 0)
        {
            await Task.Delay(5);
        }

        // First delta lacks trailing newline; ToolCompleted flushes buffer; next delta starts at a new UI line with OPENAI_API_KEY
        await streamer.BroadcastAsync(new AgentActivityEvent("s19", 19, "impl", AgentActivityKind.MessageDelta, "Step 1", DateTime.UtcNow));
        await streamer.BroadcastAsync(new AgentActivityEvent("s19", 19, "impl", AgentActivityKind.ToolCompleted, "ok", DateTime.UtcNow));
        await streamer.BroadcastAsync(new AgentActivityEvent("s19", 19, "impl", AgentActivityKind.MessageDelta, "OPENAI_API_KEY = ", DateTime.UtcNow));
        await streamer.BroadcastAsync(new AgentActivityEvent("s19", 19, "impl", AgentActivityKind.MessageDelta, "postToolSecret987\n", DateTime.UtcNow));
        await streamer.BroadcastAsync(new AgentActivityEvent("s19", 19, "impl", AgentActivityKind.TurnCompleted, "done", DateTime.UtcNow));

        await consumeTask.WaitAsync(TimeSpan.FromSeconds(5));

        var streamed = string.Concat(received.Where(e => e.Kind == AgentActivityKind.MessageDelta).Select(e => e.Content));
        Assert.DoesNotContain("postToolSecret987", streamed, StringComparison.Ordinal);
        Assert.Contains("OPENAI_API_KEY = [REDACTED]", streamed, StringComparison.Ordinal);
    }
}
