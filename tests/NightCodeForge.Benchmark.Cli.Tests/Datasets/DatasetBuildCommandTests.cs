using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Moq;
using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Commands;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using Parquet.Schema;
using Parquet.Serialization;

namespace NightCodeForge.Benchmark.Cli.Tests.Datasets;

public sealed class DatasetBuildCommandTests : IDisposable
{
    private readonly string _tempDir;

    public DatasetBuildCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_dataset_build_{Guid.NewGuid():N}");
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
    public async Task CsvToJsonlConverter_ConvertsMultilineQuotedUtf8BomCsvToStrictUtf8NoBomJsonl()
    {
        var csvPath = Path.Combine(_tempDir, "input.csv");
        var jsonlPath = Path.Combine(_tempDir, "out", "converted.jsonl");

        var csvText =
            "instance_id,problem_statement,patch\r\n" +
            "id-1,\"Line one\n\"\"quoted\"\" café — Ω\",\"diff --git a/a.cs b/a.cs\n-a\n+b\"\r\n" +
            "id-2,Simple,diff2\n";

        var utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(csvPath, csvText, utf8WithBom);

        var count = await CsvToJsonlConverter.ConvertAsync(csvPath, jsonlPath);

        Assert.Equal(2, count);
        var bytes = await File.ReadAllBytesAsync(jsonlPath);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "Output must not contain UTF-8 BOM.");
        Assert.DoesNotContain((byte)'\r', bytes);

        var lines = await File.ReadAllLinesAsync(jsonlPath);
        Assert.Equal(2, lines.Length);

        using var doc1 = JsonDocument.Parse(lines[0]);
        Assert.Equal("id-1", doc1.RootElement.GetProperty("instance_id").GetString());
        Assert.Equal("Line one\n\"quoted\" café — Ω", doc1.RootElement.GetProperty("problem_statement").GetString());
        Assert.Equal("diff --git a/a.cs b/a.cs\n-a\n+b", doc1.RootElement.GetProperty("patch").GetString());

        using var doc2 = JsonDocument.Parse(lines[1]);
        Assert.Equal("id-2", doc2.RootElement.GetProperty("instance_id").GetString());
        Assert.Equal("Simple", doc2.RootElement.GetProperty("problem_statement").GetString());
    }

    [Fact]
    public async Task ParquetToJsonlConverter_ConvertsParquetToStrictUtf8NoBomJsonl()
    {
        var parquetPath = Path.Combine(_tempDir, "input.parquet");
        var jsonlPath = Path.Combine(_tempDir, "out", "parquet.jsonl");

        var schema = new ParquetSchema(
            new DataField<string>("instance_id"),
            new DataField<string>("repo"),
            new DataField<string>("base_commit"));

        var rows = new List<IDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["instance_id"] = "py-1", ["repo"] = "psf/requests", ["base_commit"] = "aaa111" },
            new Dictionary<string, object?> { ["instance_id"] = "py-2", ["repo"] = "pallets/flask", ["base_commit"] = "bbb222" }
        };

        await using (var fs = File.Create(parquetPath))
        {
            await ParquetSerializer.SerializeUntypedAsync(rows, schema, fs);
        }

        var count = await ParquetToJsonlConverter.ConvertAsync(parquetPath, jsonlPath);

        Assert.Equal(2, count);
        var bytes = await File.ReadAllBytesAsync(jsonlPath);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "Output must not contain UTF-8 BOM.");
        Assert.DoesNotContain((byte)'\r', bytes);

        var lines = await File.ReadAllLinesAsync(jsonlPath);
        Assert.Equal(2, lines.Length);

        using var doc1 = JsonDocument.Parse(lines[0]);
        Assert.Equal("py-1", doc1.RootElement.GetProperty("instance_id").GetString());
        Assert.Equal("psf/requests", doc1.RootElement.GetProperty("repo").GetString());
    }

    [Fact]
    public async Task DatasetBuildCommand_DownloadsConvertsImportsAndMergesSuite()
    {
        var manifestDir = Path.Combine(_tempDir, "manifests");
        var rawDir = Path.Combine(_tempDir, "raw");
        var outDir = Path.Combine(_tempDir, "datasets");
        Directory.CreateDirectory(manifestDir);

        await File.WriteAllTextAsync(Path.Combine(manifestDir, "v1-smoke.manifest.json"), """
        {
          "suite_name": "v1-smoke",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "cs-001", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp" },
            { "instance_id": "py-001", "source": "swebench-verified", "category": "Implementation", "language": "python" }
          ]
        }
        """);

        var downloaderMock = new Mock<IBenchmarkDatasetFileDownloader>();
        downloaderMock
            .Setup(d => d.DownloadFileAsync(BenchmarkDatasetConstants.UpstreamSweSharpBenchUrl, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>(async (_, dest, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await File.WriteAllTextAsync(dest,
                    "instance_id,repo,base_commit,problem_statement,patch,test_patch,fail_to_pass\n" +
                    "cs-001,owner/cs,abc123,Fix C# bug,diff cs,test cs,\"[\"\"TestA\"\"]\"\n");
            });

        downloaderMock
            .Setup(d => d.DownloadFileAsync(BenchmarkDatasetConstants.UpstreamSweBenchVerifiedUrl, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>(async (_, dest, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var schema = new ParquetSchema(
                    new DataField<string>("instance_id"),
                    new DataField<string>("repo"),
                    new DataField<string>("base_commit"),
                    new DataField<string>("problem_statement"),
                    new DataField<string>("patch"),
                    new DataField<string>("test_patch"),
                    new DataField<string>("FAIL_TO_PASS"));

                var rows = new List<IDictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["instance_id"] = "py-001",
                        ["repo"] = "psf/requests",
                        ["base_commit"] = "def456",
                        ["problem_statement"] = "Fix Python bug",
                        ["patch"] = "diff py",
                        ["test_patch"] = "test py",
                        ["FAIL_TO_PASS"] = "[\"test_one\"]"
                    }
                };

                await using var fs = File.Create(dest);
                await ParquetSerializer.SerializeUntypedAsync(rows, schema, fs);
            });

        var registry = new BenchmarkDatasetImporterRegistry(
        [
            new SweSharpBenchImporter(),
            new SweBenchMultilingualImporter(),
            new MultiSweBenchImporter(),
            new SweBenchVerifiedImporter()
        ]);
        var loader = new BenchmarkDatasetLoader();
        var command = new DatasetBuildCommand(registry, loader, downloaderMock.Object);

        var logs = new List<string>();
        var exitCode = await command.ExecuteAsync(
            new DatasetBuildCommandOptions
            {
                Suite = BenchmarkCliConstants.SuiteV1Smoke,
                ManifestDirectory = manifestDir,
                RawDirectory = rawDir,
                OutputDirectory = outDir
            },
            logs.Add);

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.True(File.Exists(Path.Combine(outDir, "v1-smoke-csharp.jsonl")));
        Assert.True(File.Exists(Path.Combine(outDir, "v1-smoke-python.jsonl")));
        var mergedPath = Path.Combine(outDir, "v1-smoke.jsonl");
        Assert.True(File.Exists(mergedPath));

        var loaded = await loader.LoadAsync(mergedPath);
        Assert.Equal(2, loaded.Count);
        Assert.Equal(["cs-001", "py-001"], loaded.Select(i => i.InstanceId).ToArray());

        // Second run with cached raw JSONLs must not call downloader again
        downloaderMock.Reset();
        var cachedLogs = new List<string>();
        var secondExit = await command.ExecuteAsync(
            new DatasetBuildCommandOptions
            {
                Suite = BenchmarkCliConstants.SuiteV1Smoke,
                ManifestDirectory = manifestDir,
                RawDirectory = rawDir,
                OutputDirectory = outDir,
                NoDownload = true
            },
            cachedLogs.Add);

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, secondExit);
        Assert.Contains(cachedLogs, l => l.Contains("Using cached raw dataset", StringComparison.Ordinal));
        downloaderMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DatasetBuildCommand_RefreshRawAndNoDownload_ThrowsBenchmarkDatasetException()
    {
        var registry = new BenchmarkDatasetImporterRegistry([]);
        var command = new DatasetBuildCommand(registry, new BenchmarkDatasetLoader(), Mock.Of<IBenchmarkDatasetFileDownloader>());

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            command.ExecuteAsync(
                new DatasetBuildCommandOptions { RefreshRaw = true, NoDownload = true },
                _ => { }));

        Assert.Contains("mutually exclusive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DatasetBuildCommand_NoDownloadWithMissingRawJsonl_ThrowsBenchmarkDatasetException()
    {
        var manifestDir = Path.Combine(_tempDir, "manifests");
        var rawDir = Path.Combine(_tempDir, "empty-raw");
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(manifestDir);

        await File.WriteAllTextAsync(Path.Combine(manifestDir, "v1-smoke.manifest.json"), """
        {
          "suite_name": "v1-smoke",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "cs-001", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp" }
          ]
        }
        """);

        var registry = new BenchmarkDatasetImporterRegistry([new SweSharpBenchImporter()]);
        var command = new DatasetBuildCommand(registry, new BenchmarkDatasetLoader(), Mock.Of<IBenchmarkDatasetFileDownloader>());

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            command.ExecuteAsync(
                new DatasetBuildCommandOptions
                {
                    Suite = BenchmarkCliConstants.SuiteV1Smoke,
                    ManifestDirectory = manifestDir,
                    RawDirectory = rawDir,
                    OutputDirectory = outDir,
                    NoDownload = true
                },
                _ => { }));

        Assert.Contains("--no-download", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildDatasetsScript_AstParsesCleanlyAndPropagatesErrors()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "benchmarks", "build-datasets.ps1");
        var escapedPath = scriptPath.Replace("'", "''", StringComparison.Ordinal);

        var (astExit, astOut, astErr) = await RunPowerShellCommandAsync(
            $"$errors = $null; $tokens = $null; [void][System.Management.Automation.Language.Parser]::ParseFile('{escapedPath}', [ref]$tokens, [ref]$errors); if ($errors.Count -gt 0) {{ throw ($errors | Out-String) }}; Write-Output 'AST_OK'");
        Assert.True(astExit == 0, $"AST parse failed:\nSTDOUT:{astOut}\nSTDERR:{astErr}");
        Assert.Contains("AST_OK", astOut, StringComparison.Ordinal);

        var (mutexExit, _, mutexErr) = await RunPowerShellFileAsync(
            scriptPath,
            ["-RefreshRaw", "-NoDownload", "-NoBuild", "-Configuration", GetBuildConfiguration()]);
        Assert.NotEqual(0, mutexExit);
        Assert.Contains("mutually exclusive", mutexErr, StringComparison.OrdinalIgnoreCase);

        var emptyRaw = Path.Combine(_tempDir, "ps-empty-raw");
        var psOut = Path.Combine(_tempDir, "ps-out");
        var (missingExit, _, missingErr) = await RunPowerShellFileAsync(
            scriptPath,
            ["-Suite", "v1-smoke", "-RawDir", emptyRaw, "-OutDir", psOut, "-NoDownload", "-NoBuild", "-Configuration", GetBuildConfiguration()]);
        Assert.NotEqual(0, missingExit);
        Assert.Contains("--no-download", missingErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CsvToJsonlConverter_SkipsBlankLinesAndThrowsOnUnterminatedQuote()
    {
        var blankCsvPath = Path.Combine(_tempDir, "blanks.csv");
        var blankJsonlPath = Path.Combine(_tempDir, "blanks.jsonl");
        await File.WriteAllTextAsync(blankCsvPath, "a,b\n\n1,2\r\n\r\n3,4\n\n");

        var count = await CsvToJsonlConverter.ConvertAsync(blankCsvPath, blankJsonlPath);
        Assert.Equal(2, count);
        var lines = await File.ReadAllLinesAsync(blankJsonlPath);
        Assert.Equal(2, lines.Length);

        var badCsvPath = Path.Combine(_tempDir, "unterminated.csv");
        var badJsonlPath = Path.Combine(_tempDir, "unterminated.jsonl");
        await File.WriteAllTextAsync(badCsvPath, "a,b\n1,\"unterminated");

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            CsvToJsonlConverter.ConvertAsync(badCsvPath, badJsonlPath));
        Assert.Contains("unterminated", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(badJsonlPath));
    }

    [Fact]
    public async Task ParquetToJsonlConverter_MalformedFile_ThrowsBenchmarkDatasetException()
    {
        var badParquetPath = Path.Combine(_tempDir, "bad.parquet");
        var outJsonlPath = Path.Combine(_tempDir, "bad.jsonl");
        await File.WriteAllTextAsync(badParquetPath, "not-a-parquet-file");

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            ParquetToJsonlConverter.ConvertAsync(badParquetPath, outJsonlPath));
        Assert.Contains("Failed to convert Parquet", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(outJsonlPath));
    }

    [Fact]
    public async Task ParquetToJsonlConverter_FormatsDateOnlyAsIso8601()
    {
        var parquetPath = Path.Combine(_tempDir, "dates.parquet");
        var jsonlPath = Path.Combine(_tempDir, "dates.jsonl");

        var schema = new ParquetSchema(
            new DataField<string>("instance_id"),
            new DataField<DateOnly>("created_date"));

        var rows = new List<IDictionary<string, object?>>
        {
            new Dictionary<string, object?>
            {
                ["instance_id"] = "date-1",
                ["created_date"] = new DateOnly(2026, 12, 4)
            }
        };

        await using (var fs = File.Create(parquetPath))
        {
            await ParquetSerializer.SerializeUntypedAsync(rows, schema, fs);
        }

        var count = await ParquetToJsonlConverter.ConvertAsync(parquetPath, jsonlPath);
        Assert.Equal(1, count);

        var line = Assert.Single(await File.ReadAllLinesAsync(jsonlPath));
        using var doc = JsonDocument.Parse(line);
        Assert.Equal("2026-12-04T00:00:00.0000000Z", doc.RootElement.GetProperty("created_date").GetString());
        Assert.Equal("2026-12-04", ParquetToJsonlConverter.NormalizeValue(new DateOnly(2026, 12, 4)));
        Assert.Equal("14:30:05.0000000", ParquetToJsonlConverter.NormalizeValue(new TimeOnly(14, 30, 5)));
    }

    [Fact]
    public async Task HttpBenchmarkDatasetFileDownloader_RetriesTransientServerErrorAndSucceeds()
    {
        int calls = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("payload-ok", Encoding.UTF8)
            };
        });
        using var httpClient = new HttpClient(handler);
        var downloader = new HttpBenchmarkDatasetFileDownloader(httpClient, TimeSpan.Zero);
        var destPath = Path.Combine(_tempDir, "downloaded.txt");

        await downloader.DownloadFileAsync("https://example.invalid/file.txt", destPath);

        Assert.Equal(2, calls);
        Assert.Equal("payload-ok", await File.ReadAllTextAsync(destPath));
    }

    [Fact]
    public async Task HttpBenchmarkDatasetFileDownloader_PermanentNotFound_FailsFastWithoutRetry()
    {
        int calls = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var httpClient = new HttpClient(handler);
        var downloader = new HttpBenchmarkDatasetFileDownloader(httpClient, TimeSpan.Zero);
        var destPath = Path.Combine(_tempDir, "missing.txt");

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            downloader.DownloadFileAsync("https://example.invalid/missing.txt", destPath));

        Assert.Equal(1, calls);
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task HttpBenchmarkDatasetFileDownloader_EmptyBody_ThrowsAndCleansTempFile()
    {
        var downloadDir = Path.Combine(_tempDir, "empty-body");
        Directory.CreateDirectory(downloadDir);
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([])
        });
        using var httpClient = new HttpClient(handler);
        var downloader = new HttpBenchmarkDatasetFileDownloader(httpClient, TimeSpan.Zero);
        var destPath = Path.Combine(downloadDir, "empty.txt");

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            downloader.DownloadFileAsync("https://example.invalid/empty.txt", destPath));

        Assert.Contains("empty", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destPath));
        Assert.Empty(Directory.GetFiles(downloadDir));
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private static string GetBuildConfiguration() =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunPowerShellFileAsync(
        string scriptPath,
        IReadOnlyList<string> args)
    {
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
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunPowerShellCommandAsync(string command)
    {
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
        psi.ArgumentList.Add(command);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe.");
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
            if (File.Exists(Path.Combine(current.FullName, "benchmarks", "build-datasets.ps1")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing benchmarks/build-datasets.ps1.");
    }
}
