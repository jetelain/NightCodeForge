using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

[Collection("WslEnvironment")]
public class WslMetadataServiceTests
{
    private static WslMetadataService CreateService(
        IProcessRunner runner,
        IOptions<ExecutionEnvironmentProviderOptions>? options = null,
        bool? isWindowsOverride = true,
        ILogger<WslMetadataService>? logger = null)
    {
        return new WslMetadataService(
            runner,
            options ?? Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride,
            logger ?? NullLogger<WslMetadataService>.Instance);
    }
    private class MockProcessRunner : IProcessRunner
    {
        public int CallCount { get; private set; }
        public List<(string FileName, string? Arguments, List<string>? ArgumentList)> Invocations { get; } = new();

        public Func<string, string, ProcessExecutionResult>? Handler { get; set; }

        public ProcessExecutionResult Run(ProcessStartSpec spec)
        {
            CallCount++;
            var list = spec.ArgumentList?.ToList();
            Invocations.Add((spec.FileName, spec.Arguments, list));

            if (Handler != null)
            {
                var args = spec.ArgumentList != null ? string.Join(" ", spec.ArgumentList) : (spec.Arguments ?? string.Empty);
                return Handler(spec.FileName, args);
            }

            return new ProcessExecutionResult(0, string.Empty, string.Empty);
        }

        public Task<ProcessExecutionResult> RunAsync(ProcessStartSpec spec, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Run(spec));
        }

        public Task<ProcessRawExecutionResult> RunRawAsync(ProcessStartSpec spec, CancellationToken cancellationToken = default)
        {
            var res = Run(spec);
            return Task.FromResult(new ProcessRawExecutionResult(res.ExitCode, System.Text.Encoding.UTF8.GetBytes(res.StandardOutput), res.StandardError));
        }

        public async IAsyncEnumerable<ProcessStreamChunk> RunStreamingAsync(ProcessStartSpec spec, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var res = Run(spec);
            yield return new ProcessStreamChunk(ProcessStreamKind.StandardOutput, res.StandardOutput);
            yield return new ProcessStreamChunk(ProcessStreamKind.Exit, string.Empty, res.ExitCode);
        }

        public IProcessStreamSession StartSession(ProcessStartSpec spec) => throw new NotImplementedException();
    }

    [Fact]
    public void GetDefaultDistributionName_ParsesDefaultDistroWithAsterisk()
    {
        // Arrange
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                var stdout = "  NAME            STATE           VERSION\n* Ubuntu-24.04    Running         2\n  docker-desktop  Running         2\n";
                return new ProcessExecutionResult(0, stdout, string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        // Act
        var distro = service.GetDefaultDistributionName();

        // Assert
        Assert.Equal("Ubuntu-24.04", distro);
        Assert.Equal(1, mockRunner.CallCount);
        Assert.Equal("wsl.exe", mockRunner.Invocations[0].FileName);
        Assert.Equal(new[] { "--list", "--verbose" }, mockRunner.Invocations[0].ArgumentList);
    }

    [Fact]
    public void GetDefaultDistributionName_HandlesUtf16NullBytesInOutput()
    {
        // Arrange
        var rawOutputWithNulls = "  N\0A\0M\0E\0             S\0T\0A\0T\0E\0           V\0E\0R\0S\0I\0O\0N\0\n" +
                                 " *   D\0e\0b\0i\0a\0n\0         R\0u\0n\0n\0i\0n\0g\0                   2\0  \n";

        // Remove null bytes as SystemProcessRunner.Sanitize does
        var sanitized = new string(rawOutputWithNulls.Where(c => c != '\0').ToArray());
        var parsed = WslMetadataService.ParseDefaultDistribution(sanitized);

        Assert.Equal("Debian", parsed);
    }

    [Fact]
    public void GetDefaultDistributionName_CachesResult_DoesNotCallProcessRunnerAgain()
    {
        // Arrange
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) => new ProcessExecutionResult(0, "  NAME    STATE\n* Ubuntu  Running\n", string.Empty)
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        // Act
        var first = service.GetDefaultDistributionName();
        var second = service.GetDefaultDistributionName();

        // Assert
        Assert.Equal("Ubuntu", first);
        Assert.Equal("Ubuntu", second);
        Assert.Equal(1, mockRunner.CallCount); // Cached! Only 1 execution
    }

    [Fact]
    public void GetDefaultDistributionName_WhenClearCacheCalled_RefetchesFromProcess()
    {
        // Arrange
        int call = 0;
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                call++;
                var distro = call == 1 ? "Ubuntu" : "Fedora";
                return new ProcessExecutionResult(0, $"* {distro} Running\n", string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        // Act & Assert
        Assert.Equal("Ubuntu", service.GetDefaultDistributionName());
        Assert.Equal(1, mockRunner.CallCount);

        service.ClearCache();

        Assert.Equal("Fedora", service.GetDefaultDistributionName());
        Assert.Equal(2, mockRunner.CallCount);
    }

    [Fact]
    public void GetDefaultUserName_ParsesOutputAndCaches()
    {
        // Arrange
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) => args.Contains("--list")
                ? new ProcessExecutionResult(0, "  NAME    STATE\n* Ubuntu  Running\n", string.Empty)
                : new ProcessExecutionResult(0, "gruearbre\n", string.Empty)
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        // Act
        var user1 = service.GetDefaultUserName();
        var user2 = service.GetDefaultUserName();

        // Assert
        Assert.Equal("gruearbre", user1);
        Assert.Equal("gruearbre", user2);
        Assert.Equal(2, mockRunner.CallCount);
        Assert.Equal("wsl.exe", mockRunner.Invocations[1].FileName);
        Assert.Equal(new[] { "-d", "Ubuntu", "--", "bash", "-c", "echo $USER" }, mockRunner.Invocations[1].ArgumentList);
    }

    [Fact]
    public void GetDefaultDistributionName_WhenProcessFails_FallsBackToConfiguredOrUbuntu()
    {
        // Arrange
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) => new ProcessExecutionResult(1, string.Empty, "WSL not found")
        };

        var options = Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "ArchLinux" });
        var service = CreateService(mockRunner, options: options, isWindowsOverride: true);

        // Act
        var distro = service.GetDefaultDistributionName();

        // Assert
        Assert.Equal("ArchLinux", distro);
    }

    [Fact]
    public void GetDefaultUserName_WhenProcessFails_FallsBackToHostUserOrUser()
    {
        // Arrange
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) => new ProcessExecutionResult(1, string.Empty, "Error")
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        // Act
        var user = service.GetDefaultUserName();

        // Assert
        var expected = !string.IsNullOrWhiteSpace(Environment.UserName)
            ? Environment.UserName.ToLowerInvariant()
            : "user";
        Assert.Equal(expected, user);
    }

    [Fact]
    public void GetDefaultUserName_WhenFirstCallTimesOut_DoesNotCacheFallbackAndSucceedsOnRetry()
    {
        // Arrange
        var attempt = 0;
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    return new ProcessExecutionResult(124, string.Empty, "Process timed out after 15s.");
                }
                return new ProcessExecutionResult(0, "gruearbre\n", string.Empty);
            }
        };

        var options = Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "Ubuntu" });
        var service = CreateService(mockRunner, options: options, isWindowsOverride: true);

        // Act
        var fallbackUser = service.GetDefaultUserName();
        var recoveredUser = service.GetDefaultUserName();
        var cachedUser = service.GetDefaultUserName();

        // Assert
        var expectedFallback = !string.IsNullOrWhiteSpace(Environment.UserName)
            ? Environment.UserName.ToLowerInvariant()
            : "user";
        Assert.Equal(expectedFallback, fallbackUser);
        Assert.Equal("gruearbre", recoveredUser);
        Assert.Equal("gruearbre", cachedUser);
        Assert.Equal(2, mockRunner.CallCount);
    }

    [Fact]
    public void GetDefaultDistributionName_WhenFirstCallTimesOut_DoesNotCacheFallbackAndSucceedsOnRetry()
    {
        // Arrange
        var attempt = 0;
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    return new ProcessExecutionResult(124, string.Empty, "Process timed out after 15s.");
                }
                return new ProcessExecutionResult(0, "  NAME    STATE\n* Debian  Running\n", string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        // Act
        var fallbackDistro = service.GetDefaultDistributionName();
        var recoveredDistro = service.GetDefaultDistributionName();
        var cachedDistro = service.GetDefaultDistributionName();

        // Assert
        Assert.Equal("Ubuntu", fallbackDistro);
        Assert.Equal("Debian", recoveredDistro);
        Assert.Equal("Debian", cachedDistro);
        Assert.Equal(2, mockRunner.CallCount);
    }

    [Fact]
    public void GetDefaultDistributionName_EnvironmentVariableOverride_TakesPrecedenceWithoutProcessCall()
    {
        var envVarName = "NCF_WSL_DISTRIBUTION";
        var previous = Environment.GetEnvironmentVariable(envVarName);

        try
        {
            Environment.SetEnvironmentVariable(envVarName, "CustomDistroOverride");

            var mockRunner = new MockProcessRunner();
            var service = CreateService(mockRunner, isWindowsOverride: true);

            var distro = service.GetDefaultDistributionName();

            Assert.Equal("CustomDistroOverride", distro);
            Assert.Equal(0, mockRunner.CallCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVarName, previous);
        }
    }

    [Theory]
    [InlineData("Windows Subsystem for Linux has no installed distributions.\nDistributions can be installed by visiting the Microsoft Store:\nhttps://aka.ms/wslstore")]
    [InlineData("Sous-système Windows pour Linux n'a aucune distribution installée.\nLes distributions peuvent être installées à partir du Microsoft Store :\nhttps://aka.ms/wslstore")]
    public void ParseDefaultDistribution_NoInstalledDistributionsMessage_ReturnsNull(string output)
    {
        Assert.Null(WslMetadataService.ParseDefaultDistribution(output));
    }

    [Fact]
    public void ParseDefaultDistribution_FrenchMultiWordState_ReturnsDistroName()
    {
        const string output = "  NOM              ÉTAT                    VERSION\n* Ubuntu-24.04     En cours d'exécution    2\n";
        Assert.Equal("Ubuntu-24.04", WslMetadataService.ParseDefaultDistribution(output));
    }

    [Fact]
    public void GetDefaultDistributionName_WhenWslExecutableIsBlank_FallsBackToWslExe()
    {
        var previousEnv = Environment.GetEnvironmentVariable("NCF_WSL_DISTRIBUTION");
        try
        {
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", null);
            var mockRunner = new MockProcessRunner
            {
                Handler = (_, _) => new ProcessExecutionResult(0, "* Debian Running 2\n", string.Empty)
            };

            var service = CreateService(
                mockRunner,
                options: Options.Create(new ExecutionEnvironmentProviderOptions { WslExecutable = "   " }),
                isWindowsOverride: true);

            var distro = service.GetDefaultDistributionName();

            Assert.Equal("Debian", distro);
            Assert.Equal("wsl.exe", mockRunner.Invocations[0].FileName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", previousEnv);
        }
    }

    [Fact]
    public void ProbeEnvironment_WhenSuccess_ReturnsDefaultAndAllAvailableDistributions()
    {
        var previousEnv = Environment.GetEnvironmentVariable("NCF_WSL_DISTRIBUTION");
        try
        {
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", null);
            var mockRunner = new MockProcessRunner
            {
                Handler = (_, _) => new ProcessExecutionResult(
                    0,
                    "  NAME            STATE           VERSION\n  Debian          Stopped         2\n* Ubuntu-24.04    Running         2\n  docker-desktop  Running         2\n",
                    string.Empty)
            };

            var service = CreateService(mockRunner, isWindowsOverride: true);
            var probe = service.ProbeEnvironment();

            Assert.True(probe.IsAvailable);
            Assert.Equal("Ubuntu-24.04", probe.DefaultDistribution);
            Assert.Equal(["Debian", "Ubuntu-24.04"], probe.AvailableDistributions);
            Assert.Null(probe.ErrorMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", previousEnv);
        }
    }

    [Fact]
    public void ProbeEnvironment_WhenWslFailsOrNoDistrosInstalled_SurfacesErrorWithoutFabricatingUbuntu()
    {
        var previousEnv = Environment.GetEnvironmentVariable("NCF_WSL_DISTRIBUTION");
        try
        {
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", null);

            // 1. Non-zero exit code
            var failRunner = new MockProcessRunner
            {
                Handler = (_, _) => new ProcessExecutionResult(1, string.Empty, "WSL2 virtualization is not enabled.")
            };
            var failProbe = CreateService(failRunner, isWindowsOverride: true).ProbeEnvironment();
            Assert.False(failProbe.IsAvailable);
            Assert.Null(failProbe.DefaultDistribution);
            Assert.Empty(failProbe.AvailableDistributions);
            Assert.Contains("WSL2 virtualization is not enabled", failProbe.ErrorMessage);

            // 2. No installed distributions
            var emptyRunner = new MockProcessRunner
            {
                Handler = (_, _) => new ProcessExecutionResult(0, "Windows Subsystem for Linux has no installed distributions.\n", string.Empty)
            };
            var emptyProbe = CreateService(emptyRunner, isWindowsOverride: true).ProbeEnvironment();
            Assert.False(emptyProbe.IsAvailable);
            Assert.Null(emptyProbe.DefaultDistribution);
            Assert.Contains("wsl --install", emptyProbe.ErrorMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", previousEnv);
        }
    }
}
