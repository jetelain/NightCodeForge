using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Core.Tests;

public class SystemProcessRunnerRawTests
{
    [Fact]
    public async Task RunRawAsync_PreservesNullBytesInStandardOutput()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);

        ProcessStartSpec spec;
        if (OperatingSystem.IsWindows())
        {
            spec = new ProcessStartSpec
            {
                FileName = "powershell",
                ArgumentList =
                [
                    "-NoProfile",
                    "-Command",
                    "[Console]::OpenStandardOutput().Write([byte[]]@(65, 0, 66, 0, 255, 10), 0, 6)"
                ],
                TimeoutSeconds = 15
            };
        }
        else
        {
            spec = new ProcessStartSpec
            {
                FileName = "printf",
                ArgumentList = [@"A\0B\0\377\n"],
                TimeoutSeconds = 15
            };
        }

        var result = await runner.RunRawAsync(spec);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new byte[] { 65, 0, 66, 0, 255, 10 }, result.StandardOutputBytes);
    }

    [Fact]
    public async Task RunRawAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunRawAsync(new ProcessStartSpec { FileName = "git", ArgumentList = ["--version"] }, cts.Token));
    }

    [Fact]
    public async Task RunRawAsync_WhenCancelledMidFlight_ThrowsOperationCanceledExceptionAndKillsProcess()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var spec = OperatingSystem.IsWindows()
            ? new ProcessStartSpec
            {
                FileName = "powershell",
                ArgumentList = ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"],
                TimeoutSeconds = 30
            }
            : new ProcessStartSpec
            {
                FileName = "sleep",
                ArgumentList = ["30"],
                TimeoutSeconds = 30
            };

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunRawAsync(spec, cts.Token));

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Expected quick cancellation cleanup, took {sw.Elapsed}.");
    }

    [Fact]
    public void Run_WhenTimedOut_PreservesPartialStandardOutputAndStandardError()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var spec = OperatingSystem.IsWindows()
            ? new ProcessStartSpec
            {
                FileName = "cmd.exe",
                ArgumentList = ["/c", "echo partial-out& echo partial-err 1>&2& ping -n 30 127.0.0.1 >nul"],
                TimeoutSeconds = 2
            }
            : new ProcessStartSpec
            {
                FileName = "sh",
                ArgumentList = ["-c", "echo partial-out; echo partial-err >&2; sleep 30"],
                TimeoutSeconds = 2
            };

        var result = runner.Run(spec);

        Assert.Equal(WorkflowDefaults.ProcessTimeoutExitCode, result.ExitCode);
        Assert.Contains("partial-out", result.StandardOutput);
        Assert.Contains("Process timed out after 2s.", result.StandardError);
        Assert.Contains("partial-err", result.StandardError);
    }

    [Fact]
    public async Task RunAsync_WhenTimedOut_PreservesPartialStandardOutputAndStandardError()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var spec = OperatingSystem.IsWindows()
            ? new ProcessStartSpec
            {
                FileName = "cmd.exe",
                ArgumentList = ["/c", "echo partial-out& echo partial-err 1>&2& ping -n 30 127.0.0.1 >nul"],
                TimeoutSeconds = 2
            }
            : new ProcessStartSpec
            {
                FileName = "sh",
                ArgumentList = ["-c", "echo partial-out; echo partial-err >&2; sleep 30"],
                TimeoutSeconds = 2
            };

        var result = await runner.RunAsync(spec);

        Assert.Equal(WorkflowDefaults.ProcessTimeoutExitCode, result.ExitCode);
        Assert.Contains("partial-out", result.StandardOutput);
        Assert.Contains("Process timed out after 2s.", result.StandardError);
        Assert.Contains("partial-err", result.StandardError);
    }

    [Fact]
    public async Task StartSession_AfterCleanExitAndDispose_CachedExitCodeAndHasExitedDoNotThrow()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var spec = OperatingSystem.IsWindows()
            ? new ProcessStartSpec
            {
                FileName = "cmd.exe",
                ArgumentList = ["/c", "exit 7"],
                TimeoutSeconds = 15
            }
            : new ProcessStartSpec
            {
                FileName = "sh",
                ArgumentList = ["-c", "exit 7"],
                TimeoutSeconds = 15
            };

        var session = runner.StartSession(spec);
        var exitCode = await session.WaitForExitAsync();
        Assert.Equal(7, exitCode);

        await session.DisposeAsync();
        await session.DisposeAsync(); // Idempotent

        var postDisposeHasExited = session.HasExited;
        var postDisposeExitCode = session.ExitCode;

        Assert.True(postDisposeHasExited);
        Assert.Equal(7, postDisposeExitCode);
    }

    [Fact]
    public async Task StartSession_AfterForcedKillAndDispose_ExitCodeAndHasExitedDoNotThrow()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var spec = OperatingSystem.IsWindows()
            ? new ProcessStartSpec
            {
                FileName = "cmd.exe",
                ArgumentList = ["/c", "ping -n 30 127.0.0.1 >nul"],
                TimeoutSeconds = 30
            }
            : new ProcessStartSpec
            {
                FileName = "sleep",
                ArgumentList = ["30"],
                TimeoutSeconds = 30
            };

        var session = runner.StartSession(spec);
        session.Kill();
        session.Dispose();

        var ex = Record.Exception(() =>
        {
            _ = session.HasExited;
            _ = session.ExitCode;
        });

        Assert.Null(ex);
        await session.DisposeAsync();
    }
}
