using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow.Stages;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

[Collection("WslEnvironment")]
[Trait("Category", "Acceptance")]
public class DevSkimLiveCliAcceptanceTests : IDisposable
{
    private readonly string _repoDir;

    public DevSkimLiveCliAcceptanceTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), $"ncf-devskim-accept-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose()
    {
        DeleteTempRepoDirectory(_repoDir);
    }

    private static void DeleteTempRepoDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup
        }
    }

    private void RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repoDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
    }

    [Fact]
    public async Task RealDevSkimCli_DetectsMd5InTaskDiff_AndExcludesUntouchedPreExistingFile()
    {
        RunGit("init", "-b", "main");
        RunGit("config", "user.name", "Test User");
        RunGit("config", "user.email", "test@example.com");

        File.WriteAllText(Path.Combine(_repoDir, "LegacyCrypto.cs"), """
            using System.Security.Cryptography;
            public static class LegacyCrypto { public static HashAlgorithm Md5() => MD5.Create(); }
            """);
        RunGit("add", "LegacyCrypto.cs");
        RunGit("commit", "-m", "Initial commit");
        RunGit("checkout", "-b", "feature/task-99");

        File.WriteAllText(Path.Combine(_repoDir, "DiffVulnerable.cs"), """
            using System.Security.Cryptography;
            public static class DiffVulnerable { public static HashAlgorithm Create() => MD5.Create(); }
            """);
        RunGit("add", "DiffVulnerable.cs");
        RunGit("commit", "-m", "Add vulnerable file");

        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var envOptions = Options.Create(new ExecutionEnvironmentProviderOptions());
        var wslMetadata = new WslMetadataService(processRunner, envOptions, NullLogger<WslMetadataService>.Instance);
        var pathResolver = new WorkspacePathResolver(wslMetadata, envOptions);
        var gitCliRunner = new GitCliRunner(processRunner, pathResolver, wslMetadata, NullLogger<GitCliRunner>.Instance);
        var installer = new CompanionToolInstaller(
            processRunner,
            Options.Create(new SecurityOptions()),
            wslMetadata,
            NullLogger<CompanionToolInstaller>.Instance);

        var gitManagerMock = new Mock<IGitWorkspaceManager>();
        gitManagerMock
            .Setup(m => m.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("main");

        var runner = new DevSkimSastRunner(
            processRunner,
            gitCliRunner,
            gitManagerMock.Object,
            pathResolver,
            installer,
            Options.Create(new SecurityOptions()),
            NullLogger<DevSkimSastRunner>.Instance);

        var result = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 99, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions { FailSeverity = SecurityFindingSeverity.High },
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Failed, result.Status);
        Assert.Equal(1, result.ScannedFilesCount);
        Assert.True(result.TotalBlockingCount >= 1);
        Assert.All(result.Findings, f => Assert.Equal("DiffVulnerable.cs", f.FilePath));
        Assert.Contains(result.Findings, f => f.RuleId.Equals("DS126858", StringComparison.OrdinalIgnoreCase));
    }
}
