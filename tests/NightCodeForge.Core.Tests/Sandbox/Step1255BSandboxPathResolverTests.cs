using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Tests.Sandbox;

public sealed class Step1255BSandboxPathResolverTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceDir;
    private readonly string _refDir;
    private readonly string _outsideDir;

    public Step1255BSandboxPathResolverTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-1255b-path-{Guid.NewGuid():N}");
        _workspaceDir = Path.Combine(_tempRoot, ".nightcodeforge", "wks", "7");
        _refDir = Path.Combine(_tempRoot, "sibling-lib");
        _outsideDir = Path.Combine(_tempRoot, "outside-secret");

        Directory.CreateDirectory(Path.Combine(_workspaceDir, "clone"));
        Directory.CreateDirectory(Path.Combine(_workspaceDir, "refs", "lib"));
        Directory.CreateDirectory(_refDir);
        Directory.CreateDirectory(_outsideDir);

        File.WriteAllText(Path.Combine(_refDir, "Api.cs"), "public class Api {}");
        File.WriteAllText(Path.Combine(_outsideDir, "secret.txt"), "top-secret");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore cleanup lock in temp folder.
        }
    }

    private SandboxScopeDescriptor CreateScopeWithRef(ExecutionMode mode = ExecutionMode.ContainerSandbox)
    {
        var refEntry = new VirtualMountEntry(
            virtualSubPath: "refs/lib",
            virtualMountPath: SandboxMountTable.BuildVirtualReferenceMountPath("lib"),
            hostDirectoryPath: _refDir,
            wslTargetDirectoryPath: "/mnt/c/sibling-lib",
            isReadOnly: false, // SandboxMountTable must force IsReadOnly = true
            allowWriteInReadOnlyScope: true); // Must be forced false

        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: _workspaceDir,
            wslWorkingDirectory: "/home/dev/.nightcodeforge/wks/7",
            isReadOnly: false,
            hostCloneDirectory: Path.Combine(_workspaceDir, "clone"),
            wslCloneDirectory: "/home/dev/.nightcodeforge/wks/7/clone",
            additionalEntries: [refEntry]);

        return new SandboxScopeDescriptor(
            scopeKind: SandboxScopeKind.WorkspaceClone,
            executionMode: mode,
            securityTier: SandboxSecurityTier.Standard,
            mountTable: mountTable,
            workspaceId: 7,
            hostWorkspacePath: _workspaceDir,
            canonicalClonePath: Path.Combine(_workspaceDir, "clone"),
            defaultWorkingDirectory: "/workspace/clone");
    }

    [Fact]
    public void ResolveHostPath_AllowsReadOfMountedRef_AndBlocksWriteAndUnmountedAlias()
    {
        var resolver = new SandboxPathResolver(CreateScopeWithRef());

        var resolved = resolver.ResolveHostPath("/workspace/refs/lib/Api.cs", forWrite: false);
        Assert.Equal(Path.GetFullPath(Path.Combine(_refDir, "Api.cs")), resolved);

        Assert.Throws<UnauthorizedAccessException>(() =>
            resolver.ResolveHostPath("/workspace/refs/lib/Api.cs", forWrite: true));

        Assert.Throws<UnauthorizedAccessException>(() =>
            resolver.ResolveHostPath("/workspace/refs/unknown/Api.cs", forWrite: false));

        Assert.Throws<UnauthorizedAccessException>(() =>
            resolver.ResolveHostPath("/workspace/refs/lib/../../outside-secret/secret.txt", forWrite: false));

        Assert.Throws<UnauthorizedAccessException>(() =>
            resolver.ResolveBashWorkingDirectory("/workspace/refs/unknown", ExecutionTier.ContainerSandbox));
    }

    [Fact]
    public void ResolveHostPath_RecognizesAlreadyMappedWksRefsPath_AndEnforcesReadOnly()
    {
        var resolver = new SandboxPathResolver(CreateScopeWithRef());
        var mappedStubPath = Path.Combine(_workspaceDir, "refs", "lib", "Api.cs");

        var resolved = resolver.ResolveHostPath(mappedStubPath, forWrite: false);
        Assert.Equal(Path.GetFullPath(Path.Combine(_refDir, "Api.cs")), resolved);

        Assert.Throws<UnauthorizedAccessException>(() =>
            resolver.ResolveHostPath(mappedStubPath, forWrite: true));
    }

    [Fact]
    public void TranslateBashCommand_RewritesRefPathsForWslDirectAndBareHost()
    {
        var resolver = new SandboxPathResolver(CreateScopeWithRef(ExecutionMode.WslDirect))
        {
            IsWindowsOverride = false
        };

        var wslTranslated = resolver.TranslateBashCommand(
            "rg 'class Api' /workspace/refs/lib",
            ExecutionTier.WslDirect);
        Assert.Contains("/mnt/c/sibling-lib", wslTranslated);
        Assert.DoesNotContain("/workspace/refs/lib", wslTranslated);

        var bareTranslated = resolver.TranslateBashCommand(
            "cat /workspace/refs/lib/Api.cs",
            ExecutionTier.BareHost);
        Assert.Contains(_refDir.Replace('\\', '/'), bareTranslated);
        Assert.DoesNotContain("/workspace/refs/lib", bareTranslated);
    }

    [Theory]
    [InlineData("rm /workspace/refs/lib/Api.cs")]
    [InlineData("mv /workspace/refs/lib/Api.cs /workspace/clone/Api.cs")]
    [InlineData("touch /workspace/refs/lib/new.cs")]
    [InlineData("mkdir /workspace/refs/lib/sub")]
    [InlineData("sed -i 's/Api/Other/' /workspace/refs/lib/Api.cs")]
    [InlineData("perl -pi -e 's/Api/Other/' /workspace/refs/lib/Api.cs")]
    [InlineData("find /workspace/refs/lib -name '*.cs' -delete")]
    [InlineData("find /workspace/refs/lib -exec rm {} +")]
    [InlineData("cp /workspace/clone/foo.cs /workspace/refs/lib/foo.cs")]
    [InlineData("echo x > /workspace/refs/lib/out.txt")]
    [InlineData("echo x >> /workspace/refs/lib/out.txt")]
    [InlineData("cd /workspace/refs/lib && rm Api.cs")]
    [InlineData("rm /mnt/c/sibling-lib/Api.cs")]
    [InlineData("bash -c \"rm /workspace/refs/lib/f\"")]
    [InlineData("sh -c \"echo x > /workspace/refs/lib/f\"")]
    [InlineData("python3 -c \"open('/workspace/refs/lib/f','w').write('x')\"")]
    [InlineData("python3 -c \"open('/workspace/refs/lib/a.txt', mode='w').write('x')\"")]
    [InlineData("python3 -c \"open('/workspace/refs/lib/a.txt', 'w').write('x'); ok=1\"")]
    [InlineData("node -e \"require('fs').writeFileSync('/workspace/refs/lib/f','x')\"")]
    [InlineData("node -e \"fs.writeFileSync('/workspace/refs/lib/a.txt', 'x'); const r=1\"")]
    [InlineData("perl -e \"open(my $f, '>', '/workspace/refs/lib/a.txt'); $x=1\"")]
    public void TranslateBashCommand_BlocksMutatingCommandsTargetingRefs(string command)
    {
        var resolver = new SandboxPathResolver(CreateScopeWithRef());

        Assert.Throws<UnauthorizedAccessException>(() =>
            resolver.TranslateBashCommand(command, ExecutionTier.ContainerSandbox));
    }

    [Theory]
    [InlineData("cat /workspace/refs/lib/Api.cs")]
    [InlineData("rg class /workspace/refs/lib")]
    [InlineData("ls -la /workspace/refs/lib")]
    [InlineData("cp /workspace/refs/lib/Api.cs /workspace/clone/Api.cs")]
    [InlineData("python3 -c \"print(open('/workspace/refs/lib/f').read())\"")]
    [InlineData("python3 -c \"print(open('/workspace/refs/lib/a.txt').read()); ok=1\"")]
    public void TranslateBashCommand_AllowsReadOnlyCommandsTargetingRefs(string command)
    {
        var resolver = new SandboxPathResolver(CreateScopeWithRef());

        var translated = resolver.TranslateBashCommand(command, ExecutionTier.ContainerSandbox);
        Assert.Equal(command, translated);
    }

    [Fact]
    public void ResolveHostPath_BlocksSymlinkEscapingReferenceMountRoot()
    {
        var linkPath = Path.Combine(_refDir, "escape.txt");
        var targetFile = Path.Combine(_outsideDir, "secret.txt");
        try
        {
            File.CreateSymbolicLink(linkPath, targetFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Environment does not allow creating symlinks (e.g., Windows without Developer Mode).
            return;
        }

        var resolver = new SandboxPathResolver(CreateScopeWithRef());
        Assert.Throws<UnauthorizedAccessException>(() =>
            resolver.ResolveHostPath("/workspace/refs/lib/escape.txt", forWrite: false));
    }
}
