using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;
using Xunit;
using Xunit.Abstractions;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class HostSdkDiscoveryServiceTests
{
    private readonly ITestOutputHelper? _output;

    public HostSdkDiscoveryServiceTests(ITestOutputHelper? output = null)
    {
        _output = output;
    }
    private static HostSdkDiscoveryService CreateService(
        IProcessRunner runner,
        IWslMetadataService? wslMetadataService = null,
        IOptions<ExecutionEnvironmentProviderOptions>? options = null,
        bool? isWindowsOverride = null,
        ILogger<HostSdkDiscoveryService>? logger = null)
    {
        return new HostSdkDiscoveryService(
            runner,
            wslMetadataService ?? new Mock<IWslMetadataService>().Object,
            options ?? Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride,
            logger ?? NullLogger<HostSdkDiscoveryService>.Instance);
    }
    private class MockProcessRunner : IProcessRunner
    {
        public int CallCount { get; private set; }
        public List<(string FileName, string? Arguments, List<string>? ArgumentList)> Invocations { get; } = new();
        public List<ProcessStartSpec> Specs { get; } = new();
        public Func<string, string, ProcessExecutionResult>? Handler { get; set; }

        public ProcessExecutionResult Run(ProcessStartSpec spec)
        {
            CallCount++;
            var list = spec.ArgumentList?.ToList();
            Invocations.Add((spec.FileName, spec.Arguments, list));
            Specs.Add(spec);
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
    public void ParseDiscoveryOutput_ParsesEnvVarsAndWhichCommandsAndDirs()
    {
        var sampleOutput = @"
---ENV---
ANDROID_HOME=/home/user/Android/Sdk
JAVA_HOME=/usr/lib/jvm/java-17-openjdk-amd64
DOTNET_ROOT=/usr/share/dotnet
GOROOT=/usr/local/go
CARGO_HOME=/home/user/.cargo
---CMD---
dotnet=/usr/bin/dotnet=/usr/lib/dotnet/dotnet
node=/usr/bin/node=/usr/bin/node
java=/usr/bin/java=/usr/lib/jvm/java-17-openjdk-amd64/bin/java
go=/usr/bin/go=/usr/local/go/bin/go
cargo=/usr/bin/cargo=/home/user/.cargo/bin/cargo
adb=/usr/bin/adb=/home/user/Android/Sdk/platform-tools/adb
---DIR---
/usr/lib/dotnet
/usr/share/dotnet
/etc/ssl/certs
/etc/java-17-openjdk
/usr/lib/x86_64-linux-gnu
";

        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(sampleOutput);

        // Env vars
        Assert.Equal("/home/user/Android/Sdk", details.EnvironmentVariables["ANDROID_HOME"]);
        Assert.Equal("/usr/lib/jvm/java-17-openjdk-amd64", details.EnvironmentVariables["JAVA_HOME"]);
        Assert.Equal("/usr/local/go", details.EnvironmentVariables["GOROOT"]);

        // Commands
        Assert.Equal("/usr/bin/dotnet", details.CommandPaths["dotnet"]);
        Assert.Equal("/usr/bin/java", details.CommandPaths["java"]);
        Assert.Equal("/usr/bin/go", details.CommandPaths["go"]);

        // Mount paths: must contain derived and discovered paths
        Assert.Contains("/home/user/Android/Sdk", details.MountPaths);
        Assert.Contains("/usr/lib/jvm/java-17-openjdk-amd64", details.MountPaths);
        Assert.Contains("/usr/lib/dotnet", details.MountPaths);
        Assert.Contains("/usr/share/dotnet", details.MountPaths);
        Assert.Contains("/usr/local/go", details.MountPaths);
        Assert.Contains("/home/user/.cargo", details.MountPaths);
        Assert.Contains("/etc/ssl/certs", details.MountPaths);
        Assert.Contains("/etc/java-17-openjdk", details.MountPaths);
        Assert.DoesNotContain("/usr/lib/x86_64-linux-gnu", details.MountPaths);

        // Crucial safety check: system roots and multiarch shared libs must NEVER be included
        Assert.DoesNotContain("/usr", details.MountPaths);
        Assert.DoesNotContain("/usr/bin", details.MountPaths);
        Assert.DoesNotContain("/", details.MountPaths);
    }

    [Fact]
    public void ParseDiscoveryOutput_ExcludesSystemRoots()
    {
        var sampleOutput = @"
---CMD---
node=/usr/bin/node=/usr/bin/node
python3=/usr/bin/python3=/usr/bin/python3.12
---DIR---
/usr
/usr/bin
/usr/lib
/etc
/bin
";

        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(sampleOutput);

        Assert.DoesNotContain("/usr", details.MountPaths);
        Assert.DoesNotContain("/usr/bin", details.MountPaths);
        Assert.DoesNotContain("/usr/lib", details.MountPaths);
        Assert.DoesNotContain("/etc", details.MountPaths);
        Assert.DoesNotContain("/bin", details.MountPaths);
    }

    [Fact]
    public void ParseDiscoveryOutput_EmptyOutput_ReturnsDefaultSdkMountPaths()
    {
        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(string.Empty);

        Assert.NotNull(details);
        Assert.Equal(ContainerExecutorOptions.DefaultSdkMountPaths, details.MountPaths);
    }

    [Fact]
    public void DiscoverSdkMountPaths_WindowsWsl_InvokesWslAndCachesResult()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                var stdout = @"
---ENV---
JAVA_HOME=/usr/lib/jvm/java-17-openjdk-amd64
---CMD---
dotnet=/usr/bin/dotnet=/usr/lib/dotnet/dotnet
---DIR---
/usr/lib/dotnet
/etc/ssl/certs
";
                return new ProcessExecutionResult(0, stdout, string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        // First call: executes process runner
        var paths1 = service.DiscoverSdkMountPaths("Ubuntu");
        Assert.Equal(1, mockRunner.CallCount);
        Assert.Contains("/usr/lib/dotnet", paths1);
        Assert.Contains("/etc/ssl/certs", paths1);
        Assert.Equal("wsl.exe", mockRunner.Invocations[0].FileName);
        Assert.Equal("-d", mockRunner.Invocations[0].ArgumentList![0]);
        Assert.Equal("Ubuntu", mockRunner.Invocations[0].ArgumentList![1]);

        // Second call: returns cached result without running process again
        var paths2 = service.DiscoverSdkMountPaths("Ubuntu");
        Assert.Equal(1, mockRunner.CallCount);
        Assert.Equal(paths1, paths2);
    }

    [Fact]
    public void DiscoverSdkMountPaths_BareHost_InvokesBashAndCachesResult()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                var stdout = @"
---ENV---
JAVA_HOME=/opt/jdk-21
---DIR---
/etc/ssl/certs
";
                return new ProcessExecutionResult(0, stdout, string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: false);

        var paths1 = service.DiscoverSdkMountPaths();
        Assert.Equal(1, mockRunner.CallCount);
        Assert.Equal("bash", mockRunner.Invocations[0].FileName);
        Assert.Contains("/opt/jdk-21", paths1);

        // Cached call
        var paths2 = service.DiscoverSdkMountPaths();
        Assert.Equal(1, mockRunner.CallCount);
        Assert.Same(paths1, paths2);
    }

    [Fact]
    public void ClearCache_ForcesReEvaluationOnNextCall()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                var stdout = @"
---DIR---
/usr/lib/dotnet
";
                return new ProcessExecutionResult(0, stdout, string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        service.DiscoverSdkMountPaths("Ubuntu");
        Assert.Equal(1, mockRunner.CallCount);

        service.ClearCache();

        service.DiscoverSdkMountPaths("Ubuntu");
        Assert.Equal(2, mockRunner.CallCount);
    }

    [Fact]
    public async Task DiscoverSdkMountPathsAsync_ReturnsSameResultsAsSync()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                var stdout = @"
---ENV---
ANDROID_HOME=/opt/android-sdk
---DIR---
/etc/ssl/certs
";
                return new ProcessExecutionResult(0, stdout, string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: false);

        var paths = await service.DiscoverSdkMountPathsAsync();
        Assert.Equal(1, mockRunner.CallCount);
        Assert.Contains("/opt/android-sdk", paths);
        Assert.Contains("/etc/ssl/certs", paths);
    }

    [Fact]
    public void DiscoverSdkMountPaths_ProcessFails_FallsBackToDefaultsWithoutCrashing()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) => new ProcessExecutionResult(1, string.Empty, "Command failed")
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        var paths = service.DiscoverSdkMountPaths("Ubuntu");

        Assert.NotNull(paths);
        Assert.Equal(ContainerExecutorOptions.DefaultSdkMountPaths, paths);
    }

    [Fact]
    public void AdditionalSdkMountPaths_ConfiguredInOptions_AppendedToResults()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                var stdout = @"
---DIR---
/usr/lib/dotnet
";
                return new ProcessExecutionResult(0, stdout, string.Empty);
            }
        };

        var options = Options.Create(new ExecutionEnvironmentProviderOptions
        {
            AdditionalSdkMountPaths = new List<string> { "/opt/custom-sdk" }
        });

        var service = CreateService(mockRunner, options: options, isWindowsOverride: false);

        var paths = service.DiscoverSdkMountPaths();

        Assert.Contains("/usr/lib/dotnet", paths);
        Assert.Contains("/opt/custom-sdk", paths);
    }

    [Fact]
    public void EnvironmentVariableOverride_PrependsPathsToResults()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (file, args) =>
            {
                var stdout = @"
---DIR---
/usr/lib/dotnet
";
                return new ProcessExecutionResult(0, stdout, string.Empty);
            }
        };

        var prev = Environment.GetEnvironmentVariable("NCF_SDK_MOUNT_PATHS");
        try
        {
            Environment.SetEnvironmentVariable("NCF_SDK_MOUNT_PATHS", "/custom/env/sdk1:/custom/env/sdk2");
            var service = CreateService(mockRunner, isWindowsOverride: false);

            var paths = service.DiscoverSdkMountPaths();

            Assert.Contains("/custom/env/sdk1", paths);
            Assert.Contains("/custom/env/sdk2", paths);
            Assert.Contains("/usr/lib/dotnet", paths);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NCF_SDK_MOUNT_PATHS", prev);
        }
    }

    [Fact]
    public void ProbeScript_SourcesBashrcAndPrependsUserToolDirectories()
    {
        var script = HostSdkDiscoveryService.ProbeScript;

        Assert.Contains(".bashrc", script);
        Assert.Contains(".profile", script);
        Assert.Contains(".dotnet/tools", script);
        Assert.Contains(".cargo/bin", script);
        Assert.Contains(".rustup", script);
        Assert.Contains("csnav", script);
        Assert.Contains("codecondenser", script);
        Assert.Contains("mdfetch", script);
        Assert.Contains("/etc/java-*", script);
        Assert.Contains("/etc/fonts", script);
        Assert.Contains("/usr/share/fonts", script);
    }

    [Fact]
    public void ParseDiscoveryOutput_ParsesCompanionToolsAndCustomToolPaths()
    {
        var output = @"
---CMD---
dotnet=/usr/bin/dotnet=/usr/lib/dotnet/dotnet
csnav=/home/user/.dotnet/tools/csnav=/home/user/.dotnet/tools/csnav
codecondenser=/home/user/.dotnet/tools/codecondenser=/home/user/.dotnet/tools/codecondenser
mdfetch=/home/user/.dotnet/tools/mdfetch=/home/user/.dotnet/tools/mdfetch
---DIR---
/usr/lib/dotnet
/home/user/.dotnet
";
        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(output);

        Assert.Equal("/home/user/.dotnet/tools/csnav", details.CommandPaths["csnav"]);
        Assert.Equal("/home/user/.dotnet/tools/codecondenser", details.CommandPaths["codecondenser"]);
        Assert.Equal("/home/user/.dotnet/tools/mdfetch", details.CommandPaths["mdfetch"]);
        Assert.Contains("/home/user/.dotnet", details.MountPaths);
    }

    [Fact]
    public void DeriveSdkRootFromBinary_ExtractsAndroidSdkRootFromCmdlineToolsAndExcludesSnapd()
    {
        var androidRoot = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "sdkmanager",
            "/home/user/android-sdk/cmdline-tools/latest/bin/sdkmanager");
        Assert.Equal("/home/user/android-sdk", androidRoot);

        var snapd = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "node",
            "/usr/lib/snapd/snap-confine");
        Assert.Null(snapd);

        var npmUsrShare = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "npm",
            "/usr/share/nodejs/npm/bin/npm-cli.js");
        Assert.Null(npmUsrShare);

        var nodeUsrBin = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "node",
            "/usr/bin/node");
        Assert.Null(nodeUsrBin);

        var nvmNode = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "node",
            "/home/user/.nvm/versions/node/v20.10.0/bin/node");
        Assert.Equal("/home/user/.nvm/versions/node/v20.10.0", nvmNode);

        var nvmNpm = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "npm",
            "/home/user/.nvm/versions/node/v20.10.0/lib/node_modules/npm/bin/npm-cli.js");
        Assert.Equal("/home/user/.nvm/versions/node/v20.10.0", nvmNpm);

        var npmUsrLibNodeModules = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "npm",
            "/usr/lib/node_modules/npm/bin/npm-cli.js");
        Assert.Null(npmUsrLibNodeModules);

        var npmUsrLocalLibNodeModules = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "npm",
            "/usr/local/lib/node_modules/npm/bin/npm-cli.js");
        Assert.Null(npmUsrLocalLibNodeModules);

        var optBin = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "tool",
            "/opt/bin/tool");
        Assert.Null(optBin);

        var excludedAndroidParent = HostSdkDiscoveryService.DeriveSdkRootFromBinary(
            "sdkmanager",
            "/usr/cmdline-tools/latest/bin/sdkmanager");
        Assert.Null(excludedAndroidParent);
    }

    [Fact]
    public void ParseDiscoveryOutput_WhenNodeAndNpmInUsrBinOrUsrShareNodejs_CapturesCommandsButExcludesFromMountPaths()
    {
        var output = @"
---CMD---
node=/usr/bin/node=/usr/bin/node
npm=/usr/bin/npm=/usr/share/nodejs/npm/bin/npm-cli.js
dotnet=/usr/bin/dotnet=/usr/lib/dotnet/dotnet
---DIR---
/usr/lib/dotnet
/usr/share/dotnet
/usr/share/nodejs/npm
/usr/lib/nodejs
/usr/lib/node_modules/npm
/usr/local/lib/node_modules/npm
/usr/share
";
        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(output);

        Assert.Equal("/usr/bin/node", details.CommandPaths["node"]);
        Assert.Equal("/usr/bin/npm", details.CommandPaths["npm"]);
        Assert.Equal("/usr/bin/dotnet", details.CommandPaths["dotnet"]);

        Assert.Contains("/usr/lib/dotnet", details.MountPaths);
        Assert.Contains("/usr/share/dotnet", details.MountPaths);

        Assert.DoesNotContain("/usr/share/nodejs/npm", details.MountPaths);
        Assert.DoesNotContain("/usr/share/nodejs", details.MountPaths);
        Assert.DoesNotContain("/usr/lib/nodejs", details.MountPaths);
        Assert.DoesNotContain("/usr/lib/node_modules/npm", details.MountPaths);
        Assert.DoesNotContain("/usr/local/lib/node_modules/npm", details.MountPaths);
        Assert.DoesNotContain("/usr/share", details.MountPaths);
        Assert.DoesNotContain("/usr/bin", details.MountPaths);
    }

    [Fact]
    public void ParseDiscoveryOutput_WhenNvmNodeAndNpmPresent_DeduplicatesToSingleNvmNodeRoot()
    {
        var output = @"
---CMD---
node=/home/user/.nvm/versions/node/v20.10.0/bin/node=/home/user/.nvm/versions/node/v20.10.0/bin/node
npm=/home/user/.nvm/versions/node/v20.10.0/bin/npm=/home/user/.nvm/versions/node/v20.10.0/lib/node_modules/npm/bin/npm-cli.js
";
        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(output);

        Assert.Contains("/home/user/.nvm/versions/node/v20.10.0", details.MountPaths);
        Assert.DoesNotContain("/home/user/.nvm/versions/node/v20.10.0/lib/node_modules/npm", details.MountPaths);
    }

    [Fact]
    public async Task DiscoverSdkDetailsAsync_UsesDefaultDiscoveryTimeoutSeconds()
    {
        var mockRunner = new MockProcessRunner
        {
            Handler = (_, _) => new ProcessExecutionResult(0, "---DIR---\n/usr/lib/dotnet\n", string.Empty)
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        await service.DiscoverSdkDetailsAsync("Ubuntu");

        var spec = Assert.Single(mockRunner.Specs);
        Assert.Equal(HostSdkDiscoveryService.DefaultDiscoveryTimeoutSeconds, spec.TimeoutSeconds);
    }

    [Fact]
    public async Task DiscoverSdkDetailsAsync_ProcessFails_DoesNotCacheTransientFallback()
    {
        var attempt = 0;
        var mockRunner = new MockProcessRunner
        {
            Handler = (_, _) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    return new ProcessExecutionResult(1, string.Empty, "Timed out waiting for WSL");
                }

                return new ProcessExecutionResult(
                    0,
                    "---CMD---\ncargo=/home/user/.cargo/bin/cargo=/home/user/.rustup/toolchains/stable/bin/cargo\n---DIR---\n/home/user/.cargo\n/home/user/.rustup\n",
                    string.Empty);
            }
        };

        var service = CreateService(mockRunner, isWindowsOverride: true);

        var first = await service.DiscoverSdkDetailsAsync("Ubuntu");
        Assert.Empty(first.CommandPaths);
        Assert.Equal(ContainerExecutorOptions.DefaultSdkMountPaths, first.MountPaths);
        Assert.Equal(1, mockRunner.CallCount);

        var second = await service.DiscoverSdkDetailsAsync("Ubuntu");
        Assert.Equal(2, mockRunner.CallCount);
        Assert.Equal("/home/user/.cargo/bin/cargo", second.CommandPaths["cargo"]);
        Assert.Contains("/home/user/.rustup", second.MountPaths);

        // Subsequent call should now hit the cache for the successful discovery
        var third = await service.DiscoverSdkDetailsAsync("Ubuntu");
        Assert.Equal(2, mockRunner.CallCount);
        Assert.Equal("/home/user/.cargo/bin/cargo", third.CommandPaths["cargo"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void DiscoverSdkDetails_LiveRealExecution_OutputsRealProbeResult()
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            return;

        var runner = new NightCodeForge.Core.Execution.SystemProcessRunner();
        var wslMeta = new WslMetadataService(runner, Options.Create(new ExecutionEnvironmentProviderOptions()), NullLogger<WslMetadataService>.Instance);
        var service = new HostSdkDiscoveryService(runner, wslMeta, Options.Create(new ExecutionEnvironmentProviderOptions()), NullLogger<HostSdkDiscoveryService>.Instance);

        var details = service.DiscoverSdkDetails();
        Assert.NotNull(details);
        if (details.MountPaths.Count == 0 && details.CommandPaths.Count == 0)
        {
            // WSL not installed or not running in this test environment
            return;
        }

        Assert.NotEmpty(details.MountPaths);

        _output?.WriteLine($"MountPaths count: {details.MountPaths.Count}");
        foreach (var m in details.MountPaths)
        {
            _output?.WriteLine($"  Mount: {m}");
        }

        _output?.WriteLine($"CommandPaths count: {details.CommandPaths.Count}");
        foreach (var (k, v) in details.CommandPaths)
        {
            _output?.WriteLine($"  Cmd: {k} => {v}");
        }
    }

    [Fact]
    public void ProbeScript_ChecksNonEmptyJvmAndAndroidSdkSubdirectoriesBeforeEmitting()
    {
        Assert.Contains("elif [ \"$d\" = \"/usr/lib/jvm\" ]; then", HostSdkDiscoveryService.ProbeScript, StringComparison.Ordinal);
        Assert.Contains("[ -n \"$(ls -A \"$d\" 2>/dev/null)\" ] && echo \"$d\"", HostSdkDiscoveryService.ProbeScript, StringComparison.Ordinal);
        Assert.Contains("[ -d \"$d/platforms\" ] || [ -d \"$d/platform-tools\" ] || [ -d \"$d/cmdline-tools\" ] || [ -d \"$d/build-tools\" ]", HostSdkDiscoveryService.ProbeScript, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveMountableJavaHome_PrefersEnvThenCommandThenSpecificJdkMount()
    {
        var envPreferred = new HostSdkDiscoveryDetails(
            MountPaths: ["/usr/lib/jvm", "/opt/jdk-17"],
            EnvironmentVariables: new Dictionary<string, string> { ["JAVA_HOME"] = "/usr/lib/jvm/default-java" },
            CommandPaths: new Dictionary<string, string> { ["java"] = "/usr/lib/jvm/java-17-openjdk-amd64/bin/java" });
        Assert.Equal("/usr/lib/jvm/default-java", HostSdkDiscoveryService.ResolveMountableJavaHome(envPreferred));

        var cmdFallback = new HostSdkDiscoveryDetails(
            MountPaths: ["/usr/lib/jvm"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string> { ["javac"] = "/usr/lib/jvm/java-21-openjdk-amd64/bin/javac" });
        Assert.Equal("/usr/lib/jvm/java-21-openjdk-amd64", HostSdkDiscoveryService.ResolveMountableJavaHome(cmdFallback));

        var mountFallback = new HostSdkDiscoveryDetails(
            MountPaths: ["/etc/ssl/certs", "/usr/lib/jvm/java-21-openjdk-amd64"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string>());
        Assert.Equal("/usr/lib/jvm/java-21-openjdk-amd64", HostSdkDiscoveryService.ResolveMountableJavaHome(mountFallback));

        var bareJvmOnly = new HostSdkDiscoveryDetails(
            MountPaths: ["/usr/lib/jvm"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string>());
        Assert.Null(HostSdkDiscoveryService.ResolveMountableJavaHome(bareJvmOnly));

        var unmountedEnv = new HostSdkDiscoveryDetails(
            MountPaths: ["/etc/ssl/certs"],
            EnvironmentVariables: new Dictionary<string, string> { ["JAVA_HOME"] = "/usr/lib/jvm/default-java" },
            CommandPaths: new Dictionary<string, string>());
        Assert.Null(HostSdkDiscoveryService.ResolveMountableJavaHome(unmountedEnv));
    }

    [Fact]
    public void ResolveMountableAndroidHome_PrefersEnvThenCommandThenAndroidMount()
    {
        var envPreferred = new HostSdkDiscoveryDetails(
            MountPaths: ["/opt/android-sdk"],
            EnvironmentVariables: new Dictionary<string, string>
            {
                ["ANDROID_HOME"] = "/opt/android-sdk/",
                ["ANDROID_SDK_ROOT"] = "/home/user/Android/Sdk"
            },
            CommandPaths: new Dictionary<string, string>());
        Assert.Equal("/opt/android-sdk", HostSdkDiscoveryService.ResolveMountableAndroidHome(envPreferred));

        var sdkRootEnvFallback = new HostSdkDiscoveryDetails(
            MountPaths: ["/home/user/Android/Sdk"],
            EnvironmentVariables: new Dictionary<string, string> { ["ANDROID_SDK_ROOT"] = "/home/user/Android/Sdk" },
            CommandPaths: new Dictionary<string, string>());
        Assert.Equal("/home/user/Android/Sdk", HostSdkDiscoveryService.ResolveMountableAndroidHome(sdkRootEnvFallback));

        var cmdFallback = new HostSdkDiscoveryDetails(
            MountPaths: ["/opt/android-sdk"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string> { ["sdkmanager"] = "/opt/android-sdk/cmdline-tools/latest/bin/sdkmanager" });
        Assert.Equal("/opt/android-sdk", HostSdkDiscoveryService.ResolveMountableAndroidHome(cmdFallback));

        var mountFallback = new HostSdkDiscoveryDetails(
            MountPaths: ["/etc/ssl/certs", "/opt/android-sdk"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string>());
        Assert.Equal("/opt/android-sdk", HostSdkDiscoveryService.ResolveMountableAndroidHome(mountFallback));

        var unmounted = new HostSdkDiscoveryDetails(
            MountPaths: ["/etc/ssl/certs"],
            EnvironmentVariables: new Dictionary<string, string> { ["ANDROID_HOME"] = "/opt/android-sdk" },
            CommandPaths: new Dictionary<string, string> { ["adb"] = "/opt/android-sdk/platform-tools/adb" });
        Assert.Null(HostSdkDiscoveryService.ResolveMountableAndroidHome(unmounted));
    }

    [Fact]
    public void ResolveMountableJavaHome_IgnoresEtcConfigDirsAndBareJvmRoot()
    {
        var configDirOnly = new HostSdkDiscoveryDetails(
            MountPaths: ["/etc/ssl/certs", "/etc/java-21-openjdk", "/usr/lib/jvm"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string>());
        Assert.Null(HostSdkDiscoveryService.ResolveMountableJavaHome(configDirOnly));

        var bareJvmEnvAndEtcEnv = new HostSdkDiscoveryDetails(
            MountPaths: ["/etc/java-21-openjdk", "/usr/lib/jvm"],
            EnvironmentVariables: new Dictionary<string, string> { ["JAVA_HOME"] = "/usr/lib/jvm" },
            CommandPaths: new Dictionary<string, string>());
        Assert.Null(HostSdkDiscoveryService.ResolveMountableJavaHome(bareJvmEnvAndEtcEnv));

        var etcJavaHomeEnv = new HostSdkDiscoveryDetails(
            MountPaths: ["/etc/java-21-openjdk"],
            EnvironmentVariables: new Dictionary<string, string> { ["JAVA_HOME"] = "/etc/java-21-openjdk" },
            CommandPaths: new Dictionary<string, string>());
        Assert.Null(HostSdkDiscoveryService.ResolveMountableJavaHome(etcJavaHomeEnv));
    }

    [Fact]
    public void ParseDiscoveryOutput_SymlinkedJavaAndAndroidBinaries_ResolvesCanonicalHomesWithoutChangingCommandPaths()
    {
        const string probeOutput = """
            ---CMD---
            java=/usr/bin/java=/opt/temurin-21/bin/java
            javac=/usr/bin/javac=/opt/temurin-21/bin/javac
            adb=/usr/bin/adb=/opt/custom-android/platform-tools/adb
            ---DIR---
            /opt/temurin-21
            /opt/custom-android
            /etc/java-21-openjdk
            """;

        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(probeOutput);

        Assert.Equal("/usr/bin/java", details.CommandPaths["java"]);
        Assert.Equal("/usr/bin/javac", details.CommandPaths["javac"]);
        Assert.Equal("/usr/bin/adb", details.CommandPaths["adb"]);
        Assert.NotNull(details.ResolvedCommandPaths);
        Assert.Equal("/opt/temurin-21/bin/java", details.ResolvedCommandPaths["java"]);
        Assert.Equal("/opt/temurin-21/bin/javac", details.ResolvedCommandPaths["javac"]);
        Assert.Equal("/opt/custom-android/platform-tools/adb", details.ResolvedCommandPaths["adb"]);

        Assert.Equal("/opt/temurin-21", HostSdkDiscoveryService.ResolveMountableJavaHome(details));
        Assert.Equal("/opt/custom-android", HostSdkDiscoveryService.ResolveMountableAndroidHome(details));
    }

    [Fact]
    public void ResolveMountableJavaHome_PrefersJavacOverJreJavaBinary()
    {
        const string jdk8ProbeOutput = """
            ---CMD---
            java=/usr/bin/java=/usr/lib/jvm/java-8-openjdk-amd64/jre/bin/java
            javac=/usr/bin/javac=/usr/lib/jvm/java-8-openjdk-amd64/bin/javac
            ---DIR---
            /usr/lib/jvm
            /etc/java-8-openjdk
            """;

        var details = HostSdkDiscoveryService.ParseDiscoveryOutput(jdk8ProbeOutput);

        Assert.Equal("/usr/lib/jvm/java-8-openjdk-amd64", HostSdkDiscoveryService.ResolveMountableJavaHome(details));
    }

    [Fact]
    public void DeriveSdkRootFromBinary_AndResolveMountableAndroidHome_HandleVersionedAndLegacyCmdlineToolsAndIgnoreWrappers()
    {
        Assert.Equal(
            "/opt/android-sdk",
            HostSdkDiscoveryService.DeriveSdkRootFromBinary("sdkmanager", "/opt/android-sdk/cmdline-tools/11.0/bin/sdkmanager"));
        Assert.Equal(
            "/opt/android-sdk",
            HostSdkDiscoveryService.DeriveSdkRootFromBinary("sdkmanager", "/opt/android-sdk/tools/bin/sdkmanager"));

        var versionedCmdlineTools = new HostSdkDiscoveryDetails(
            MountPaths: ["/opt/android-sdk"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string> { ["sdkmanager"] = "/usr/local/bin/sdkmanager" },
            ResolvedCommandPaths: new Dictionary<string, string> { ["sdkmanager"] = "/opt/android-sdk/cmdline-tools/11.0/bin/sdkmanager" });
        Assert.Equal("/opt/android-sdk", HostSdkDiscoveryService.ResolveMountableAndroidHome(versionedCmdlineTools));

        var wrapperOnly = new HostSdkDiscoveryDetails(
            MountPaths: ["/home/user", "/home/user/.local"],
            EnvironmentVariables: new Dictionary<string, string>(),
            CommandPaths: new Dictionary<string, string>
            {
                ["adb"] = "/home/user/.local/bin/adb",
                ["sdkmanager"] = "/home/user/bin/sdkmanager"
            });
        Assert.Null(HostSdkDiscoveryService.ResolveMountableAndroidHome(wrapperOnly));
    }
}
