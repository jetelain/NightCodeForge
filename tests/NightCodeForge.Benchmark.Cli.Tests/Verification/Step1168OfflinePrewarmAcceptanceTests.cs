using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Benchmark.Cli.Verification;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Benchmark.Cli.Tests.Verification;

[Trait("Category", "Acceptance")]
public sealed class Step1168OfflinePrewarmAcceptanceTests : IDisposable
{
    private readonly string _testRoot;
    private readonly bool _useWsl;
    private readonly List<string> _containersToCleanup = new();

    public Step1168OfflinePrewarmAcceptanceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), $"ncf_1168_accept_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testRoot);
        _useWsl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    }

    public void Dispose()
    {
        foreach (var container in _containersToCleanup)
        {
            RemoveContainerSafe(container, _useWsl);
        }

        try
        {
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp acceptance test directory.
        }
    }

    [Fact]
    public async Task Python_OnlinePrewarm_ThenOfflineExecution_RunsPytestAndBlocksNetwork()
    {
        if (!RunQuickCheck(_useWsl, "docker info >/dev/null 2>&1"))
        {
            return;
        }

        var workDir = Path.Combine(_testRoot, "py-offline");
        Directory.CreateDirectory(workDir);
        await File.WriteAllTextAsync(Path.Combine(workDir, "pyproject.toml"),
            """
            [build-system]
            requires = ["setuptools"]
            build-backend = "setuptools.build_meta"

            [project]
            name = "ncf_offline_py"
            version = "0.1.0"
            dependencies = []
            """);
        await File.WriteAllTextAsync(Path.Combine(workDir, "test_offline.py"),
            """
            import os
            import socket

            def test_offline_env_and_no_network():
                assert os.environ.get("PIP_NO_INDEX") == "1"
                try:
                    socket.create_connection(("1.1.1.1", 80), timeout=2)
                    raise AssertionError("Network should be unreachable under --network none")
                except OSError:
                    pass
            """);

        var (factory, prewarmer) = CreateRuntimeServices();
        var instance = new BenchmarkInstance
        {
            InstanceId = "accept-py-1168",
            Language = BenchmarkLanguages.Python,
            Repo = "owner/ncf-offline-py",
            BaseCommit = "abc",
            ProblemStatement = "Offline python check",
            CustomContainerImage = "python:3.11-bookworm"
        };

        const string taskRoot = "/workspace/task-1";
        var prewarm = await prewarmer.PrewarmAsync(instance, workDir, taskRoot, ExecutionMode.ContainerSandbox);
        Assert.True(prewarm.Succeeded, $"Python pre-warm failed: {prewarm.ErrorMessage}\n{prewarm.DiagnosticOutput}");
        Assert.Contains($"{taskRoot}/.venv/bin", prewarm.ExtraPathDirectories);

        var agentContainer = $"ncf-1168-py-{Guid.NewGuid():N}"[..24];
        _containersToCleanup.Add(agentContainer);

        var scope = CrucibleBenchmarkRunner.BuildExecutionScope(
            workDir,
            instance.CustomContainerImage,
            ExecutionMode.ContainerSandbox,
            agentContainer,
            enableStackSkills: false,
            language: BenchmarkLanguages.Python,
            taskId: 1,
            extraPathDirectories: prewarm.ExtraPathDirectories,
            packageCacheOverrides: prewarmer.ResolveCacheOverrides());

        await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(scope));
        executor.EnsureContainerRunning();

        var result = await executor.ExecuteAsync("pytest test_offline.py", workingDirectory: taskRoot, timeoutSeconds: 60);
        Assert.True(result.ExitCode == 0, $"Offline Python pytest failed (exit {result.ExitCode}):\n{result.StandardOutput}\n{result.StandardError}");
    }

    [Fact]
    public async Task Node_OnlinePrewarm_ThenOfflineExecution_BlocksNetworkAndRunsOffline()
    {
        if (!RunQuickCheck(_useWsl, "docker info >/dev/null 2>&1") ||
            !RunQuickCheck(_useWsl, "docker image inspect ncf-agent-node:v7 >/dev/null 2>&1"))
        {
            return;
        }

        var workDir = Path.Combine(_testRoot, "node-offline");
        Directory.CreateDirectory(workDir);
        await File.WriteAllTextAsync(Path.Combine(workDir, "package.json"),
            """
            {
              "name": "ncf-offline-node",
              "version": "1.0.0",
              "private": true,
              "dependencies": {
                "ms": "2.1.3"
              },
              "scripts": {
                "test": "node test.js"
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(workDir, "test.js"),
            """
            const assert = require('assert');
            const net = require('net');
            const ms = require('ms');

            assert.strictEqual(ms('2s'), 2000);
            assert.strictEqual(process.env.npm_config_offline, 'true');
            assert.strictEqual(process.env.COREPACK_ENABLE_NETWORK, '0');

            const sock = net.createConnection({ host: '1.1.1.1', port: 80, timeout: 2000 });
            sock.on('connect', () => {
              sock.destroy();
              console.error('Network should be unreachable under --network none');
              process.exit(1);
            });
            sock.on('error', () => process.exit(0));
            sock.on('timeout', () => { sock.destroy(); process.exit(0); });
            """);

        var (factory, prewarmer) = CreateRuntimeServices();
        var instance = new BenchmarkInstance
        {
            InstanceId = "accept-node-1168",
            Language = BenchmarkLanguages.JavaScript,
            Repo = "owner/ncf-offline-node",
            BaseCommit = "abc",
            ProblemStatement = "Offline node check",
            CustomContainerImage = "ncf-agent-node:v7"
        };

        const string taskRoot = "/workspace/task-1";
        var prewarm = await prewarmer.PrewarmAsync(instance, workDir, taskRoot, ExecutionMode.ContainerSandbox);
        Assert.True(prewarm.Succeeded, $"Node pre-warm failed: {prewarm.ErrorMessage}\n{prewarm.DiagnosticOutput}");

        var agentContainer = $"ncf-1168-nd-{Guid.NewGuid():N}"[..24];
        _containersToCleanup.Add(agentContainer);

        var scope = CrucibleBenchmarkRunner.BuildExecutionScope(
            workDir,
            instance.CustomContainerImage,
            ExecutionMode.ContainerSandbox,
            agentContainer,
            enableStackSkills: false,
            language: BenchmarkLanguages.JavaScript,
            taskId: 1,
            extraPathDirectories: prewarm.ExtraPathDirectories,
            packageCacheOverrides: prewarmer.ResolveCacheOverrides());

        await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(scope));
        executor.EnsureContainerRunning();

        var result = await executor.ExecuteAsync("npm test", workingDirectory: taskRoot, timeoutSeconds: 60);
        Assert.True(result.ExitCode == 0, $"Offline Node test failed (exit {result.ExitCode}):\n{result.StandardOutput}\n{result.StandardError}");
    }

    [Fact]
    public async Task CSharp_OnlinePrewarm_ThenOfflineExecution_WithReadOnlyNuGetCache()
    {
        if (!RunQuickCheck(_useWsl, "docker info >/dev/null 2>&1") ||
            !RunQuickCheck(_useWsl, "docker image inspect ncf-agent-dotnet:v7 >/dev/null 2>&1"))
        {
            return;
        }

        var workDir = Path.Combine(_testRoot, "cs-offline");
        Directory.CreateDirectory(workDir);
        await File.WriteAllTextAsync(Path.Combine(workDir, "OfflineCheck.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net8.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(workDir, "Program.cs"),
            """
            using System.Net.Sockets;
            using Newtonsoft.Json;

            var json = JsonConvert.SerializeObject(new { ok = true });
            if (Environment.GetEnvironmentVariable("NuGetAudit") != "false")
                throw new Exception("NuGetAudit must be false offline");

            try
            {
                using var client = new TcpClient();
                var ar = client.BeginConnect("1.1.1.1", 80, null, null);
                if (ar.AsyncWaitHandle.WaitOne(1500) && client.Connected)
                    throw new Exception("Network should be unreachable under --network none");
            }
            catch (SocketException)
            {
                // Expected offline
            }

            Console.WriteLine(json);
            """);

        var (factory, prewarmer) = CreateRuntimeServices();
        var instance = new BenchmarkInstance
        {
            InstanceId = "accept-cs-1168",
            Language = BenchmarkLanguages.CSharp,
            Repo = "owner/ncf-offline-cs",
            BaseCommit = "abc",
            ProblemStatement = "Offline csharp check",
            CustomContainerImage = "ncf-agent-dotnet:v7"
        };

        const string taskRoot = "/workspace/task-1";
        var prewarm = await prewarmer.PrewarmAsync(instance, workDir, taskRoot, ExecutionMode.ContainerSandbox);
        Assert.True(prewarm.Succeeded, $"C# pre-warm failed: {prewarm.ErrorMessage}\n{prewarm.DiagnosticOutput}");

        var agentContainer = $"ncf-1168-cs-{Guid.NewGuid():N}"[..24];
        _containersToCleanup.Add(agentContainer);

        var scope = CrucibleBenchmarkRunner.BuildExecutionScope(
            workDir,
            instance.CustomContainerImage,
            ExecutionMode.ContainerSandbox,
            agentContainer,
            enableStackSkills: true,
            language: BenchmarkLanguages.CSharp,
            taskId: 1,
            extraPathDirectories: prewarm.ExtraPathDirectories,
            packageCacheOverrides: prewarmer.ResolveCacheOverrides());

        await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(scope));
        executor.EnsureContainerRunning();

        var roCheck = await executor.ExecuteAsync("touch /cache/nuget/.write_probe 2>/dev/null", workingDirectory: taskRoot, timeoutSeconds: 15);
        Assert.NotEqual(0, roCheck.ExitCode);

        var runResult = await executor.ExecuteAsync("dotnet build --no-restore && dotnet run --no-build", workingDirectory: taskRoot, timeoutSeconds: 120);
        Assert.True(runResult.ExitCode == 0, $"Offline C# build/run failed (exit {runResult.ExitCode}):\n{runResult.StandardOutput}\n{runResult.StandardError}");
        Assert.Contains("\"ok\":true", runResult.StandardOutput);
    }

    [Fact]
    public async Task Rust_OnlinePrewarm_ThenOfflineExecution_WithReadOnlyCargoCache()
    {
        if (!RunQuickCheck(_useWsl, "docker info >/dev/null 2>&1") ||
            !RunQuickCheck(_useWsl, "docker image inspect ncf-agent-rust:v7 >/dev/null 2>&1"))
        {
            return;
        }

        var workDir = Path.Combine(_testRoot, "rs-offline");
        Directory.CreateDirectory(Path.Combine(workDir, "src"));
        await File.WriteAllTextAsync(Path.Combine(workDir, "Cargo.toml"),
            """
            [package]
            name = "ncf_offline_rs"
            version = "0.1.0"
            edition = "2021"

            [dependencies]
            itoa = "1.0"
            """);
        await File.WriteAllTextAsync(Path.Combine(workDir, "src", "lib.rs"),
            """
            #[cfg(test)]
            mod tests {
                use std::net::{SocketAddr, TcpStream};
                use std::time::Duration;

                #[test]
                fn offline_cargo_and_no_network() {
                    let mut buf = itoa::Buffer::new();
                    assert_eq!(buf.format(42), "42");
                    assert_eq!(std::env::var("CARGO_NET_OFFLINE").as_deref(), Ok("true"));
                    let addr: SocketAddr = "1.1.1.1:80".parse().unwrap();
                    assert!(TcpStream::connect_timeout(&addr, Duration::from_secs(2)).is_err());
                }
            }
            """);

        var (factory, prewarmer) = CreateRuntimeServices();
        var instance = new BenchmarkInstance
        {
            InstanceId = "accept-rs-1168",
            Language = BenchmarkLanguages.Rust,
            Repo = "owner/ncf-offline-rs",
            BaseCommit = "abc",
            ProblemStatement = "Offline rust check",
            CustomContainerImage = "ncf-agent-rust:v7"
        };

        const string taskRoot = "/workspace/task-1";
        var prewarm = await prewarmer.PrewarmAsync(instance, workDir, taskRoot, ExecutionMode.ContainerSandbox);
        Assert.True(prewarm.Succeeded, $"Rust pre-warm failed: {prewarm.ErrorMessage}\n{prewarm.DiagnosticOutput}");

        var agentContainer = $"ncf-1168-rs-{Guid.NewGuid():N}"[..24];
        _containersToCleanup.Add(agentContainer);

        var scope = CrucibleBenchmarkRunner.BuildExecutionScope(
            workDir,
            instance.CustomContainerImage,
            ExecutionMode.ContainerSandbox,
            agentContainer,
            enableStackSkills: false,
            language: BenchmarkLanguages.Rust,
            taskId: 1,
            extraPathDirectories: prewarm.ExtraPathDirectories,
            packageCacheOverrides: prewarmer.ResolveCacheOverrides());

        await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(scope));
        executor.EnsureContainerRunning();

        var roCheck = await executor.ExecuteAsync("touch /cache/cargo/.write_probe 2>/dev/null", workingDirectory: taskRoot, timeoutSeconds: 15);
        Assert.NotEqual(0, roCheck.ExitCode);

        var testResult = await executor.ExecuteAsync("cargo test --offline", workingDirectory: taskRoot, timeoutSeconds: 180);
        Assert.True(testResult.ExitCode == 0, $"Offline Rust cargo test failed (exit {testResult.ExitCode}):\n{testResult.StandardOutput}\n{testResult.StandardError}");
        Assert.Contains("test tests::offline_cargo_and_no_network ... ok", testResult.StandardOutput);
    }

    private (ContainerEnvironmentFactory Factory, BenchmarkDependencyPrewarmer Prewarmer) CreateRuntimeServices()
    {
        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var wslMetadata = new WslMetadataService(processRunner, Options.Create(new ExecutionEnvironmentProviderOptions()), NullLogger<WslMetadataService>.Instance);
        var providerOptions = Options.Create(new ExecutionEnvironmentProviderOptions
        {
            DefaultWslDistribution = _useWsl ? wslMetadata.GetDefaultDistributionName() : null
        });

        var runtimeDetector = new ContainerRuntimeDetector(processRunner, providerOptions, NullLogger<ContainerRuntimeDetector>.Instance);
        var pathResolver = new WorkspacePathResolver(wslMetadata, providerOptions);
        var stackBuilder = new ContainerStackImageBuilder(processRunner, providerOptions, pathResolver, NullLogger<ContainerStackImageBuilder>.Instance);
        var acpProvisioner = new ContainerAcpProvisioner(processRunner, stackBuilder, providerOptions, NullLogger<ContainerAcpProvisioner>.Instance);
        var androidSdkProvisioner = new ContainerAndroidSdkProvisioner(processRunner, stackBuilder, providerOptions, NullLogger<ContainerAndroidSdkProvisioner>.Instance);
        var toolchainProvisioner = new ContainerToolchainProvisioner(acpProvisioner, androidSdkProvisioner);
        var identityResolver = new HostUserIdentityResolver(processRunner, NullLogger<HostUserIdentityResolver>.Instance);
        var factory = new ContainerEnvironmentFactory(
            processRunner,
            providerOptions,
            new ContainerNetworkSafetyConfigurator(
                Options.Create(new SecurityOptions()),
                new NightCodeForge.Core.Services.Security.MarkdownFetchSafetyService(NullLogger<NightCodeForge.Core.Services.Security.MarkdownFetchSafetyService>.Instance),
                new NightCodeForge.Core.Services.Security.ContainerEgressSettingsService(
                    Options.Create(new ContainerEgressOptions()),
                    new NightCodeForge.Core.Services.Security.EnvoyConfigGenerator(),
                    NullLogger<NightCodeForge.Core.Services.Security.ContainerEgressSettingsService>.Instance),
                new EnvoyEgressProxyManager(
                    processRunner,
                    new NightCodeForge.Core.Services.Security.EnvoyConfigGenerator(),
                    runtimeDetector,
                    new Mock<NightCodeForge.Core.Services.Security.IEnvoyEgressAuditService>().Object,
                    NullLogger<EnvoyEgressProxyManager>.Instance)),
            pathResolver,
            runtimeDetector,
            stackBuilder,
            toolchainProvisioner,
            identityResolver,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance);

        var cacheIsolation = new BenchmarkCacheIsolationService(
            Options.Create(new BenchmarkWorkspaceOptions { RootDirectory = _testRoot }),
            pathResolver,
            processRunner,
            NullLogger<BenchmarkCacheIsolationService>.Instance);
        var prewarmer = new BenchmarkDependencyPrewarmer(
            factory,
            cacheIsolation,
            NullLogger<BenchmarkDependencyPrewarmer>.Instance);

        return (factory, prewarmer);
    }

    private static bool RunQuickCheck(bool useWsl, string command)
    {
        try
        {
            var psi = useWsl
                ? new ProcessStartInfo("wsl.exe", $"-- {command}")
                : new ProcessStartInfo("sh", $"-c \"{command}\"");
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;

            using var process = Process.Start(psi);
            if (process == null) return false;
            if (!process.WaitForExit(8000))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Justification: process may have exited concurrently before Kill() ran.
                }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void RemoveContainerSafe(string containerName, bool useWsl)
    {
        try
        {
            var psi = useWsl
                ? new ProcessStartInfo("wsl.exe", $"-- docker rm -f {containerName}")
                : new ProcessStartInfo("docker", $"rm -f {containerName}");
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;

            using var proc = Process.Start(psi);
            proc?.WaitForExit(10000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Best-effort cleanup of acceptance test containers.
        }
    }
}
