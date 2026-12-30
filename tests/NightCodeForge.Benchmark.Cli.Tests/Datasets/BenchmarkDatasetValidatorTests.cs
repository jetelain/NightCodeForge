using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Commands;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Benchmark.Cli.Tests.Datasets;

public sealed class BenchmarkDatasetValidatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BenchmarkDatasetLoader _loader = new();

    public BenchmarkDatasetValidatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-bench-val-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ValidateAsync_Implementation_PassesWhenBaseFailsAndGoldPassesAndCleansUp()
    {
        var datasetPath = Path.Combine(_tempDir, "impl.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"impl-1","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc123","problem_statement":"Fix bug","patch":"diff gold","test_patch":"diff test","fail_to_pass":["TestA"],"pass_to_pass":["TestB"]}
        """);

        var workspaceDir = Path.Combine(_tempDir, "wks-1");
        Directory.CreateDirectory(workspaceDir);
        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "impl-1",
            Category = BenchmarkProblemCategory.Implementation,
            WorkspacePath = workspaceDir,
            BaseCommit = "abc123"
        };

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, null, ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 1,
                ParsedOutcomeCount = 2,
                FailedTests = ["TestA"]
            });
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, "diff gold", ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                FailToPassPassed = 1,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 1
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var progress = new List<string>();
        var report = await validator.ValidateAsync(
            datasetPath,
            categoryOverride: null,
            instanceIdFilter: null,
            limit: null,
            verifyWithTests: true,
            progressCallback: progress.Add);

        Assert.True(report.AllPassed);
        Assert.Equal(1, report.PassedCount);
        Assert.Equal(0, report.FailedCount);
        Assert.Contains(progress, p => p.Contains("[PASS]") && p.Contains("impl-1"));
        workspaceManager.Verify(m => m.CleanupAsync(handle, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ValidateAsync_Implementation_FailsWhenBaseAlreadyPassesOrGoldFails()
    {
        var datasetPath = Path.Combine(_tempDir, "impl-bad.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"impl-base-passes","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","patch":"diff1","fail_to_pass":["T1"]}""",
            """{"instance_id":"impl-gold-fails","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","patch":"diff2","fail_to_pass":["T2"]}""",
            """{"instance_id":"impl-no-gold","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","fail_to_pass":["T3"]}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) => new BenchmarkWorkspaceHandle
            {
                InstanceId = inst.InstanceId,
                Category = cat,
                WorkspacePath = Path.Combine(_tempDir, inst.InstanceId),
                BaseCommit = inst.BaseCommit
            });

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-base-passes"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                null,
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                FailToPassPassed = 1,
                FailToPassTotal = 1
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-gold-fails"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                null,
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-gold-fails"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff2",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                FailedTests = ["T2"],
                ErrorMessage = "Failed tests: T2"
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        Assert.Equal(3, report.FailedCount);
        Assert.Contains("already pass on BaseCommit", report.Results[0].ErrorMessage);
        Assert.Contains("GoldPatch failed verification", report.Results[1].ErrorMessage);
        Assert.Contains("missing required 'patch'", report.Results[2].ErrorMessage);
        workspaceManager.Verify(m => m.CleanupAsync(It.IsAny<BenchmarkWorkspaceHandle>(), CancellationToken.None), Times.Exactly(3));
    }

    [Fact]
    public async Task ValidateAsync_CodeReviewAndTaskReview_ValidatesDiffsAndFrontmatter()
    {
        var crDataset = Path.Combine(_tempDir, "cr.jsonl");
        await File.WriteAllTextAsync(crDataset, string.Join(Environment.NewLine,
        [
            """{"instance_id":"cr-ok","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff --git a/A.cs b/A.cs\n","expected_verdict":"Approve"}""",
            """{"instance_id":"cr-empty","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff --git a/B.cs b/B.cs\n","expected_verdict":"MinorFix"}"""
        ]));

        var wksCrOk = Path.Combine(_tempDir, "wks-cr-ok");
        var wksCrEmpty = Path.Combine(_tempDir, "wks-cr-empty");
        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-ok"), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "cr-ok",
                Category = BenchmarkProblemCategory.CodeReview,
                WorkspacePath = wksCrOk,
                BaseCommit = "abc",
                ReviewDiff = "diff --git a/A.cs b/A.cs\n+line"
            });
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-empty"), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "cr-empty",
                Category = BenchmarkProblemCategory.CodeReview,
                WorkspacePath = wksCrEmpty,
                BaseCommit = "abc",
                ReviewDiff = "   "
            });

        var verifier = new Mock<IBenchmarkVerifier>();
        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var crReport = await validator.ValidateAsync(crDataset, null, null, null, verifyWithTests: false, progressCallback: null);
        Assert.False(crReport.AllPassed);
        Assert.True(crReport.Results[0].Passed);
        Assert.False(crReport.Results[1].Passed);
        Assert.Contains("empty ReviewDiff", crReport.Results[1].ErrorMessage);

        var trDataset = Path.Combine(_tempDir, "tr.jsonl");
        await File.WriteAllTextAsync(trDataset, string.Join(Environment.NewLine,
        [
            """{"instance_id":"tr-ok","category":"TaskReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Task","task_specification":"---\nid: 1\ntitle: \"Valid\"\nstatus: Open\ndifficulty: standard\n---\n\nDetailed requirements.","expected_verdict":"Ready"}""",
            """{"instance_id":"tr-bad","category":"TaskReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Task","task_specification":"No frontmatter","expected_verdict":"Ready"}"""
        ]));

        var wksTrOk = Path.Combine(_tempDir, "wks-tr-ok");
        Directory.CreateDirectory(Path.Combine(wksTrOk, "docs", "tasks"));
        await File.WriteAllTextAsync(Path.Combine(wksTrOk, "docs", "tasks", "tr-ok.md"),
            "---\nid: 1\ntitle: \"Valid\"\nstatus: Open\ndifficulty: standard\n---\n\nDetailed requirements.");

        var wksTrBad = Path.Combine(_tempDir, "wks-tr-bad");
        Directory.CreateDirectory(Path.Combine(wksTrBad, "docs", "tasks"));
        await File.WriteAllTextAsync(Path.Combine(wksTrBad, "docs", "tasks", "tr-bad.md"),
            "---\ntitle: MissingId\n---\n\n");

        workspaceManager
            .Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "tr-ok"), BenchmarkProblemCategory.TaskReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "tr-ok",
                Category = BenchmarkProblemCategory.TaskReview,
                WorkspacePath = wksTrOk,
                BaseCommit = "abc",
                TaskMarkdownPath = "docs/tasks/tr-ok.md"
            });
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "tr-bad"), BenchmarkProblemCategory.TaskReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "tr-bad",
                Category = BenchmarkProblemCategory.TaskReview,
                WorkspacePath = wksTrBad,
                BaseCommit = "abc",
                TaskMarkdownPath = "docs/tasks/tr-bad.md"
            });

        var trReport = await validator.ValidateAsync(trDataset, null, null, null, verifyWithTests: true, progressCallback: null);
        Assert.False(trReport.AllPassed);
        Assert.True(trReport.Results[0].Passed);
        Assert.False(trReport.Results[1].Passed);
        Assert.Contains("missing a valid positive 'id'", trReport.Results[1].ErrorMessage);
    }

    [Fact]
    public async Task ValidateAsync_UnknownFilterId_FailsFastWithDatasetException()
    {
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"cr-1","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff","expected_verdict":"Approve"}
        """);

        var validator = new BenchmarkDatasetValidator(
            _loader,
            new Mock<IBenchmarkWorkspaceManager>().Object,
            new Mock<IBenchmarkVerifier>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            validator.ValidateAsync(datasetPath, null, ["missing-id"], null, verifyWithTests: false, progressCallback: null));

        Assert.Contains("missing-id", ex.Message);
    }

    [Theory]
    [InlineData(true, BenchmarkCliConstants.ExitSuccess)]
    [InlineData(false, BenchmarkCliConstants.ExitFailure)]
    public async Task DatasetValidateCommand_ExecuteAsync_ReturnsExpectedExitCode(bool allPassed, int expectedExitCode)
    {
        var validator = new Mock<IBenchmarkDatasetValidator>();
        validator
            .Setup(v => v.ValidateAsync(
                It.IsAny<string>(),
                It.IsAny<BenchmarkProblemCategory?>(),
                It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<Action<string>?>(),
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkDatasetValidationReport
            {
                DatasetPath = "ds.jsonl",
                Results =
                [
                    new BenchmarkInstanceValidationResult
                    {
                        InstanceId = "inst-1",
                        Category = BenchmarkProblemCategory.Implementation,
                        Language = BenchmarkLanguages.CSharp,
                        Passed = allPassed,
                        Summary = allPassed ? "OK" : null,
                        ErrorMessage = allPassed ? null : "Failed"
                    }
                ]
            });

        var command = new DatasetValidateCommand(validator.Object, _loader);
        var lines = new List<string>();
        var exitCode = await command.ExecuteAsync(
            new DatasetValidateCommandOptions { DatasetPath = "ds.jsonl", VerifyWithTests = false },
            lines.Add);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Contains(lines, l => l.Contains("Validation complete:", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidationReport_AllPassed_IsFalseWhenEmpty()
    {
        var emptyReport = new BenchmarkDatasetValidationReport
        {
            DatasetPath = "empty.jsonl",
            Results = []
        };

        Assert.False(emptyReport.AllPassed);
        Assert.Equal(0, emptyReport.TotalCount);
    }

    [Fact]
    public async Task ValidateAsync_ImplementationNoVerify_ChecksTestPatchAloneAndGoldPlusTestPatch()
    {
        var datasetPath = Path.Combine(_tempDir, "impl-noverify.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"impl-nv-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Bug","patch":"diff gold","test_patch":"diff test"}
        """);

        var workspaceDir = Path.Combine(_tempDir, "wks-nv");
        Directory.CreateDirectory(workspaceDir);
        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "impl-nv-1",
                Category = BenchmarkProblemCategory.Implementation,
                WorkspacePath = workspaceDir,
                BaseCommit = "abc"
            });

        workspaceManager
            .Setup(m => m.ApplyPatchAsync(workspaceDir, "diff test", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BenchmarkWorkspaceException("test_patch conflict"));

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            new Mock<IBenchmarkVerifier>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var failedReport = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);
        Assert.False(failedReport.AllPassed);
        Assert.Contains("TestPatch failed to apply cleanly", failedReport.Results[0].ErrorMessage);
        workspaceManager.Verify(m => m.ApplyPatchAsync(workspaceDir, "diff gold", It.IsAny<CancellationToken>()), Times.Never);

        workspaceManager
            .Setup(m => m.ApplyPatchAsync(workspaceDir, "diff test", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var passedReport = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);
        Assert.True(passedReport.AllPassed);
        workspaceManager.Verify(m => m.ResetToBaseAsync(workspaceDir, "abc", It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task ValidateAsync_CodeReview_VerifyAndNoVerifyBranches_ValidateTestPatchApproveAndMinorFix()
    {
        var datasetPath = Path.Combine(_tempDir, "cr-branches.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"cr-approve","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand","test_patch":"diff test","expected_verdict":"Approve","fail_to_pass":["T1"]}""",
            """{"instance_id":"cr-minor-gold","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand","patch":"diff gold","test_patch":"diff test","expected_verdict":"MinorFix","fail_to_pass":["T2"]}""",
            """{"instance_id":"cr-minor-nogold","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand","test_patch":"diff test","expected_verdict":"MinorFix"}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) => new BenchmarkWorkspaceHandle
            {
                InstanceId = inst.InstanceId,
                Category = cat,
                WorkspacePath = Path.Combine(_tempDir, inst.InstanceId),
                BaseCommit = "abc",
                ReviewDiff = "diff --git a/A.cs b/A.cs\n+x"
            });

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-approve"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailedTests = ["T1"],
                ErrorMessage = null
            });
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-gold"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand",
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                FailedTests = ["T2"]
            });
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-gold"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff gold",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                FailToPassPassed = 1,
                FailToPassTotal = 1
            });
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-nogold"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                ErrorMessage = "Failed"
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var verifyReport = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);
        Assert.False(verifyReport.Results[0].Passed);
        Assert.Contains("Failed tests: T1", verifyReport.Results[0].ErrorMessage);
        Assert.True(verifyReport.Results[1].Passed);
        Assert.True(verifyReport.Results[2].Passed);

        // --no-verify must also test-apply CandidatePatch + TestPatch and MinorFix GoldPatch + TestPatch
        workspaceManager
            .Setup(m => m.ApplyPatchAsync(Path.Combine(_tempDir, "cr-minor-gold"), "diff gold", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BenchmarkWorkspaceException("gold conflict"));

        var noVerifyReport = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);
        Assert.True(noVerifyReport.Results[0].Passed);
        Assert.False(noVerifyReport.Results[1].Passed);
        Assert.Contains("MinorFix reference GoldPatch/TestPatch failed", noVerifyReport.Results[1].ErrorMessage);
        Assert.True(noVerifyReport.Results[2].Passed);
    }

    [Fact]
    public async Task ValidateAsync_TaskReview_RejectsPathOutsideDocsTasksOrTraversal()
    {
        var datasetPath = Path.Combine(_tempDir, "tr-path.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"tr-1","category":"TaskReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Spec","task_specification":"---\nid: 1\ntitle: \"T\"\nstatus: Open\n---\nBody","expected_verdict":"Ready"}
        """);

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.TaskReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "tr-1",
                Category = BenchmarkProblemCategory.TaskReview,
                WorkspacePath = _tempDir,
                BaseCommit = "abc",
                TaskMarkdownPath = "docs/tasks/../outside.md"
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            new Mock<IBenchmarkVerifier>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);
        Assert.False(report.AllPassed);
        Assert.Contains("must reside under 'docs/tasks/'", report.Results[0].ErrorMessage);
    }

    [Fact]
    public async Task ValidateAsync_CodeReviewMinorFixWithGoldPatchAndNoTestPatch_NoVerifyValidatesGoldPatchApplication()
    {
        var datasetPath = Path.Combine(_tempDir, "cr-minor-gold-notest.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"cr-minor-gold-only","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand","patch":"diff gold","expected_verdict":"MinorFix"}
        """);

        var workspaceDir = Path.Combine(_tempDir, "wks-cr-minor-gold-only");
        Directory.CreateDirectory(workspaceDir);
        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "cr-minor-gold-only",
                Category = BenchmarkProblemCategory.CodeReview,
                WorkspacePath = workspaceDir,
                BaseCommit = "abc",
                ReviewDiff = "diff --git a/A.cs b/A.cs\n+x"
            });

        workspaceManager
            .Setup(m => m.ApplyPatchAsync(workspaceDir, "diff gold", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BenchmarkWorkspaceException("gold conflict"));

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            new Mock<IBenchmarkVerifier>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var failedReport = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);
        Assert.False(failedReport.AllPassed);
        Assert.Contains("MinorFix reference GoldPatch/TestPatch failed to apply cleanly", failedReport.Results[0].ErrorMessage);

        workspaceManager
            .Setup(m => m.ApplyPatchAsync(workspaceDir, "diff gold", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var passedReport = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);
        Assert.True(passedReport.AllPassed);
        workspaceManager.Verify(m => m.ResetToBaseAsync(workspaceDir, "abc", It.IsAny<CancellationToken>()), Times.Exactly(2));
        workspaceManager.Verify(m => m.ApplyPatchAsync(workspaceDir, "diff gold", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task DatasetValidateCommand_ExecuteAsync_ThrowsBenchmarkDatasetExceptionOnEmptyDatasetPath()
    {
        var command = new DatasetValidateCommand(new Mock<IBenchmarkDatasetValidator>().Object, _loader);
        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            command.ExecuteAsync(new DatasetValidateCommandOptions { DatasetPath = "   " }, _ => { }));
    }

    [Fact]
    public async Task ValidateAsync_RustPreFlightFailure_FailsWithoutProvisioningWorkspaceAndLeavesOtherStacksPassing()
    {
        var datasetPath = Path.Combine(_tempDir, "mixed-preflight.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"rust-1","category":"Implementation","language":"rust","repo":"burntsushi/ripgrep","base_commit":"abc","problem_statement":"Bug","patch":"diff --git a/a.rs b/a.rs\n"}""",
            """{"instance_id":"cs-1","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","patch":"diff --git a/A.cs b/A.cs\n"}"""
        ]));

        var csWks = Path.Combine(_tempDir, "wks-cs");
        Directory.CreateDirectory(csWks);
        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cs-1"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "cs-1",
                Category = BenchmarkProblemCategory.Implementation,
                WorkspacePath = csWks,
                BaseCommit = "abc"
            });

        var preflight = new Mock<IBenchmarkToolchainPreflightValidator>();
        preflight
            .Setup(p => p.ValidateAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "rust-1"), BenchmarkProblemCategory.Implementation, ExecutionMode.ContainerSandbox, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Pre-flight Rust toolchain check failed for 'rust-1': install rustup.");
        preflight
            .Setup(p => p.ValidateAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cs-1"), BenchmarkProblemCategory.Implementation, ExecutionMode.ContainerSandbox, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            new Mock<IBenchmarkVerifier>().Object,
            preflight.Object,
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);

        Assert.Equal(2, report.TotalCount);
        Assert.False(report.Results[0].Passed);
        Assert.Contains("install rustup", report.Results[0].ErrorMessage);
        Assert.True(report.Results[1].Passed);
        workspaceManager.Verify(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "rust-1"), It.IsAny<BenchmarkProblemCategory>(), null, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DatasetValidateCommand_ExecuteAsync_ForwardsManifestPathAndThrowsWhenMissing()
    {
        var manifestPath = Path.Combine(_tempDir, "suite.manifest.json");
        var validatorMock = new Mock<IBenchmarkDatasetValidator>();
        string? capturedManifest = null;
        validatorMock
            .Setup(v => v.ValidateAsync(
                It.IsAny<string>(),
                It.IsAny<BenchmarkProblemCategory?>(),
                It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<Action<string>?>(),
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, BenchmarkProblemCategory?, IReadOnlyList<string>?, int?, bool, Action<string>?, string?, int, CancellationToken>(
                (_, _, _, _, _, _, m, _, _) => capturedManifest = m)
            .ReturnsAsync(new BenchmarkDatasetValidationReport
            {
                DatasetPath = "ds.jsonl",
                Results =
                [
                    new BenchmarkInstanceValidationResult
                    {
                        InstanceId = "inst-1",
                        Category = BenchmarkProblemCategory.Implementation,
                        Language = BenchmarkLanguages.CSharp,
                        Passed = true
                    }
                ]
            });

        var command = new DatasetValidateCommand(validatorMock.Object, _loader);
        var exitCode = await command.ExecuteAsync(
            new DatasetValidateCommandOptions { DatasetPath = "ds.jsonl", ManifestPath = manifestPath, VerifyWithTests = false },
            _ => { });

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.Equal(manifestPath, capturedManifest);

        var realValidator = new BenchmarkDatasetValidator(
            _loader,
            new Mock<IBenchmarkWorkspaceManager>().Object,
            new Mock<IBenchmarkVerifier>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);
        var datasetPath = Path.Combine(_tempDir, "ad-hoc.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"cs-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Fix","patch":"diff"}""");

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            realValidator.ValidateAsync(
                datasetPath,
                null,
                null,
                null,
                verifyWithTests: false,
                progressCallback: null,
                manifestPath: Path.Combine(_tempDir, "nonexistent.manifest.json")));
    }

    [Fact]
    public async Task ValidateAsync_Implementation_PartialFailToPassOnBase_ReportsSpecificPassingTestNames()
    {
        var datasetPath = Path.Combine(_tempDir, "impl-partial-base.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"impl-partial","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc123","problem_statement":"Bug","patch":"diff gold","fail_to_pass":["Test.RealFailA","Test.AlreadyPasses","Test.RealFailB"]}
        """);

        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "impl-partial",
            Category = BenchmarkProblemCategory.Implementation,
            WorkspacePath = Path.Combine(_tempDir, "wks-partial"),
            BaseCommit = "abc123"
        };

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, null, ExecutionMode.ContainerSandbox, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 1,
                FailToPassTotal = 3,
                FailedTests = ["Test.RealFailA", "Test.RealFailB"]
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        var error = report.Results[0].ErrorMessage;
        Assert.NotNull(error);
        Assert.Contains("1/3 FailToPass test(s) already pass on BaseCommit without GoldPatch.", error);
        Assert.Contains("Passing test(s): Test.AlreadyPasses", error);
        Assert.DoesNotContain("Test.RealFailA", error);
        Assert.DoesNotContain("Test.RealFailB", error);
    }

    [Fact]
    public async Task ValidateAsync_WithConcurrencyGreaterThanOne_RunsInParallelPreservesOrderAndRejectsNonPositiveConcurrency()
    {
        var datasetPath = Path.Combine(_tempDir, "parallel.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"p-1","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug 1","patch":"diff1","fail_to_pass":["T1"]}""",
            """{"instance_id":"p-2","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug 2","patch":"diff2","fail_to_pass":["T2"]}""",
            """{"instance_id":"p-3","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug 3","patch":"diff3","fail_to_pass":["T3"]}""",
            """{"instance_id":"p-4","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug 4","patch":"diff4","fail_to_pass":["T4"]}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) => new BenchmarkWorkspaceHandle
            {
                InstanceId = inst.InstanceId,
                Category = cat,
                WorkspacePath = Path.Combine(_tempDir, inst.InstanceId),
                BaseCommit = "abc"
            });

        int active = 0;
        int peakActive = 0;
        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.IsAny<BenchmarkInstance>(),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                It.IsAny<string?>(),
                ExecutionMode.ContainerSandbox,
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (BenchmarkInstance inst, BenchmarkWorkspaceHandle _, string? patch, ExecutionMode _, bool _, CancellationToken ct) =>
            {
                if (patch == null)
                {
                    int current = Interlocked.Increment(ref active);
                    while (true)
                    {
                        int snapshot = Volatile.Read(ref peakActive);
                        if (current <= snapshot || Interlocked.CompareExchange(ref peakActive, current, snapshot) == snapshot)
                        {
                            break;
                        }
                    }

                    if (current >= 2)
                    {
                        barrier.TrySetResult(true);
                    }

                    await barrier.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await Task.Delay(25, ct);
                    Interlocked.Decrement(ref active);

                    return new BenchmarkVerificationResult { Passed = false, FailToPassPassed = 0, FailToPassTotal = 1, FailedTests = inst.FailToPass };
                }

                return new BenchmarkVerificationResult { Passed = true, FailToPassPassed = 1, FailToPassTotal = 1 };
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null, concurrency: 0));

        var progress = new List<string>();
        var report = await validator.ValidateAsync(
            datasetPath,
            categoryOverride: null,
            instanceIdFilter: null,
            limit: null,
            verifyWithTests: true,
            progressCallback: progress.Add,
            concurrency: 3);

        Assert.True(report.AllPassed);
        Assert.Equal(4, report.PassedCount);
        Assert.True(peakActive >= 2, $"Expected parallel execution with peakActive >= 2, got {peakActive}.");
        Assert.Equal(["p-1", "p-2", "p-3", "p-4"], report.Results.Select(r => r.InstanceId).ToArray());
        Assert.Equal(4, progress.Count(p => p.StartsWith("[PASS]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ValidateAsync_ImplementationWithEmptyFailToPass_DoesNotFilterBaseRun()
    {
        var datasetPath = Path.Combine(_tempDir, "impl-empty-f2p.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"impl-nof2p","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","patch":"diff gold"}
        """);

        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "impl-nof2p",
            Category = BenchmarkProblemCategory.Implementation,
            WorkspacePath = Path.Combine(_tempDir, "wks-nof2p"),
            BaseCommit = "abc"
        };

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, null, ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = false });
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, "diff gold", ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.True(report.AllPassed);
        verifier.Verify(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, null, ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()), Times.Once);
        verifier.Verify(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, "diff gold", ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ValidateAsync_Implementation_FailsWhenBaseVerificationHitsInfrastructureError()
    {
        var datasetPath = Path.Combine(_tempDir, "impl-infra-err.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"polly-1852","category":"Implementation","language":"csharp","repo":"App-vNext/Polly","base_commit":"abc","problem_statement":"Bug","patch":"diff gold","fail_to_pass":["TestA"]}
        """);

        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "polly-1852",
            Category = BenchmarkProblemCategory.Implementation,
            WorkspacePath = Path.Combine(_tempDir, "wks-infra"),
            BaseCommit = "abc"
        };

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, null, ExecutionMode.ContainerSandbox, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                IsInfrastructureError = true,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                ErrorMessage = "Verification infrastructure error: MSBuild child-node crash persisted after single-node (-m:1) retry (exit code 1)."
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        var result = Assert.Single(report.Results);
        Assert.False(result.Passed);
        Assert.Contains("infrastructure error", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        verifier.Verify(
            v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, "diff gold", ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ValidateAsync_CodeReviewMinorFix_FailsWhenCandidateAlreadyPassesOrHitsInfraError_AndPassesWhenCandidateFailsAndGoldPasses()
    {
        var datasetPath = Path.Combine(_tempDir, "cr-minor-preflight.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"cr-minor-cand-passes","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand1","patch":"diff gold1","test_patch":"diff test1","expected_verdict":"MinorFix","fail_to_pass":["BugTest1"]}""",
            """{"instance_id":"cr-minor-no-f2p-passes","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand2","patch":"diff gold2","test_patch":"diff test2","expected_verdict":"MinorFix"}""",
            """{"instance_id":"cr-minor-cand-infra","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand3","patch":"diff gold3","test_patch":"diff test3","expected_verdict":"MinorFix","fail_to_pass":["BugTest3"]}""",
            """{"instance_id":"cr-minor-valid","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand4","patch":"diff gold4","test_patch":"diff test4","expected_verdict":"MinorFix","fail_to_pass":["BugTest4"],"pass_to_pass":["RegTest4"]}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) => new BenchmarkWorkspaceHandle
            {
                InstanceId = inst.InstanceId,
                Category = cat,
                WorkspacePath = Path.Combine(_tempDir, inst.InstanceId),
                BaseCommit = "abc",
                ReviewDiff = "diff --git a/A.cs b/A.cs\n+x"
            });

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-cand-passes"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand1",
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                FailToPassPassed = 1,
                FailToPassTotal = 1
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-no-f2p-passes"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand2",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-cand-infra"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand3",
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                IsInfrastructureError = true,
                ErrorMessage = "MSBuild child-node crash"
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-valid"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand4",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 1,
                FailedTests = ["BugTest4"]
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-minor-valid"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff gold4",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                FailToPassPassed = 1,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 1
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        Assert.False(report.Results[0].Passed);
        Assert.Contains("already pass on CandidatePatch without GoldPatch", report.Results[0].ErrorMessage);
        Assert.Contains("Passing test(s): BugTest1", report.Results[0].ErrorMessage);

        Assert.False(report.Results[1].Passed);
        Assert.Contains("already passed on CandidatePatch without GoldPatch", report.Results[1].ErrorMessage);

        Assert.False(report.Results[2].Passed);
        Assert.Contains("infrastructure error", report.Results[2].ErrorMessage, StringComparison.OrdinalIgnoreCase);

        Assert.True(report.Results[3].Passed);
        Assert.Contains("CandidatePatch failed FailToPass", report.Results[3].Summary);

        verifier.Verify(
            v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId != "cr-minor-valid"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                It.Is<string?>(p => p != null && p.StartsWith("diff gold", StringComparison.Ordinal)),
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ValidateAsync_PreFixPatchApplicationError_FailsInsteadOfTreatingAsExpectedPreFixFailure()
    {
        var datasetPath = Path.Combine(_tempDir, "patch-apply-error.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"cr-minor-with-gold-apply-err","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand1","patch":"diff gold1","test_patch":"diff test1","expected_verdict":"MinorFix","fail_to_pass":["BugTest1"]}""",
            """{"instance_id":"cr-minor-no-gold-apply-err","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand2","test_patch":"diff test2","expected_verdict":"MinorFix","fail_to_pass":["BugTest2"]}""",
            """{"instance_id":"impl-base-apply-err","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Fix","patch":"diff gold3","test_patch":"diff test3","fail_to_pass":["BugTest3"]}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) => new BenchmarkWorkspaceHandle
            {
                InstanceId = inst.InstanceId,
                Category = cat,
                WorkspacePath = Path.Combine(_tempDir, inst.InstanceId),
                BaseCommit = "abc",
                ReviewDiff = cat == BenchmarkProblemCategory.CodeReview ? "diff --git a/A.cs b/A.cs\n+x" : null
            });

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.IsAny<BenchmarkInstance>(),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                It.Is<string?>(p => p == null || p.StartsWith("diff cand", StringComparison.Ordinal)),
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                IsPatchApplicationError = true,
                ErrorMessage = "Evaluation TestPatch failed to apply cleanly: corrupt patch"
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        Assert.Equal(3, report.Results.Count);
        Assert.All(report.Results, r =>
        {
            Assert.False(r.Passed);
            Assert.Contains("patch application failed", r.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        });

        verifier.Verify(
            v => v.RunImplementationTestsAsync(
                It.IsAny<BenchmarkInstance>(),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                It.Is<string?>(p => p != null && p.StartsWith("diff gold", StringComparison.Ordinal)),
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ValidateAsync_CodeReviewMinorFix_FailsWhenCandidateRegressesPassToPassTest()
    {
        var datasetPath = Path.Combine(_tempDir, "cr-minor-p2p-regress.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"cr-minor-p2p-fail","category":"CodeReview","language":"rust","repo":"burntsushi/ripgrep","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand","patch":"diff gold","test_patch":"diff test","expected_verdict":"MinorFix","fail_to_pass":["BugTest"],"pass_to_pass":["ExistingTest"]}
        """);

        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "cr-minor-p2p-fail",
            Category = BenchmarkProblemCategory.CodeReview,
            WorkspacePath = Path.Combine(_tempDir, "wks-p2p-fail"),
            BaseCommit = "abc",
            ReviewDiff = "diff --git a/src/word.rs b/src/word.rs\n+x"
        };

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.IsAny<BenchmarkInstance>(),
                handle,
                "diff cand",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                PassToPassPassed = 0,
                PassToPassTotal = 1,
                FailedTests = ["BugTest", "ExistingTest"]
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        var result = Assert.Single(report.Results);
        Assert.False(result.Passed);
        Assert.Contains("PassToPass invariant violated", result.ErrorMessage);
        Assert.Contains("ExistingTest", result.ErrorMessage);
        verifier.Verify(
            v => v.RunImplementationTestsAsync(
                It.IsAny<BenchmarkInstance>(),
                handle,
                "diff gold",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ValidateAsync_CodeReviewRequestChanges_AllowsPassToPassRegressionAndFailsWhenCandidatePasses()
    {
        var datasetPath = Path.Combine(_tempDir, "cr-request-changes.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"cr-rc-regresses-p2p","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand1","test_patch":"diff test1","expected_verdict":"RequestChanges","fail_to_pass":["BugTest1"],"pass_to_pass":["ExistingTest1"]}""",
            """{"instance_id":"cr-rc-passes-f2p","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff cand2","test_patch":"diff test2","expected_verdict":"RequestChanges","fail_to_pass":["BugTest2"]}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) => new BenchmarkWorkspaceHandle
            {
                InstanceId = inst.InstanceId,
                Category = cat,
                WorkspacePath = Path.Combine(_tempDir, inst.InstanceId),
                BaseCommit = "abc",
                ReviewDiff = "diff --git a/A.cs b/A.cs\n+x"
            });

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-rc-regresses-p2p"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand1",
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                PassToPassPassed = 0,
                PassToPassTotal = 1,
                FailedTests = ["BugTest1", "ExistingTest1"]
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-rc-passes-f2p"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand2",
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                FailToPassPassed = 1,
                FailToPassTotal = 1
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        Assert.Equal(2, report.Results.Count);

        var regressedResult = report.Results[0];
        Assert.True(regressedResult.Passed);
        Assert.Contains("RequestChanges", regressedResult.Summary);
        verifier.Verify(
            v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-rc-regresses-p2p"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff cand1",
                ExecutionMode.ContainerSandbox,
                true,
                It.IsAny<CancellationToken>()),
            Times.Once);

        var unexpectedPassResult = report.Results[1];
        Assert.False(unexpectedPassResult.Passed);
        Assert.Contains("Pre-flight RequestChanges FailToPass invariant violated", unexpectedPassResult.ErrorMessage);
        Assert.DoesNotContain("without GoldPatch", unexpectedPassResult.ErrorMessage);
    }

    [Fact]
    public async Task ValidateAsync_EmitsNonFatalHygieneWarnings_ForDuplicatesImagesAndZeroPassToPass()
    {
        var datasetPath = Path.Combine(_tempDir, "hygiene-warnings.jsonl");
        var dupWithImg = "Bug summary\n\n![screenshot](https://user-images.githubusercontent.com/123/img.png)";
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            System.Text.Json.JsonSerializer.Serialize(new
            {
                instance_id = "impl-warnings",
                category = "Implementation",
                language = "csharp",
                repo = "owner/repo",
                base_commit = "abc",
                problem_statement = $"{dupWithImg}\n\n{dupWithImg}",
                patch = "diff gold",
                fail_to_pass = new[] { "T1" }
            }),
            """{"instance_id":"impl-clean","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Clean problem statement","patch":"diff gold","fail_to_pass":["T1"],"pass_to_pass":["P1"]}""",
            """{"instance_id":"cr-zero-p2p","category":"CodeReview","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Review PR","candidate_patch":"diff --git a/A.cs b/A.cs\n","expected_verdict":"Approve"}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) =>
            {
                var wks = Path.Combine(_tempDir, $"wks-{inst.InstanceId}");
                Directory.CreateDirectory(wks);
                return new BenchmarkWorkspaceHandle
                {
                    InstanceId = inst.InstanceId,
                    Category = cat,
                    WorkspacePath = wks,
                    BaseCommit = "abc",
                    ReviewDiff = cat == BenchmarkProblemCategory.CodeReview ? "diff --git a/A.cs b/A.cs\n+x" : null
                };
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            Mock.Of<IBenchmarkVerifier>(),
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var progress = new List<string>();
        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progress.Add);

        Assert.True(report.AllPassed);
        Assert.Equal(3, report.PassedCount);
        Assert.Equal(0, report.FailedCount);
        Assert.Equal(3, report.WarningCount);
        Assert.Equal(1, report.InstancesWithWarningsCount);

        var warned = report.Results[0];
        Assert.True(warned.Passed);
        Assert.Equal(3, warned.Warnings.Count);
        Assert.Contains(warned.Warnings, w => w.Contains("verbatim duplicated", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warned.Warnings, w => w.Contains("external image URL", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warned.Warnings, w => w.Contains("zero pass_to_pass", StringComparison.OrdinalIgnoreCase));

        Assert.Empty(report.Results[1].Warnings);
        Assert.Empty(report.Results[2].Warnings);

        Assert.Contains(progress, l => l.StartsWith("[PASS] impl-warnings ", StringComparison.Ordinal));
        Assert.Equal(3, progress.Count(l => l.StartsWith("[WARN] impl-warnings:", StringComparison.Ordinal)));

        var command = new DatasetValidateCommand(validator, _loader);
        var cmdLines = new List<string>();
        var exitCode = await command.ExecuteAsync(
            new DatasetValidateCommandOptions { DatasetPath = datasetPath, VerifyWithTests = false },
            cmdLines.Add);
        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.Contains(cmdLines, l => l.Contains("3/3 passed, 0 failed, 3 warning(s).", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateAsync_ClearsImageWarningsWhenManifestStripsExternalImages_AndKeepsUnreviewedWarnings()
    {
        var datasetPath = Path.Combine(_tempDir, "img-manifest-overlay.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug\n\n**Screenshots**\n\n![img](https://github.com/o/r/assets/1/a.png)","patch":"diff gold","fail_to_pass":["T1"],"pass_to_pass":["P1"]}""");

        var unstrippedManifestPath = Path.Combine(_tempDir, "unstripped.manifest.json");
        await File.WriteAllTextAsync(unstrippedManifestPath, """
            {
              "suite_name": "unstripped",
              "version": "1.0.0",
              "entries": [
                { "instance_id": "inst-1", "language": "csharp" }
              ]
            }
            """);

        var strippedManifestPath = Path.Combine(_tempDir, "stripped.manifest.json");
        await File.WriteAllTextAsync(strippedManifestPath, """
            {
              "suite_name": "stripped",
              "version": "1.0.0",
              "entries": [
                {
                  "instance_id": "inst-1",
                  "language": "csharp",
                  "strip_external_images": true,
                  "problem_statement_addendum": "Text repro added."
                }
              ]
            }
            """);

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) =>
            {
                var wks = Path.Combine(_tempDir, $"wks-{inst.InstanceId}");
                Directory.CreateDirectory(wks);
                return new BenchmarkWorkspaceHandle
                {
                    InstanceId = inst.InstanceId,
                    Category = cat,
                    WorkspacePath = wks,
                    BaseCommit = "abc"
                };
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            Mock.Of<IBenchmarkVerifier>(),
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var unstrippedReport = await validator.ValidateAsync(
            datasetPath,
            null,
            null,
            null,
            verifyWithTests: false,
            progressCallback: null,
            manifestPath: unstrippedManifestPath);
        Assert.True(unstrippedReport.AllPassed);
        Assert.Equal(1, unstrippedReport.WarningCount);
        Assert.Contains(unstrippedReport.Results[0].Warnings, w => w.Contains("external image URL", StringComparison.OrdinalIgnoreCase));

        var strippedReport = await validator.ValidateAsync(
            datasetPath,
            null,
            null,
            null,
            verifyWithTests: false,
            progressCallback: null,
            manifestPath: strippedManifestPath);
        Assert.True(strippedReport.AllPassed);
        Assert.Equal(0, strippedReport.WarningCount);
        Assert.Empty(strippedReport.Results[0].Warnings);

        var overlaid = await _loader.LoadAsync(datasetPath, manifestPath: strippedManifestPath);
        Assert.Equal("Bug\n\nText repro added.", overlaid[0].ProblemStatement);
    }

    [Fact]
    public async Task ValidateAsync_Implementation_GuardsPassToPassOnBaseWhenParsedOutcomesExistAndToleratesZeroParsedOutcomes()
    {
        var datasetPath = Path.Combine(_tempDir, "impl-p2p-guard.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"impl-p2p-fails","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","patch":"diff gold1","test_patch":"diff test1","fail_to_pass":["F2P"],"pass_to_pass":["P2P_Modified","P2P_Ok"]}""",
            """{"instance_id":"impl-base-compile-err","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","patch":"diff gold2","test_patch":"diff test2","fail_to_pass":["F2P"],"pass_to_pass":["P2P_Ok"]}"""
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) => new BenchmarkWorkspaceHandle
            {
                InstanceId = inst.InstanceId,
                Category = cat,
                WorkspacePath = Path.Combine(_tempDir, inst.InstanceId),
                BaseCommit = "abc"
            });

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-p2p-fails"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                null,
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 2,
                ParsedOutcomeCount = 3,
                FailedTests = ["F2P", "P2P_Modified"]
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-base-compile-err"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                null,
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                PassToPassPassed = 0,
                PassToPassTotal = 1,
                ParsedOutcomeCount = 0,
                FailedTests = ["F2P", "P2P_Ok"],
                ErrorMessage = "Test command exited with code 1 and produced no parsed test results."
            });

        verifier
            .Setup(v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-base-compile-err"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff gold2",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                FailToPassPassed = 1,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 1,
                ParsedOutcomeCount = 2
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        Assert.False(report.Results[0].Passed);
        Assert.Contains("PassToPass invariant violated", report.Results[0].ErrorMessage);
        Assert.Contains("P2P_Modified", report.Results[0].ErrorMessage);
        verifier.Verify(
            v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-p2p-fails"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff gold1",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()),
            Times.Never);

        Assert.True(report.Results[1].Passed);
        verifier.Verify(
            v => v.RunImplementationTestsAsync(
                It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-base-compile-err"),
                It.IsAny<BenchmarkWorkspaceHandle>(),
                "diff gold2",
                ExecutionMode.ContainerSandbox,
                false,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ValidateAsync_EmitsWarningsForHtmlImgAndPrefixDuplicate_AndIgnoresCodeBlockImages()
    {
        var datasetPath = Path.Combine(_tempDir, "html-and-prefix-hygiene.jsonl");
        var issueBlock = "First line of a multi-line bug report\nSecond line describing the reproduction steps.";
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            System.Text.Json.JsonSerializer.Serialize(new
            {
                instance_id = "warn-html-prefix",
                category = "Implementation",
                language = "python",
                repo = "owner/repo",
                base_commit = "abc",
                problem_statement = $"{issueBlock}\n{issueBlock}\nTrailing PR title\n\n<img alt=\"shot\" src=\"https://example.com/a.png\">",
                patch = "diff gold",
                fail_to_pass = new[] { "T1" },
                pass_to_pass = new[] { "P1" }
            }),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                instance_id = "clean-code-img",
                category = "Implementation",
                language = "typescript",
                repo = "owner/repo",
                base_commit = "abc",
                problem_statement = "HTML example:\n\n```html\n<img src=\"https://example.com/example.png\">\n```\n\nInline `<img src='https://example.com/inline.png'>`.",
                patch = "diff gold",
                fail_to_pass = new[] { "T1" },
                pass_to_pass = new[] { "P1" }
            })
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) =>
            {
                var wks = Path.Combine(_tempDir, $"wks-{inst.InstanceId}");
                Directory.CreateDirectory(wks);
                return new BenchmarkWorkspaceHandle
                {
                    InstanceId = inst.InstanceId,
                    Category = cat,
                    WorkspacePath = wks,
                    BaseCommit = "abc"
                };
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            Mock.Of<IBenchmarkVerifier>(),
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);

        Assert.True(report.AllPassed);
        Assert.Equal(2, report.Results[0].Warnings.Count);
        Assert.Contains(report.Results[0].Warnings, w => w.Contains("verbatim duplicated", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Results[0].Warnings, w => w.Contains("1 external image URL", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(report.Results[1].Warnings);
    }

    [Fact]
    public async Task ValidateAsync_HtmlImgAttributeAndTrailingSpaceDuplicateHygieneWarnings()
    {
        var datasetPath = Path.Combine(_tempDir, "html-attr-and-trailing-dup.jsonl");
        var issueWithTrailingSpaces = "First line of a multi-line bug report\nSecond line with trailing spaces   ";
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            System.Text.Json.JsonSerializer.Serialize(new
            {
                instance_id = "local-img-attrs",
                category = "Implementation",
                language = "typescript",
                repo = "owner/repo",
                base_commit = "abc",
                problem_statement = "Local lazy <img src=\"./local.png\" data-src=\"https://example.com/lazy.png\" /> and alt <img src=\"./local2.png\" alt=\"src='https://example.com/x.png'\" />.",
                patch = "diff gold",
                fail_to_pass = new[] { "T1" },
                pass_to_pass = new[] { "P1" }
            }),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                instance_id = "unquoted-img-and-trailing-dup",
                category = "Implementation",
                language = "csharp",
                repo = "owner/repo",
                base_commit = "abc",
                problem_statement = $"{issueWithTrailingSpaces}\n{issueWithTrailingSpaces}\nTrailing PR title\n\n<img src=https://example.com/shot.png>",
                patch = "diff gold",
                fail_to_pass = new[] { "T1" },
                pass_to_pass = new[] { "P1" }
            })
        ]));

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) =>
            {
                var wks = Path.Combine(_tempDir, $"wks-{inst.InstanceId}");
                Directory.CreateDirectory(wks);
                return new BenchmarkWorkspaceHandle
                {
                    InstanceId = inst.InstanceId,
                    Category = cat,
                    WorkspacePath = wks,
                    BaseCommit = "abc"
                };
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            Mock.Of<IBenchmarkVerifier>(),
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: false, progressCallback: null);

        Assert.True(report.AllPassed);
        Assert.Empty(report.Results[0].Warnings);
        Assert.Equal(2, report.Results[1].Warnings.Count);
        Assert.Contains(report.Results[1].Warnings, w => w.Contains("verbatim duplicated", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Results[1].Warnings, w => w.Contains("1 external image URL", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DatasetValidateCommand_WriteSummary_FiltersByLanguageAndStopsOnFailure()
    {
        var datasetPath = Path.Combine(_tempDir, "multi-lang.jsonl");
        var outDir = Path.Combine(_tempDir, "summary-out");
        await File.WriteAllLinesAsync(datasetPath,
        [
            """{"instance_id":"py-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Fix 1","patch":"diff1"}""",
            """{"instance_id":"py-2","category":"Implementation","language":"python","repo":"p/2","base_commit":"abc","problem_statement":"Fix 2","patch":"diff2"}""",
            """{"instance_id":"cs-1","category":"Implementation","language":"csharp","repo":"c/1","base_commit":"abc","problem_statement":"Fix 3","patch":"diff3"}"""
        ]);

        var validatorMock = new Mock<IBenchmarkDatasetValidator>();
        validatorMock
            .Setup(v => v.ValidateInstancesAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<BenchmarkInstance>>(),
                It.IsAny<BenchmarkProblemCategory?>(),
                It.IsAny<bool>(),
                It.IsAny<int>(),
                It.IsAny<bool>(),
                It.IsAny<Action<string>?>(),
                It.IsAny<Action<BenchmarkInstanceValidationResult>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, IReadOnlyList<BenchmarkInstance>, BenchmarkProblemCategory?, bool, int, bool, Action<string>?, Action<BenchmarkInstanceValidationResult>?, CancellationToken>(
                (_, instances, _, _, _, stopOnFailure, progress, onCompleted, _) =>
                {
                    var results = new List<BenchmarkInstanceValidationResult>();
                    foreach (var inst in instances)
                    {
                        var passed = inst.InstanceId != "py-1";
                        var r = new BenchmarkInstanceValidationResult
                        {
                            InstanceId = inst.InstanceId,
                            Category = BenchmarkProblemCategory.Implementation,
                            Language = inst.Language,
                            Repo = inst.Repo,
                            Passed = passed,
                            Summary = passed ? "ok" : null,
                            ErrorMessage = passed ? null : "boom",
                            DurationMs = 50
                        };
                        results.Add(r);
                        progress?.Invoke($"[{(passed ? "PASS" : "FAIL")}] {inst.InstanceId} (Implementation, {inst.Language}, 50 ms): {(passed ? "ok" : "boom")}");
                        onCompleted?.Invoke(r);
                        if (stopOnFailure && !passed)
                        {
                            break;
                        }
                    }

                    return Task.FromResult(new BenchmarkDatasetValidationReport
                    {
                        DatasetPath = datasetPath,
                        Results = results
                    });
                });

        var command = new DatasetValidateCommand(validatorMock.Object, _loader);
        var logs = new List<string>();
        var exitCode = await command.ExecuteAsync(
            new DatasetValidateCommandOptions
            {
                DatasetPath = datasetPath,
                DatasetExplicit = true,
                OutputDirectory = outDir,
                VerifyWithTests = false,
                VerifyFlagExplicit = true,
                StopOnFailure = true,
                WriteSummary = true,
                RerunCommandPrefix = "./benchmarks/validate-golden.sh",
                LanguageFilters = { "python" }
            },
            logs.Add);

        Assert.Equal(BenchmarkCliConstants.ExitFailure, exitCode);
        Assert.Contains(logs, l => l.StartsWith("OUT_DIR=", StringComparison.Ordinal));

        using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outDir, "summary.json")));
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("total_selected").GetInt32());
        Assert.Equal(0, root.GetProperty("passed").GetInt32());
        Assert.Equal(1, root.GetProperty("failed").GetInt32());
        Assert.Equal(1, root.GetProperty("pending").GetInt32());

        var summaryMd = await File.ReadAllTextAsync(Path.Combine(outDir, "summary.md"));
        Assert.Contains("```bash", summaryMd);
        Assert.Contains("./benchmarks/validate-golden.sh", summaryMd);
        Assert.DoesNotContain("cs-1", summaryMd);
    }

    [Fact]
    public async Task DatasetValidateCommand_ResumeNoVerifyWithExplicitVerify_ThrowsBenchmarkDatasetException()
    {
        var datasetPath = Path.Combine(_tempDir, "resume-noverify.jsonl");
        var resumeDir = Path.Combine(_tempDir, "resume-noverify-dir");
        Directory.CreateDirectory(resumeDir);
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Fix","patch":"diff"}""");

        await File.WriteAllTextAsync(Path.Combine(resumeDir, "summary.json"), JsonSerializer.Serialize(new
        {
            suite = "resume-noverify",
            dataset = datasetPath,
            manifest = "",
            verify_with_tests = false,
            results = Array.Empty<object>()
        }));

        var command = new DatasetValidateCommand(Mock.Of<IBenchmarkDatasetValidator>(), _loader);
        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            command.ExecuteAsync(
                new DatasetValidateCommandOptions
                {
                    ResumeFrom = resumeDir,
                    VerifyWithTests = true,
                    VerifyFlagExplicit = true
                },
                _ => { }));

        Assert.Contains("--no-verify", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DatasetValidateCommand_ResumeVerifyWithExplicitNoVerify_WritesToNewOutDirWithoutClobberingSource()
    {
        var datasetPath = Path.Combine(_tempDir, "resume-verify-downgrade.jsonl");
        var sourceOutDir = Path.Combine(_tempDir, "source-verify-dir");
        Directory.CreateDirectory(sourceOutDir);
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Fix","patch":"diff"}""");

        var sourceSummaryPath = Path.Combine(sourceOutDir, "summary.json");
        await File.WriteAllTextAsync(sourceSummaryPath, JsonSerializer.Serialize(new
        {
            suite = "resume-verify-downgrade",
            dataset = datasetPath,
            manifest = "",
            verify_with_tests = true,
            results = new[]
            {
                new { instance_id = "inst-1", category = "Implementation", language = "python", repo = "p/1", status = "Passed", duration_ms = 10, resumed = false, detail = "ok" }
            }
        }));

        var command = new DatasetValidateCommand(Mock.Of<IBenchmarkDatasetValidator>(), _loader);
        var logs = new List<string>();
        string? generatedOutDir = null;
        try
        {
            var exitCode = await command.ExecuteAsync(
                new DatasetValidateCommandOptions
                {
                    ResumeFrom = sourceOutDir,
                    VerifyWithTests = false,
                    VerifyFlagExplicit = true,
                    WriteSummary = true
                },
                logs.Add);

            Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
            var outLine = Assert.Single(logs, l => l.StartsWith("OUT_DIR=", StringComparison.Ordinal));
            generatedOutDir = outLine["OUT_DIR=".Length..].Trim();
            Assert.NotEqual(Path.GetFullPath(sourceOutDir), Path.GetFullPath(generatedOutDir));

            using var sourceDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sourceSummaryPath));
            Assert.True(sourceDoc.RootElement.GetProperty("verify_with_tests").GetBoolean());

            using var newDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(generatedOutDir, "summary.json")));
            Assert.False(newDoc.RootElement.GetProperty("verify_with_tests").GetBoolean());
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(generatedOutDir) && Directory.Exists(generatedOutDir))
            {
                Directory.Delete(generatedOutDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DatasetValidateCommand_ResumeWithEmptyManifest_DoesNotAutoDiscoverAdjacentManifest()
    {
        var suiteDir = Path.Combine(_tempDir, "adj-resume");
        Directory.CreateDirectory(suiteDir);
        var datasetPath = Path.Combine(suiteDir, "custom-suite.jsonl");
        var adjacentManifestPath = Path.Combine(suiteDir, "custom-suite.manifest.json");
        var outDir = Path.Combine(_tempDir, "adj-resume-out");
        Directory.CreateDirectory(outDir);

        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Original prompt","patch":"diff"}""");
        await File.WriteAllTextAsync(adjacentManifestPath, """
        {
          "suite_name": "custom-suite",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "inst-1",
              "category": "Implementation",
              "language": "python",
              "problem_statement_addendum": "Should not be overlaid when resume has empty manifest"
            }
          ]
        }
        """);

        await File.WriteAllTextAsync(Path.Combine(outDir, "summary.json"), JsonSerializer.Serialize(new
        {
            suite = "custom-suite",
            dataset = datasetPath,
            manifest = "",
            verify_with_tests = false,
            results = Array.Empty<object>()
        }));

        IReadOnlyList<BenchmarkInstance>? validatedInstances = null;
        var validatorMock = new Mock<IBenchmarkDatasetValidator>();
        validatorMock
            .Setup(v => v.ValidateInstancesAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<BenchmarkInstance>>(),
                It.IsAny<BenchmarkProblemCategory?>(),
                It.IsAny<bool>(),
                It.IsAny<int>(),
                It.IsAny<bool>(),
                It.IsAny<Action<string>?>(),
                It.IsAny<Action<BenchmarkInstanceValidationResult>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, IReadOnlyList<BenchmarkInstance>, BenchmarkProblemCategory?, bool, int, bool, Action<string>?, Action<BenchmarkInstanceValidationResult>?, CancellationToken>(
                (_, instances, _, _, _, _, _, onCompleted, _) =>
                {
                    validatedInstances = instances;
                    var r = new BenchmarkInstanceValidationResult
                    {
                        InstanceId = instances[0].InstanceId,
                        Category = BenchmarkProblemCategory.Implementation,
                        Language = instances[0].Language,
                        Repo = instances[0].Repo,
                        Passed = true,
                        Summary = "ok",
                        DurationMs = 5
                    };
                    onCompleted?.Invoke(r);
                    return Task.FromResult(new BenchmarkDatasetValidationReport { DatasetPath = datasetPath, Results = [r] });
                });

        var command = new DatasetValidateCommand(validatorMock.Object, _loader);
        var exitCode = await command.ExecuteAsync(
            new DatasetValidateCommandOptions
            {
                ResumeFrom = outDir,
                WriteSummary = true
            },
            _ => { });

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.NotNull(validatedInstances);
        var inst = Assert.Single(validatedInstances);
        Assert.Equal("Original prompt", inst.ProblemStatement);

        using var summaryDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outDir, "summary.json")));
        Assert.Equal(string.Empty, summaryDoc.RootElement.GetProperty("manifest").GetString());
    }

    [Fact]
    public async Task DatasetValidateCommand_AdjacentManifest_PreferredAndRecordedInSummary()
    {
        var suiteDir = Path.Combine(_tempDir, "adj-manifest");
        Directory.CreateDirectory(suiteDir);
        var datasetPath = Path.Combine(suiteDir, "local-suite.jsonl");
        var adjacentManifestPath = Path.Combine(suiteDir, "local-suite.manifest.json");
        var outDir = Path.Combine(_tempDir, "adj-manifest-out");

        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Original prompt","patch":"diff"}""");
        await File.WriteAllTextAsync(adjacentManifestPath, """
        {
          "suite_name": "local-suite",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "inst-1",
              "category": "Implementation",
              "language": "python",
              "problem_statement_addendum": "Adjacent addendum"
            }
          ]
        }
        """);

        IReadOnlyList<BenchmarkInstance>? validatedInstances = null;
        var validatorMock = new Mock<IBenchmarkDatasetValidator>();
        validatorMock
            .Setup(v => v.ValidateInstancesAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<BenchmarkInstance>>(),
                It.IsAny<BenchmarkProblemCategory?>(),
                It.IsAny<bool>(),
                It.IsAny<int>(),
                It.IsAny<bool>(),
                It.IsAny<Action<string>?>(),
                It.IsAny<Action<BenchmarkInstanceValidationResult>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, IReadOnlyList<BenchmarkInstance>, BenchmarkProblemCategory?, bool, int, bool, Action<string>?, Action<BenchmarkInstanceValidationResult>?, CancellationToken>(
                (_, instances, _, _, _, _, _, onCompleted, _) =>
                {
                    validatedInstances = instances;
                    var r = new BenchmarkInstanceValidationResult
                    {
                        InstanceId = instances[0].InstanceId,
                        Category = BenchmarkProblemCategory.Implementation,
                        Language = instances[0].Language,
                        Repo = instances[0].Repo,
                        Passed = true,
                        Summary = "ok",
                        DurationMs = 5
                    };
                    onCompleted?.Invoke(r);
                    return Task.FromResult(new BenchmarkDatasetValidationReport { DatasetPath = datasetPath, Results = [r] });
                });

        var command = new DatasetValidateCommand(validatorMock.Object, _loader);
        var exitCode = await command.ExecuteAsync(
            new DatasetValidateCommandOptions
            {
                DatasetPath = datasetPath,
                DatasetExplicit = true,
                OutputDirectory = outDir,
                VerifyWithTests = false,
                VerifyFlagExplicit = true,
                WriteSummary = true
            },
            _ => { });

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.NotNull(validatedInstances);
        Assert.Contains("Adjacent addendum", Assert.Single(validatedInstances).ProblemStatement, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outDir, "summary.json")));
        Assert.Equal(Path.GetFullPath(adjacentManifestPath), doc.RootElement.GetProperty("manifest").GetString());
    }

    [Fact]
    public async Task DatasetValidateCommand_ResumeWithDifferentDataset_ResolvesNewTargetAndDoesNotClobberResumeDir()
    {
        var dataset1 = Path.Combine(_tempDir, "ds1.jsonl");
        var dataset2 = Path.Combine(_tempDir, "ds2.jsonl");
        var sourceOutDir = Path.Combine(_tempDir, "resume-source");
        Directory.CreateDirectory(sourceOutDir);

        await File.WriteAllTextAsync(dataset1,
            """{"instance_id":"inst-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Fix 1","patch":"diff"}""");
        await File.WriteAllTextAsync(dataset2,
            """{"instance_id":"inst-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Fix 1","patch":"diff"}""");

        var sourceSummaryPath = Path.Combine(sourceOutDir, "summary.json");
        await File.WriteAllTextAsync(sourceSummaryPath, JsonSerializer.Serialize(new
        {
            suite = "ds1",
            dataset = dataset1,
            manifest = "",
            verify_with_tests = false,
            results = Array.Empty<object>()
        }));

        var options = new DatasetValidateCommandOptions
        {
            ResumeFrom = sourceOutDir,
            DatasetPath = dataset2,
            DatasetExplicit = true
        };

        var context = DatasetValidateCommand.ResolveValidationContext(options);
        Assert.Equal(Path.GetFullPath(dataset2), context.DatasetPath);
        Assert.Equal("ds2", context.Suite);
        Assert.NotEqual(Path.GetFullPath(sourceOutDir), Path.GetFullPath(context.OutDirectory));
    }

    [Fact]
    public async Task DatasetValidateCommand_InvalidFilter_DoesNotCreateOrphanOutputDirectory()
    {
        var datasetPath = Path.Combine(_tempDir, "filter-fail.jsonl");
        var outDir = Path.Combine(_tempDir, "should-not-exist-out");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Fix","patch":"diff"}""");

        var command = new DatasetValidateCommand(Mock.Of<IBenchmarkDatasetValidator>(), _loader);

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            command.ExecuteAsync(
                new DatasetValidateCommandOptions
                {
                    DatasetPath = datasetPath,
                    DatasetExplicit = true,
                    OutputDirectory = outDir,
                    WriteSummary = true,
                    VerifyWithTests = false,
                    VerifyFlagExplicit = true,
                    FilterInstanceIds = { "nonexistent-id" }
                },
                _ => { }));

        Assert.False(Directory.Exists(outDir));
    }

    [Fact]
    public async Task DatasetValidateCommand_LanguageFilterWithoutWriteSummaryOrOutDir_DoesNotPersistArtifacts()
    {
        var datasetPath = Path.Combine(_tempDir, "no-persist.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"py-1","category":"Implementation","language":"python","repo":"p/1","base_commit":"abc","problem_statement":"Fix","patch":"diff"}""");

        var validatorMock = new Mock<IBenchmarkDatasetValidator>();
        validatorMock
            .Setup(v => v.ValidateInstancesAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<BenchmarkInstance>>(),
                It.IsAny<BenchmarkProblemCategory?>(),
                It.IsAny<bool>(),
                It.IsAny<int>(),
                It.IsAny<bool>(),
                It.IsAny<Action<string>?>(),
                It.IsAny<Action<BenchmarkInstanceValidationResult>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, IReadOnlyList<BenchmarkInstance>, BenchmarkProblemCategory?, bool, int, bool, Action<string>?, Action<BenchmarkInstanceValidationResult>?, CancellationToken>(
                (_, instances, _, _, _, _, _, onCompleted, _) =>
                {
                    var r = new BenchmarkInstanceValidationResult
                    {
                        InstanceId = instances[0].InstanceId,
                        Category = BenchmarkProblemCategory.Implementation,
                        Language = instances[0].Language,
                        Repo = instances[0].Repo,
                        Passed = true,
                        Summary = "ok",
                        DurationMs = 5
                    };
                    onCompleted?.Invoke(r);
                    return Task.FromResult(new BenchmarkDatasetValidationReport { DatasetPath = datasetPath, Results = [r] });
                });

        var command = new DatasetValidateCommand(validatorMock.Object, _loader);
        var logs = new List<string>();
        var exitCode = await command.ExecuteAsync(
            new DatasetValidateCommandOptions
            {
                DatasetPath = datasetPath,
                DatasetExplicit = true,
                VerifyWithTests = false,
                VerifyFlagExplicit = true,
                WriteSummary = false,
                LanguageFilters = { "python" }
            },
            logs.Add);

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.DoesNotContain(logs, l => l.StartsWith("OUT_DIR=", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.Contains("Summary JSON:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DatasetValidateCommand_ResolveEffectiveVerifyWithTests_InheritsNoVerifyFromResumeSummary()
    {
        var resumeDir = Path.Combine(_tempDir, "resume-effective-verify");
        Directory.CreateDirectory(resumeDir);
        await File.WriteAllTextAsync(Path.Combine(resumeDir, "summary.json"), JsonSerializer.Serialize(new
        {
            suite = "s",
            dataset = "d.jsonl",
            manifest = "",
            verify_with_tests = false,
            results = Array.Empty<object>()
        }));

        var inherited = DatasetValidateCommand.ResolveEffectiveVerifyWithTests(new DatasetValidateCommandOptions
        {
            ResumeFrom = resumeDir,
            VerifyWithTests = true,
            VerifyFlagExplicit = false
        });
        Assert.False(inherited);

        var overridden = DatasetValidateCommand.ResolveEffectiveVerifyWithTests(new DatasetValidateCommandOptions
        {
            ResumeFrom = resumeDir,
            VerifyWithTests = true,
            VerifyFlagExplicit = true
        });
        Assert.True(overridden);
    }

    [Fact]
    public async Task ValidationSummaryWriter_LoadResumeSummary_HandlesCaseInsensitiveManifestProperty()
    {
        var resumeDir = Path.Combine(_tempDir, "resume-ci-manifest");
        Directory.CreateDirectory(resumeDir);
        await File.WriteAllTextAsync(Path.Combine(resumeDir, "summary.json"), """
        {
          "Suite": "s",
          "Dataset": "d.jsonl",
          "Manifest": "",
          "Verify_With_Tests": false,
          "Results": []
        }
        """);

        var state = BenchmarkDatasetValidationSummaryWriter.LoadResumeSummary(resumeDir);
        Assert.True(state.HasManifestProperty);
        Assert.Equal(string.Empty, state.Manifest);
        Assert.False(state.VerifyWithTests);
    }

    [Fact]
    public void ValidationSummaryWriter_FormatRerunCommand_EscapesPowerShellMetacharactersAndClampsNegativeDuration()
    {
        Assert.Equal("0 ms", BenchmarkDatasetValidationSummaryWriter.FormatDurationText(-42));

        var cmd = BenchmarkDatasetValidationSummaryWriter.FormatRerunCommand(
            @".\benchmarks\validate-golden.ps1",
            "my suite $x",
            @"C:\tmp\my `dir\$test\ds"".jsonl",
            @"C:\tmp\m$1.manifest.json",
            useDatasetFlag: true,
            emitManifestFlag: true,
            verifyWithTests: false,
            filterCsv: "id$1",
            resumeDir: null,
            concurrency: 2);

        Assert.Contains("-Dataset \"C:\\tmp\\my ``dir\\`$test\\ds`\".jsonl\"", cmd, StringComparison.Ordinal);
        Assert.Contains("-Manifest \"C:\\tmp\\m`$1.manifest.json\"", cmd, StringComparison.Ordinal);
        Assert.Contains("-Filter \"id`$1\"", cmd, StringComparison.Ordinal);
        Assert.Contains("-Concurrency 2", cmd, StringComparison.Ordinal);
        Assert.Contains("-NoVerify", cmd, StringComparison.Ordinal);

        var suiteCmd = BenchmarkDatasetValidationSummaryWriter.FormatRerunCommand(
            @".\benchmarks\validate-golden.ps1",
            "my suite $x",
            "ds.jsonl",
            string.Empty,
            useDatasetFlag: false,
            emitManifestFlag: false,
            verifyWithTests: true,
            filterCsv: null,
            resumeDir: null,
            concurrency: 1);

        Assert.Contains("-Suite \"my suite `$x\"", suiteCmd, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateInstancesAsync_EmptyDatasetPath_ThrowsBenchmarkDatasetException()
    {
        var validator = new BenchmarkDatasetValidator(
            _loader,
            Mock.Of<IBenchmarkWorkspaceManager>(),
            Mock.Of<IBenchmarkVerifier>(),
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            validator.ValidateInstancesAsync(
                string.Empty,
                Array.Empty<BenchmarkInstance>(),
                categoryOverride: null,
                verifyWithTests: false,
                concurrency: 1,
                stopOnFailure: false,
                progressCallback: null,
                onInstanceCompleted: null));
    }

    [Fact]
    public async Task ValidateAsync_Implementation_DistinguishesCaseOnlyFailToPassAndPassToPassSiblingsOnBaseCommit()
    {
        var datasetPath = Path.Combine(_tempDir, "case-only-f2p-p2p.jsonl");
        const string f2pName = "supports http with nodejs compression algorithms GZIP decompression should support decompression";
        const string p2pName = "supports http with nodejs compression algorithms gzip decompression should support decompression";

        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(new
        {
            instance_id = "axios__axios-5892",
            category = "Implementation",
            language = "javascript",
            repo = "axios/axios",
            base_commit = "abc",
            problem_statement = "Support uppercase GZIP header",
            patch = "diff gold",
            fail_to_pass = new[] { f2pName },
            pass_to_pass = new[] { p2pName }
        }));

        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "axios__axios-5892",
            Category = BenchmarkProblemCategory.Implementation,
            WorkspacePath = Path.Combine(_tempDir, "wks-axios"),
            BaseCommit = "abc"
        };

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager
            .Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, null, ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                ParsedOutcomeCount = 2,
                FailToPassPassed = 0,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 1,
                FailedTests = [f2pName]
            });
        verifier
            .Setup(v => v.RunImplementationTestsAsync(It.IsAny<BenchmarkInstance>(), handle, "diff gold", ExecutionMode.ContainerSandbox, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                ParsedOutcomeCount = 2,
                FailToPassPassed = 1,
                FailToPassTotal = 1,
                PassToPassPassed = 1,
                PassToPassTotal = 1,
                FailedTests = Array.Empty<string>()
            });

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            CreateDefaultPrewarmer(),
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.True(report.AllPassed, Assert.Single(report.Results).ErrorMessage);
        var result = Assert.Single(report.Results);
        Assert.True(result.Passed);
    }

    [Fact]
    public async Task ValidateAsync_VerifyWithTests_RunsPrewarmAtWorkspaceRootAndFailsFastOnPrewarmFailure()
    {
        var datasetPath = Path.Combine(_tempDir, "prewarm-val.jsonl");
        await File.WriteAllTextAsync(datasetPath, """
        {"instance_id":"pw-1","category":"Implementation","language":"python","repo":"owner/repo","base_commit":"abc","problem_statement":"Bug","patch":"diff1","fail_to_pass":["T1"]}
        """);

        var ws = Path.Combine(_tempDir, "pw-ws");
        Directory.CreateDirectory(ws);
        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "pw-1",
            Category = BenchmarkProblemCategory.Implementation,
            WorkspacePath = ws,
            BaseCommit = "abc"
        };

        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);

        var verifier = new Mock<IBenchmarkVerifier>();
        var prewarmer = new Mock<IBenchmarkDependencyPrewarmer>();
        prewarmer.Setup(p => p.PrewarmAsync(
                It.IsAny<BenchmarkInstance>(),
                ws,
                "/workspace",
                ExecutionMode.ContainerSandbox,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkPrewarmResult(
                Succeeded: false,
                ExtraPathDirectories: Array.Empty<string>(),
                DurationMs: 25,
                DiagnosticOutput: "pip install failed",
                ErrorMessage: "Dependency pre-warm (Python) failed with exit code 1."));

        var validator = new BenchmarkDatasetValidator(
            _loader,
            workspaceManager.Object,
            verifier.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            prewarmer.Object,
            NullLogger<BenchmarkDatasetValidator>.Instance);

        var report = await validator.ValidateAsync(datasetPath, null, null, null, verifyWithTests: true, progressCallback: null);

        Assert.False(report.AllPassed);
        var res = Assert.Single(report.Results);
        Assert.Contains("exit code 1", res.ErrorMessage);
        Assert.Contains("pip install failed", res.ErrorMessage);
        verifier.Verify(v => v.RunImplementationTestsAsync(
            It.IsAny<BenchmarkInstance>(),
            It.IsAny<BenchmarkWorkspaceHandle>(),
            It.IsAny<string?>(),
            It.IsAny<ExecutionMode>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private static IBenchmarkDependencyPrewarmer CreateDefaultPrewarmer()
    {
        var mock = new Mock<IBenchmarkDependencyPrewarmer>();
        mock.Setup(p => p.ResolveCacheOverrides()).Returns(new PackageCacheOverrides());
        mock.Setup(p => p.PrewarmAsync(
                It.IsAny<BenchmarkInstance>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<ExecutionMode>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkPrewarmResult(Succeeded: true, ExtraPathDirectories: Array.Empty<string>(), DurationMs: 0));
        return mock.Object;
    }
}
