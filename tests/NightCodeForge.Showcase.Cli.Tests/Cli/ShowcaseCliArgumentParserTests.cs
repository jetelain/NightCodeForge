using NightCodeForge.Showcase.Cli.Cli;

namespace NightCodeForge.Showcase.Cli.Tests.Cli;

public class ShowcaseCliArgumentParserTests
{
    [Fact]
    public void ParseSnapshotOptions_ValidFlags_ReturnsExpectedOptions()
    {
        var args = new[]
        {
            "--source-db", "live.db",
            "--out-dir", "bundle",
            "--recipe", "recipe.json",
            "--attachments-dir", "att",
            "--gateway-url", "http://localhost:11434",
            "--reference-now", "2026-11-30T18:00:00Z"
        };

        var parsed = ShowcaseCliArgumentParser.ParseSnapshotOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.EndsWith("live.db", parsed.SourceDbPath);
        Assert.EndsWith("bundle", parsed.OutputDirectory);
        Assert.EndsWith("recipe.json", parsed.RecipePath);
        Assert.EndsWith("att", parsed.AttachmentsDirectory);
        Assert.Equal("http://localhost:11434", parsed.GatewayUrl);
        Assert.Equal(new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc), parsed.ReferenceNowUtc);
    }

    [Fact]
    public void ParseSnapshotOptions_MissingRequired_ReturnsError()
    {
        var parsed = ShowcaseCliArgumentParser.ParseSnapshotOptions(["--source-db", "live.db"], out var error);
        Assert.Null(parsed);
        Assert.Contains("--out-dir", error);
    }

    [Fact]
    public void ParseSnapshotOptions_RejectsDuplicateInvalidUrlAndInvalidPathChars()
    {
        var dup = ShowcaseCliArgumentParser.ParseSnapshotOptions(
            ["--source-db", "a.db", "--source-db", "b.db", "--out-dir", "out"],
            out var dupErr);
        Assert.Null(dup);
        Assert.Contains("Duplicate", dupErr);

        var badUrl = ShowcaseCliArgumentParser.ParseSnapshotOptions(
            ["--source-db", "a.db", "--out-dir", "out", "--gateway-url", "file:///etc/passwd"],
            out var urlErr);
        Assert.Null(badUrl);
        Assert.Contains("http", urlErr, StringComparison.OrdinalIgnoreCase);

        var badPath = ShowcaseCliArgumentParser.ParseSnapshotOptions(
            ["--source-db", "bad\0path.db", "--out-dir", "out"],
            out var pathErr);
        Assert.Null(badPath);
        Assert.Contains("Invalid path", pathErr);
    }

    [Fact]
    public void ParseCaptureOptions_ValidFlags_ReturnsExpectedOptions()
    {
        var args = new[]
        {
            "--bundle", "mybundle",
            "--out", "assets",
            "--shots=shots.json",
            "--port", "5555",
            "--headed",
            "--timeout", "45"
        };

        var parsed = ShowcaseCliArgumentParser.ParseCaptureOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.EndsWith("mybundle", parsed.BundleDirectory);
        Assert.EndsWith("assets", parsed.OutputDirectory);
        Assert.EndsWith("shots.json", parsed.ShotsManifestPath);
        Assert.Equal(5555, parsed.Port);
        Assert.True(parsed.Headed);
        Assert.Equal(45, parsed.TimeoutSeconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("9999999")]
    public void ParseCaptureOptions_InvalidTimeout_ReturnsError(string timeoutValue)
    {
        var parsed = ShowcaseCliArgumentParser.ParseCaptureOptions(
            ["--bundle", "b", "--out", "o", "--timeout", timeoutValue],
            out var error);
        Assert.Null(parsed);
        Assert.Contains("--timeout", error);
    }

    [Fact]
    public void ParseCaptureOptions_MissingFlagValueOrUnknownFlag_ReturnsError()
    {
        Assert.Null(ShowcaseCliArgumentParser.ParseCaptureOptions(["--bundle", "b", "--out"], out var missingErr));
        Assert.Contains("--out", missingErr);

        Assert.Null(ShowcaseCliArgumentParser.ParseCaptureOptions(["--bundle", "b", "--out", "o", "--bogus"], out var unknownErr));
        Assert.Contains("Unknown", unknownErr);
    }

    [Fact]
    public void ParseServeOptions_InvalidPort_ReturnsError()
    {
        var parsed = ShowcaseCliArgumentParser.ParseServeOptions(["--bundle", "b", "--port", "99999"], out var error);
        Assert.Null(parsed);
        Assert.Contains("--port", error);
    }

    [Fact]
    public void ParseRunOptions_WithBundleFlag_SetsKeepBundleTrue()
    {
        var parsed = ShowcaseCliArgumentParser.ParseRunOptions(
            ["--source-db", "live.db", "--out", "out", "--bundle", "kept"],
            out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.True(parsed.KeepBundle);
        Assert.EndsWith("kept", parsed.BundleDirectory);
    }

    [Fact]
    public async Task ProgramExecuteAsync_HelpVersionUnknownAndParseError_ReturnExpectedExitCodesAndStreams()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        Assert.Equal(ShowcaseCliConstants.ExitSuccess, await Program.ExecuteAsync(["--help"], stdout, stderr));
        Assert.Contains("ncf-showcase snapshot", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(ShowcaseCliConstants.ExitSuccess, await Program.ExecuteAsync(["--version"], stdout, stderr));
        Assert.Contains("ncf-showcase version", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        stderr.GetStringBuilder().Clear();
        Assert.Equal(ShowcaseCliConstants.ExitUsageError, await Program.ExecuteAsync(["bogus", "--help"], stdout, stderr));
        Assert.Contains("Unknown command", stderr.ToString());
        Assert.Equal(string.Empty, stdout.ToString());

        stdout.GetStringBuilder().Clear();
        stderr.GetStringBuilder().Clear();
        Assert.Equal(ShowcaseCliConstants.ExitUsageError, await Program.ExecuteAsync(["snapshot", "--source-db", "bad\0.db", "--out-dir", "out"], stdout, stderr));
        Assert.Contains("Invalid path", stderr.ToString());
        Assert.Equal(string.Empty, stdout.ToString());
    }
}
