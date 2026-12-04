using System.Diagnostics;

namespace NightCodeForge.Benchmark.Cli.Tests.Datasets;

public sealed class RunBenchmarkScriptTests : IDisposable
{
    private readonly string _tempDir;

    public RunBenchmarkScriptTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_run_bench_script_{Guid.NewGuid():N}");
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
    public async Task RunBenchmarkScript_OpenRouterWithoutApiKey_FailsFastWithHelpfulError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Provider", "openrouter", "-Dataset", datasetPath, "-Models", "particle-ai/particle-1:free", "-NoBuild", "-Configuration", GetBuildConfiguration()],
            clearedEnvVars: ["OPENROUTER_API_KEY", "NCF_BENCHMARK_API_KEY", "OPENAI_API_KEY"]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("OPENROUTER_API_KEY", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunBenchmarkScript_ModelsAndConfigTogether_FailsWithMutualExclusionError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        var configPath = Path.Combine(_tempDir, "candidates.json");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");
        await File.WriteAllTextAsync(configPath, """{"candidates":[]}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-Models", "Flint:latest", "-Config", configPath, "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("mutually exclusive", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunBenchmarkScript_MissingConfigFile_FailsFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        var missingConfigPath = Path.Combine(_tempDir, "missing-candidates.json");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-Config", missingConfigPath, "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("not found", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunBenchmarkScript_NegativeLimit_FailsFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-Limit", "-1", "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("-Limit", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunBenchmarkScript_OpenRouterWithLocalEndpointOverride_DoesNotRequireApiKey()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var missingDatasetPath = Path.Combine(_tempDir, "missing-dataset.jsonl");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Provider", "openrouter", "-Endpoint", "http://localhost:8080/v1", "-Dataset", missingDatasetPath, "-Models", "local-model", "-NoBuild", "-Configuration", GetBuildConfiguration()],
            clearedEnvVars: ["OPENROUTER_API_KEY", "NCF_BENCHMARK_API_KEY", "OPENAI_API_KEY"]);

        Assert.NotEqual(0, exitCode);
        Assert.DoesNotContain("OPENROUTER_API_KEY", stderr, StringComparison.Ordinal);
        Assert.Contains("Benchmark dataset not found", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunBenchmarkScript_OpenRouterJudgeWithLocalEndpointOverride_DoesNotRequireApiKey()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var missingDatasetPath = Path.Combine(_tempDir, "missing-dataset.jsonl");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            [
                "-Provider", "ollama",
                "-Dataset", missingDatasetPath,
                "-Models", "qwen3:8b",
                "-JudgeModel", "google/gemma-4-31b-it:free",
                "-JudgeProvider", "openrouter",
                "-JudgeEndpoint", "http://localhost:8080/v1",
                "-NoBuild",
                "-Configuration", GetBuildConfiguration()
            ],
            clearedEnvVars: ["OPENROUTER_API_KEY", "NCF_BENCHMARK_API_KEY", "OPENAI_API_KEY"]);

        Assert.NotEqual(0, exitCode);
        Assert.DoesNotContain("OPENROUTER_API_KEY", stderr, StringComparison.Ordinal);
        Assert.Contains("Benchmark dataset not found", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunBenchmarkScript_OpenRouterJudgeWithoutApiKey_FailsFastWithHelpfulError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            [
                "-Provider", "ollama",
                "-Dataset", datasetPath,
                "-Models", "qwen3:8b",
                "-JudgeModel", "google/gemma-4-31b-it:free",
                "-JudgeProvider", "openrouter",
                "-NoBuild",
                "-Configuration", GetBuildConfiguration()
            ],
            clearedEnvVars: ["OPENROUTER_API_KEY", "NCF_BENCHMARK_API_KEY", "OPENAI_API_KEY"]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("OPENROUTER_API_KEY", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunBenchmarkScript_JudgeProviderWithoutJudgeModel_FailsFastWithJudgeModelError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-JudgeProvider", "openrouter", "-NoBuild", "-Configuration", GetBuildConfiguration()],
            clearedEnvVars: ["OPENROUTER_API_KEY", "NCF_BENCHMARK_API_KEY", "OPENAI_API_KEY"]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("--judge-model", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OPENROUTER_API_KEY", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunBenchmarkScript_ZeroLimit_FailsFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-Limit", "0", "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("-Limit", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunBenchmarkScript_WhitespaceOnlyModels_FailsFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-Models", " , ", "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("-Models", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunBenchmarkScript_PaddedConfigPath_TrimsAndPassesConfigCheck()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var configPath = Path.Combine(_tempDir, "candidates.json");
        var missingDatasetPath = Path.Combine(_tempDir, "missing-dataset.jsonl");
        await File.WriteAllTextAsync(configPath, """{"candidates":[]}""");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", missingDatasetPath, "-Config", $"  {configPath}  ", "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.DoesNotContain("Benchmark candidate config file not found", stderr, StringComparison.Ordinal);
        Assert.Contains("Benchmark dataset not found", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunBenchmarkScript_NonPositiveTimeoutAndConcurrency_FailFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var datasetPath = Path.Combine(_tempDir, "ds.jsonl");
        await File.WriteAllTextAsync(datasetPath, """{"instance_id":"test-1"}""");

        var (timeoutExit, _, timeoutErr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-Timeout", "0", "-NoBuild", "-Configuration", GetBuildConfiguration()]);
        Assert.NotEqual(0, timeoutExit);
        Assert.Contains("--timeout", timeoutErr, StringComparison.OrdinalIgnoreCase);

        var (concExit, _, concErr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", datasetPath, "-Concurrency", "0", "-NoBuild", "-Configuration", GetBuildConfiguration()]);
        Assert.NotEqual(0, concExit);
        Assert.Contains("--concurrency", concErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunBenchmarkScript_OutAlias_IsAcceptedAndReachesDatasetCheck()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var missingDatasetPath = Path.Combine(_tempDir, "missing-ds.jsonl");
        var outDir = Path.Combine(_tempDir, "out-alias");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", missingDatasetPath, "-Out", $"  {outDir}  ", "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Benchmark dataset not found", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunBenchmarkScript_WhitespaceOnlyDataset_FailsFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");

        var (exitCode, _, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            ["-Dataset", "   ", "-Models", "Flint:latest", "-NoBuild", "-Configuration", GetBuildConfiguration()]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("--dataset", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunBenchmarkScript_AstParse_HasZeroSyntaxErrors()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var scriptPath = Path.Combine(FindRepoRoot(), "benchmarks", "run-benchmark.ps1");
        var escapedScriptPath = scriptPath.Replace("'", "''", StringComparison.Ordinal);
        var inlineCheck = $$"""
            Set-StrictMode -Version Latest
            $ErrorActionPreference = 'Stop'
            $tokens = $null
            $errors = $null
            [void][System.Management.Automation.Language.Parser]::ParseFile('{{escapedScriptPath}}', [ref]$tokens, [ref]$errors)
            if ($errors.Count -gt 0) { throw "Parse errors: $($errors | Out-String)" }
            Write-Output 'AST_OK'
            """;

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(inlineCheck);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start powershell.exe.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        Assert.True(process.ExitCode == 0, $"AST check failed (exit {process.ExitCode}).\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.Contains("AST_OK", stdout, StringComparison.Ordinal);
    }

    private static string GetBuildConfiguration() =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunPowerShellScriptAsync(
        string scriptPath,
        IReadOnlyList<string> args,
        IReadOnlyList<string>? clearedEnvVars = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (clearedEnvVars != null)
        {
            foreach (var envVar in clearedEnvVars)
            {
                psi.Environment.Remove(envVar);
            }
        }

        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start powershell.exe.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "benchmarks", "run-benchmark.ps1")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing benchmarks/run-benchmark.ps1.");
    }
}
