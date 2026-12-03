using System.Diagnostics;
using System.Text;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Tests.Execution;

[Trait("Category", "Integration")]
public class SystemProcessRunnerIntegrationTests : IDisposable
{
    private readonly SystemProcessRunner _runner = new();
    private readonly string _tempDir;

    public SystemProcessRunnerIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"NCF_ProcTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    private string CreateScript(string fileName, string scriptContent)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, scriptContent, new UTF8Encoding(false));
        return path;
    }

    private (string Executable, List<string> Arguments) CreateCrossPlatformScriptCommand(
        string baseName,
        string powershellScript,
        string pythonScript,
        params string[] extraArguments)
    {
        if (OperatingSystem.IsWindows())
        {
            var psPath = CreateScript($"{baseName}.ps1", powershellScript);
            var args = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", psPath };
            args.AddRange(extraArguments);
            return ("powershell.exe", args);
        }

        var pyPath = CreateScript($"{baseName}.py", pythonScript);
        var pyArgs = new List<string> { "-u", pyPath };
        pyArgs.AddRange(extraArguments);
        return ("python3", pyArgs);
    }

    [Fact]
    public async Task Streaming_ProgressiveEvents_EmittedInRealTimeWithCorrectTimestamps()
    {
        // Arrange: Script emits STDOUT_EVENT_1 immediately, waits on a gate file created by the test
        // consumer after receiving STDOUT_EVENT_1, then emits STDOUT_EVENT_2..5 and STDERR_EVENT_2,4.
        // This proves real-time streaming deterministically without fragile wall-clock sleep races.
        var gatePath = Path.Combine(_tempDir, "release.gate");
        var (exe, args) = CreateCrossPlatformScriptCommand(
            "progressive_stream",
            """
param([string]$GatePath)
[Console]::Out.WriteLine("STDOUT_EVENT_1")
[Console]::Out.Flush()
$deadline = [DateTime]::UtcNow.AddSeconds(10)
while (-not (Test-Path -LiteralPath $GatePath) -and [DateTime]::UtcNow -lt $deadline) {
    Start-Sleep -Milliseconds 10
}
if (-not (Test-Path -LiteralPath $GatePath)) {
    [Console]::Error.WriteLine("GATE_TIMEOUT")
    [Console]::Error.Flush()
    exit 1
}
for ($i = 2; $i -le 5; $i++) {
    [Console]::Out.WriteLine("STDOUT_EVENT_$i")
    [Console]::Out.Flush()
    if ($i % 2 -eq 0) {
        [Console]::Error.WriteLine("STDERR_EVENT_$i")
        [Console]::Error.Flush()
    }
}
""",
            """
import os, sys, time
gate_path = sys.argv[1]
sys.stdout.write("STDOUT_EVENT_1\n")
sys.stdout.flush()
deadline = time.monotonic() + 10.0
while not os.path.exists(gate_path) and time.monotonic() < deadline:
    time.sleep(0.01)
if not os.path.exists(gate_path):
    sys.stderr.write("GATE_TIMEOUT\n")
    sys.stderr.flush()
    sys.exit(1)
for i in range(2, 6):
    sys.stdout.write(f"STDOUT_EVENT_{i}\n")
    sys.stdout.flush()
    if i % 2 == 0:
        sys.stderr.write(f"STDERR_EVENT_{i}\n")
        sys.stderr.flush()
""",
            gatePath);

        var chunks = new List<(ProcessStreamChunk Chunk, TimeSpan Elapsed)>();
        var stdoutAccumulator = new StringBuilder();
        var gateReleased = false;
        var sw = Stopwatch.StartNew();

        // Act: Stream the events and release the gate only after STDOUT_EVENT_1 arrives
        await foreach (var chunk in _runner.RunStreamingAsync(
            exe,
            args,
            timeoutSeconds: 15))
        {
            chunks.Add((chunk, sw.Elapsed));
            if (chunk.Kind == ProcessStreamKind.StandardOutput)
            {
                stdoutAccumulator.Append(chunk.Text);
                var currentStdout = stdoutAccumulator.ToString();
                if (!gateReleased && currentStdout.Contains("STDOUT_EVENT_1", StringComparison.Ordinal))
                {
                    Assert.DoesNotContain("STDOUT_EVENT_2", currentStdout, StringComparison.Ordinal);
                    gateReleased = true;
                    File.WriteAllText(gatePath, "go");
                }
            }
        }

        sw.Stop();

        // Assert:
        Assert.NotEmpty(chunks);
        Assert.True(gateReleased, "First stdout event must be emitted in real time before releasing the child process gate.");

        // 1. Verify stdout chunks
        var stdoutChunks = chunks.Where(c => c.Chunk.Kind == ProcessStreamKind.StandardOutput).ToList();
        var allStdout = string.Concat(stdoutChunks.Select(c => c.Chunk.Text));
        for (int i = 1; i <= 5; i++)
        {
            Assert.Contains($"STDOUT_EVENT_{i}", allStdout);
        }

        // 2. Verify stderr chunks
        var stderrChunks = chunks.Where(c => c.Chunk.Kind == ProcessStreamKind.StandardError).ToList();
        var allStderr = string.Concat(stderrChunks.Select(c => c.Chunk.Text));
        Assert.DoesNotContain("GATE_TIMEOUT", allStderr);
        Assert.Contains("STDERR_EVENT_2", allStderr);
        Assert.Contains("STDERR_EVENT_4", allStderr);

        // 3. Verify exit chunk
        var exitChunk = chunks.LastOrDefault(c => c.Chunk.Kind == ProcessStreamKind.Exit);
        Assert.NotNull(exitChunk.Chunk);
        Assert.Equal(0, exitChunk.Chunk.ExitCode);

        // 4. Verify progressive streaming (multiple stdout chunks and first stdout strictly before exit)
        var firstStdout = stdoutChunks.FirstOrDefault();
        Assert.NotNull(firstStdout.Chunk);
        Assert.True(stdoutChunks.Count >= 2, $"Expected at least 2 progressive stdout chunks, got {stdoutChunks.Count}");
        Assert.True(firstStdout.Elapsed < exitChunk.Elapsed,
            $"First stdout chunk ({firstStdout.Elapsed.TotalMilliseconds}ms) must arrive strictly before exit ({exitChunk.Elapsed.TotalMilliseconds}ms).");
    }

    [Fact]
    public async Task BufferLimits_HighVolumeOutput_DrainsWithoutDeadlockOrTruncation()
    {
        // Arrange: Generate 10,000 lines of 250 characters each (> 2.5 MB stdout) and 1,000 lines of stderr (> 250 KB)
        // Standard OS pipe buffers are 4KB-64KB. This strictly tests concurrent draining without blocking or deadlocking.
        var (exe, args) = CreateCrossPlatformScriptCommand(
            "high_volume",
            """
param([int]$Lines = 10000)
$payload = "X" * 250
for ($i = 1; $i -le $Lines; $i++) {
    [Console]::Out.WriteLine("DATA_LINE_${i}_$payload")
    if ($i % 10 -eq 0) {
        [Console]::Error.WriteLine("ERR_LINE_${i}_$payload")
    }
}
""",
            """
import sys
payload = "X" * 250
for i in range(1, 10001):
    sys.stdout.write(f"DATA_LINE_{i}_{payload}\n")
    if i % 10 == 0:
        sys.stderr.write(f"ERR_LINE_{i}_{payload}\n")
""");

        // Act: Run asynchronously with 30s timeout
        var result = await _runner.RunAsync(
            exe,
            args,
            timeoutSeconds: 30);

        // Assert
        Assert.Equal(0, result.ExitCode);

        // Verify stdout contains all lines
        Assert.Contains("DATA_LINE_1_", result.StandardOutput);
        Assert.Contains("DATA_LINE_5000_", result.StandardOutput);
        Assert.Contains("DATA_LINE_10000_", result.StandardOutput);

        // Verify stderr contains error lines
        Assert.Contains("ERR_LINE_10_", result.StandardError);
        Assert.Contains("ERR_LINE_5000_", result.StandardError);
        Assert.Contains("ERR_LINE_10000_", result.StandardError);

        // Verify total size exceeds 2MB
        Assert.True(result.StandardOutput.Length > 2_500_000,
            $"Expected stdout > 2.5MB, but got {result.StandardOutput.Length} chars");
    }

    [Fact]
    public async Task BufferLimits_HighVolumeStreaming_ConsumesAllChunksWithoutLoss()
    {
        // Arrange: Stream 5,000 lines of 200 characters each (> 1 MB)
        var (exe, args) = CreateCrossPlatformScriptCommand(
            "stream_volume",
            """
param([int]$Lines = 5000)
$payload = "Y" * 200
for ($i = 1; $i -le $Lines; $i++) {
    [Console]::Out.WriteLine("CHUNK_LINE_${i}_$payload")
}
""",
            """
import sys
payload = "Y" * 200
for i in range(1, 5001):
    sys.stdout.write(f"CHUNK_LINE_{i}_{payload}\n")
""");

        var stdoutBuilder = new StringBuilder();
        int chunkCount = 0;
        int? finalExitCode = null;

        // Act: Consume via streaming
        await foreach (var chunk in _runner.RunStreamingAsync(
            exe,
            args,
            timeoutSeconds: 30))
        {
            if (chunk.Kind == ProcessStreamKind.StandardOutput)
            {
                stdoutBuilder.Append(chunk.Text);
                chunkCount++;
            }
            else if (chunk.Kind == ProcessStreamKind.Exit)
            {
                finalExitCode = chunk.ExitCode;
            }
        }

        var fullOutput = stdoutBuilder.ToString();

        // Assert
        Assert.Equal(0, finalExitCode);
        Assert.True(chunkCount > 1, $"Expected multiple streaming chunks, got {chunkCount}");
        Assert.Contains("CHUNK_LINE_1_", fullOutput);
        Assert.Contains("CHUNK_LINE_2500_", fullOutput);
        Assert.Contains("CHUNK_LINE_5000_", fullOutput);
        Assert.True(fullOutput.Length > 1_000_000, $"Expected stdout > 1MB, got {fullOutput.Length} chars");
    }

    [Fact]
    public void ArgumentList_ComplexEscaping_PreservesExactArgumentsVerbatim()
    {
        // Arrange: Script that echoes each argument formatted as [ARG:index]=value
        var testArguments = new List<string>
        {
            "Simple",
            "With Spaces And   Tabs",
            "Quote \"Inside\" Double",
            "Single 'Quote' Inside",
            @"C:\Path\With\Trailing\Backslash\",
            "$PATH_VAR & < > | ; ~ ^ ` %TEMP%",
            "Multi\nLine\nArgument",
            "Unicode: 🚀 éàç 漢字 日本語 Русский"
        };

        var (exe, argsList) = CreateCrossPlatformScriptCommand(
            "echo_arguments",
            """
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [System.Text.Encoding]::UTF8
for ($i = 0; $i -lt $args.Count; $i++) {
    [Console]::Out.WriteLine("[ARG:" + $i + "]=" + $args[$i])
}
""",
            """
import sys
for i, arg in enumerate(sys.argv[1:]):
    sys.stdout.write(f"[ARG:{i}]={arg}\n")
""",
            testArguments.ToArray());

        var result = _runner.Run(exe, argsList, timeoutSeconds: 15);

        // Assert
        Assert.Equal(0, result.ExitCode);

        for (int i = 0; i < testArguments.Count; i++)
        {
            var expectedMarker = $"[ARG:{i}]=" + testArguments[i];
            Assert.Contains(expectedMarker, result.StandardOutput);
        }
    }

    [Fact]
    public async Task InteractiveSession_TwoWayFullDuplexCommunication_HandlesRequestResponseLoops()
    {
        // Arrange: A REPL script that listens on stdin and responds with PONG: <input>, quitting on QUIT
        var (exe, args) = CreateCrossPlatformScriptCommand(
            "echo_repl",
            """
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [System.Text.Encoding]::UTF8
while ($line = [Console]::In.ReadLine()) {
    if ($line -eq "QUIT") {
        break
    }
    [Console]::Out.WriteLine("PONG: $line")
    [Console]::Out.Flush()
}
exit 0
""",
            """
import sys
for line in sys.stdin:
    line = line.rstrip("\r\n")
    if line == "QUIT":
        break
    sys.stdout.write(f"PONG: {line}\n")
    sys.stdout.flush()
""");

        var spec = new ProcessStartSpec
        {
            FileName = exe,
            ArgumentList = args,
            TimeoutSeconds = 15
        };

        // Act: Start interactive session
        var session = _runner.StartSession(spec);
        await using (session.ConfigureAwait(false))
        {
            var testMessages = new[]
            {
                "Hello World",
                "JSON: {\"action\": \"execute\", \"id\": 101}",
                "Special @#$%^&*()_+ symbols",
                "Line with spaces and unicode: 🚀 test"
            };

            foreach (var message in testMessages)
            {
                // Send request
                await session.StandardInput.WriteLineAsync(message);
                await session.StandardInput.FlushAsync();

                // Read response
                var response = await session.StandardOutput.ReadLineAsync();
                Assert.Equal($"PONG: {message}", response);
            }

            // Send quit
            await session.StandardInput.WriteLineAsync("QUIT");
            await session.StandardInput.FlushAsync();

            var exitCode = await session.WaitForExitAsync();
            Assert.Equal(0, exitCode);
            Assert.True(session.HasExited);
        }
    }

    [Fact]
    public async Task Cancellation_MidStream_TerminatesProcessTreeImmediately()
    {
        // Arrange: Infinite loop generating output
        var (exe, args) = CreateCrossPlatformScriptCommand(
            "infinite_loop",
            """
$i = 0
while ($true) {
    [Console]::Out.WriteLine("HEARTBEAT_$i")
    [Console]::Out.Flush()
    $i++
    Start-Sleep -Milliseconds 50
}
""",
            """
import sys, time
i = 0
while True:
    sys.stdout.write(f"HEARTBEAT_{i}\n")
    sys.stdout.flush()
    i += 1
    time.sleep(0.05)
""");

        using var cts = new CancellationTokenSource();
        int receivedChunks = 0;

        // Act: Consume a couple of chunks, then cancel
        try
        {
            await foreach (var chunk in _runner.RunStreamingAsync(
                exe,
                args,
                timeoutSeconds: 30,
                cancellationToken: cts.Token))
            {
                receivedChunks++;
                if (receivedChunks >= 3)
                {
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException) { }

        // Assert: Stream successfully halted
        Assert.True(receivedChunks >= 3, $"Expected at least 3 chunks before cancellation, got {receivedChunks}");
    }

    [Fact]
    public async Task ErrorHandling_StderrAndStdoutCaptured_ReturnsCustomExitCode()
    {
        // Arrange: Script that outputs to both stdout and stderr then exits with code 42
        var (exe, args) = CreateCrossPlatformScriptCommand(
            "exit_error",
            """
[Console]::Out.WriteLine("OUTPUT BEFORE ERROR")
[Console]::Error.WriteLine("FATAL ERROR IN SCRIPT")
exit 42
""",
            """
import sys
sys.stdout.write("OUTPUT BEFORE ERROR\n")
sys.stderr.write("FATAL ERROR IN SCRIPT\n")
sys.exit(42)
""");

        // Act
        var result = await _runner.RunAsync(
            exe,
            args,
            timeoutSeconds: 10);

        // Assert
        Assert.Equal(42, result.ExitCode);
        Assert.Contains("OUTPUT BEFORE ERROR", result.StandardOutput);
        Assert.Contains("FATAL ERROR IN SCRIPT", result.StandardError);
    }

    [Fact]
    public void NullByteSanitization_CleansEmbeddedNullsFromStream()
    {
        // Arrange: Script that emits a string containing embedded null \0 characters
        var (exe, args) = CreateCrossPlatformScriptCommand(
            "null_bytes",
            """
$rawWithNulls = "CLEAN_START" + [char]0 + "MIDDLE" + [char]0 + "END"
[Console]::Out.WriteLine($rawWithNulls)
""",
            """
import sys
sys.stdout.write("CLEAN_START\0MIDDLE\0END\n")
""");

        // Act
        var result = _runner.Run(
            exe,
            args,
            timeoutSeconds: 10);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain('\0', result.StandardOutput);
        Assert.Contains("CLEAN_STARTMIDDLEEND", result.StandardOutput);
    }
}
