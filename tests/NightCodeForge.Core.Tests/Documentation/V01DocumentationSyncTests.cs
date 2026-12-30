using System.Text.RegularExpressions;

namespace NightCodeForge.Core.Tests.Documentation;

public sealed class V01DocumentationSyncTests
{
    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "NightCodeForge.slnx")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing NightCodeForge.slnx.");
    }

    [Fact]
    public void ArchitectureDoc_HasZeroLocalFileSystemUris()
    {
        var repoRoot = FindRepositoryRoot();
        var archPath = Path.Combine(repoRoot, "docs", "ARCHITECTURE.md");
        var content = File.ReadAllText(archPath);

        Assert.DoesNotContain("file:///c:/Users/", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("file:///", content, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("docs/PLAN.md")]
    [InlineData("docs/ARCHITECTURE.md")]
    [InlineData("docs/fixes/README.md")]
    [InlineData("docs/features/README.md")]
    [InlineData("docs/archive/README.md")]
    public void CoreDocumentation_AllRelativeMarkdownLinksResolveToExistingTargets(string relativeDocPath)
    {
        var repoRoot = FindRepositoryRoot();
        var docFullPath = Path.Combine(repoRoot, relativeDocPath.Replace('/', Path.DirectorySeparatorChar));
        var docDir = Path.GetDirectoryName(docFullPath)!;
        var content = File.ReadAllText(docFullPath);

        var broken = new List<string>();
        foreach (Match match in Regex.Matches(content, @"\[[^\]]+\]\(([^)#\s]+)"))
        {
            var target = match.Groups[1].Value;
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var resolved = Path.GetFullPath(Path.Combine(docDir, target.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(resolved) && !Directory.Exists(resolved))
            {
                broken.Add($"{target} -> {resolved}");
            }
        }

        Assert.True(broken.Count == 0, $"Broken relative links in {relativeDocPath}:\n" + string.Join('\n', broken));
    }

    [Fact]
    public void ReadmeAndPlan_ReflectShippedV010CapabilitiesRoutesAndRemovedDocs()
    {
        var repoRoot = FindRepositoryRoot();
        var readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));
        var plan = File.ReadAllText(Path.Combine(repoRoot, "docs", "PLAN.md"));

        // README shipped v0.1.0 routes & capabilities
        Assert.Contains("/handoff", readme, StringComparison.Ordinal);
        Assert.Contains("/diagnostics/shell", readme, StringComparison.Ordinal);
        Assert.Contains("/files", readme, StringComparison.Ordinal);
        Assert.Contains("/memory", readme, StringComparison.Ordinal);
        Assert.Contains("NightCodeForge.Installer", readme, StringComparison.Ordinal);
        Assert.Contains("DevSkim & DiffGuard Security Gates (Available Now)", readme, StringComparison.Ordinal);
        Assert.Contains("Planned `v0.3`", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("LOCAL_LLM_OPTIMIZATIONS.md", readme, StringComparison.Ordinal);

        // PLAN.md cleanup
        Assert.DoesNotContain("LOCAL_LLM_OPTIMIZATIONS.md", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("REFERENCES.md", plan, StringComparison.Ordinal);
        Assert.Contains("Historical/archived", plan, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("11.78", plan, StringComparison.Ordinal);
        Assert.Contains("11.93", plan, StringComparison.Ordinal);
        Assert.Contains("Container Infrastructure, Security, Epics & Operator CLI", plan, StringComparison.Ordinal);
        Assert.Contains("Night Watch, Scheduled Tasks & Supply-Chain Hardening", plan, StringComparison.Ordinal);

        // ARCHITECTURE.md PiRpc diagram removal
        var arch = File.ReadAllText(Path.Combine(repoRoot, "docs", "ARCHITECTURE.md"));
        Assert.DoesNotContain("PiRpc[\"", arch, StringComparison.Ordinal);
        Assert.DoesNotContain("Fallback Engine| PiRpc", arch, StringComparison.Ordinal);
    }
}
