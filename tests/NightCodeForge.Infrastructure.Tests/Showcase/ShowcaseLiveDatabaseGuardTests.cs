using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Showcase;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Showcase;

public class ShowcaseLiveDatabaseGuardTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _liveHostDir;
    private readonly string _showcaseDir;

    public ShowcaseLiveDatabaseGuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-liveguard-{Guid.NewGuid():N}");
        _liveHostDir = Path.Combine(_tempDir, "live-host");
        _showcaseDir = Path.Combine(_tempDir, "showcase-bundle");
        Directory.CreateDirectory(_liveHostDir);
        Directory.CreateDirectory(_showcaseDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void EnsureNotLiveDatabase_WhenPointingAtLiveMainDb_ThrowsAndLeavesLiveFileUntouched()
    {
        var liveMainDb = Path.Combine(_liveHostDir, ShowcaseOptions.DefaultMainDbFileName);
        var sentinelContent = "live-sentinel"u8.ToArray();
        File.WriteAllBytes(liveMainDb, sentinelContent);
        var lastWriteBefore = File.GetLastWriteTimeUtc(liveMainDb);

        var showcaseHangfire = Path.Combine(_showcaseDir, ShowcaseOptions.DefaultHangfireDbFileName);

        var ex = Assert.Throws<ShowcaseLiveDatabaseGuardException>(() =>
            ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(
                $"Data Source={liveMainDb};Default Timeout=30;",
                $"Data Source={showcaseHangfire};",
                [_liveHostDir]));

        Assert.Contains("DefaultConnection", ex.Message);
        Assert.Equal(sentinelContent, File.ReadAllBytes(liveMainDb));
        Assert.Equal(lastWriteBefore, File.GetLastWriteTimeUtc(liveMainDb));
    }

    [Fact]
    public void EnsureNotLiveDatabase_WhenPointingAtLiveHangfireDb_Throws()
    {
        var showcaseMain = Path.Combine(_showcaseDir, ShowcaseOptions.DefaultMainDbFileName);
        var liveHangfire = Path.Combine(_liveHostDir, ShowcaseOptions.DefaultHangfireDbFileName);

        var ex = Assert.Throws<ShowcaseLiveDatabaseGuardException>(() =>
            ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(
                $"Data Source={showcaseMain};",
                $"Data Source={liveHangfire};",
                [_liveHostDir]));

        Assert.Contains("HangfireConnection", ex.Message);
    }

    [Fact]
    public void EnsureNotLiveDatabase_WhenIsolatedInShowcaseDirectoryOrInMemory_Succeeds()
    {
        var showcaseMain = Path.Combine(_showcaseDir, ShowcaseOptions.DefaultMainDbFileName);
        var showcaseHangfire = Path.Combine(_showcaseDir, ShowcaseOptions.DefaultHangfireDbFileName);

        ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(
            $"Data Source={showcaseMain};Default Timeout=30;",
            $"Data Source={showcaseHangfire};",
            [_liveHostDir]);

        ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(
            "Data Source=:memory:;",
            "Data Source=:memory:;",
            [_liveHostDir]);

        ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(
            "Data Source=file::memory:?cache=shared;",
            "Data Source=:memory:;",
            [_liveHostDir]);
    }

    [Theory]
    [InlineData("DataSource={0};")]
    [InlineData("Filename={0};")]
    [InlineData("Data Source=\"{0}\";")]
    public void EnsureNotLiveDatabase_WithSqliteAliasesOrQuotedLivePath_ThrowsAndLeavesLiveFileUntouched(string format)
    {
        var liveMainDb = Path.Combine(_liveHostDir, ShowcaseOptions.DefaultMainDbFileName);
        var sentinelContent = "live-alias-sentinel"u8.ToArray();
        File.WriteAllBytes(liveMainDb, sentinelContent);
        var showcaseHangfire = Path.Combine(_showcaseDir, ShowcaseOptions.DefaultHangfireDbFileName);

        var connStr = string.Format(format, liveMainDb);
        var ex = Assert.Throws<ShowcaseLiveDatabaseGuardException>(() =>
            ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(
                connStr,
                $"Data Source={showcaseHangfire};",
                [_liveHostDir]));

        Assert.Contains("DefaultConnection", ex.Message);
        Assert.Equal(sentinelContent, File.ReadAllBytes(liveMainDb));
    }

    [Fact]
    public void EnsureNotLiveDatabase_WithFileUriPointingAtLiveDb_Throws()
    {
        var liveMainDb = Path.Combine(_liveHostDir, ShowcaseOptions.DefaultMainDbFileName);
        var showcaseHangfire = Path.Combine(_showcaseDir, ShowcaseOptions.DefaultHangfireDbFileName);
        var fileUri = new Uri(liveMainDb).AbsoluteUri + "?mode=ro";

        var ex = Assert.Throws<ShowcaseLiveDatabaseGuardException>(() =>
            ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(
                $"Data Source={fileUri};",
                $"Data Source={showcaseHangfire};",
                [_liveHostDir]));

        Assert.Contains("DefaultConnection", ex.Message);
    }
}
