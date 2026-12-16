using NightCodeForge.Core.Domain;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli.Hosting;

/// <summary>
/// Resolved launch coordinates for <c>NightCodeForge.Web</c>.
/// </summary>
public sealed record ShowcaseWebHostTarget(
    string WebDllPath,
    string ContentRootPath,
    string EnvironmentName);

/// <summary>
/// Locates the <c>NightCodeForge.Web.dll</c> binary, appropriate <c>--contentRoot</c>, and
/// <c>ASPNETCORE_ENVIRONMENT</c> so .NET 10 <c>MapStaticAssets()</c> resolves scoped CSS and static assets cleanly.
/// </summary>
public static class ShowcaseWebHostLocator
{
    private const string WebProjectRelativePath = "src\\NightCodeForge.Web";
    private const string WebDllFileName = "NightCodeForge.Web.dll";
    private const string WebCsprojFileName = NcfConstants.WebCsprojFileName;
    private const string SolutionFileName = "NightCodeForge.slnx";
    private const string StaticWebAssetsManifestFileName = "NightCodeForge.Web.staticwebassets.endpoints.json";
    private const string WwwrootDirectoryName = "wwwroot";
    private const string BinDirectoryName = "bin";
    private const string TargetFrameworkFolder = "net10.0";
    private const string ReleaseConfig = "Release";
    private const string DebugConfig = "Debug";
    private const string ProductionEnvironment = "Production";
    private const string DevelopmentEnvironment = "Development";

    public static ShowcaseWebHostTarget Resolve(string? explicitWebDllPath, string? explicitWebProjectPath)
    {
        var explicitProjectDir = ResolveExplicitProjectDirectory(explicitWebProjectPath);

        if (!string.IsNullOrWhiteSpace(explicitWebDllPath))
        {
            var fullDll = Path.GetFullPath(explicitWebDllPath);
            if (!File.Exists(fullDll))
            {
                throw new ShowcaseCliException($"Specified --web-dll was not found: '{fullDll}'.");
            }

            return BuildTargetFromDll(fullDll, explicitProjectDir);
        }

        if (explicitProjectDir != null)
        {
            var foundDll = FindCompiledWebDllInProject(explicitProjectDir);
            if (foundDll == null)
            {
                throw new ShowcaseCliException(
                    $"Could not locate compiled '{WebDllFileName}' under '{Path.Combine(explicitProjectDir, BinDirectoryName)}'. Build NightCodeForge.Web first or supply --web-dll.");
            }

            return BuildTargetFromDll(foundDll, explicitProjectDir);
        }

        // 1. Check sibling NightCodeForge.Web.dll (published or shared bin directory)
        var siblingDll = Path.Combine(AppContext.BaseDirectory, WebDllFileName);
        if (File.Exists(siblingDll))
        {
            var repoWebProj = FindWebProjectFromRepoRoot();
            return BuildTargetFromDll(siblingDll, repoWebProj);
        }

        // 2. Discover repo root and resolve src/NightCodeForge.Web
        var discoveredProj = FindWebProjectFromRepoRoot();
        if (discoveredProj != null)
        {
            var compiledDll = FindCompiledWebDllInProject(discoveredProj);
            if (compiledDll != null)
            {
                return BuildTargetFromDll(compiledDll, discoveredProj);
            }

            throw new ShowcaseCliException(
                $"Found web project at '{discoveredProj}', but compiled '{WebDllFileName}' was not found under {BinDirectoryName}/. Build NightCodeForge.Web first or pass --web-dll.");
        }

        throw new ShowcaseCliException(
            $"Unable to locate '{WebDllFileName}'. Pass --web-dll <path> or --web-project <dir>.");
    }

    private static string? ResolveExplicitProjectDirectory(string? explicitWebProjectPath)
    {
        if (string.IsNullOrWhiteSpace(explicitWebProjectPath))
        {
            return null;
        }

        var full = Path.GetFullPath(explicitWebProjectPath);
        if (File.Exists(full) &&
            string.Equals(Path.GetFileName(full), WebCsprojFileName, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(full)!;
        }

        if (Directory.Exists(full) && File.Exists(Path.Combine(full, WebCsprojFileName)))
        {
            return full;
        }

        throw new ShowcaseCliException($"Specified --web-project does not point to a valid '{WebCsprojFileName}' project directory: '{full}'.");
    }

    private static ShowcaseWebHostTarget BuildTargetFromDll(string fullDllPath, string? projectDirHint)
    {
        var dllDir = Path.GetDirectoryName(fullDllPath)!;

        // Published output has wwwroot directly alongside NightCodeForge.Web.dll
        if (Directory.Exists(Path.Combine(dllDir, WwwrootDirectoryName)) &&
            File.Exists(Path.Combine(dllDir, StaticWebAssetsManifestFileName)))
        {
            return new ShowcaseWebHostTarget(fullDllPath, dllDir, ProductionEnvironment);
        }

        var contentRoot = projectDirHint ?? FindWebProjectFromAncestor(dllDir);
        if (contentRoot != null && Directory.Exists(contentRoot))
        {
            return new ShowcaseWebHostTarget(fullDllPath, contentRoot, DevelopmentEnvironment);
        }

        if (Directory.Exists(Path.Combine(dllDir, WwwrootDirectoryName)))
        {
            return new ShowcaseWebHostTarget(fullDllPath, dllDir, ProductionEnvironment);
        }

        return new ShowcaseWebHostTarget(fullDllPath, dllDir, DevelopmentEnvironment);
    }

    private static string? FindCompiledWebDllInProject(string webProjectDir)
    {
        var binDir = Path.Combine(webProjectDir, BinDirectoryName);
        if (!Directory.Exists(binDir))
        {
            return null;
        }

        var preferredConfig = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}{ReleaseConfig}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? new[] { ReleaseConfig, DebugConfig }
            : new[] { DebugConfig, ReleaseConfig };

        foreach (var config in preferredConfig)
        {
            var candidate = Path.Combine(binDir, config, TargetFrameworkFolder, WebDllFileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Directory.EnumerateFiles(binDir, WebDllFileName, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static string? FindWebProjectFromRepoRoot() =>
        FindWebProjectFromAncestor(AppContext.BaseDirectory)
        ?? FindWebProjectFromAncestor(Directory.GetCurrentDirectory());

    private static string? FindWebProjectFromAncestor(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, SolutionFileName)))
            {
                var webDir = Path.Combine(dir.FullName, WebProjectRelativePath.Replace('\\', Path.DirectorySeparatorChar));
                if (File.Exists(Path.Combine(webDir, WebCsprojFileName)))
                {
                    return webDir;
                }
            }

            if (File.Exists(Path.Combine(dir.FullName, WebCsprojFileName)))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
