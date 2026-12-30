using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Tests.Security;

public sealed class SandboxCustomizationValidationTests
{
    [Theory]
    [InlineData("MY_LICENSE_KEY")]
    [InlineData("_PRIVATE_123")]
    [InlineData("SixLaborsLicenseKey")]
    [InlineData("a")]
    [InlineData("A_b_0")]
    public void ValidateEnvVarName_AcceptsValidPosixNames(string name)
    {
        var validated = SandboxCustomizationValidator.ValidateEnvVarName(name);
        Assert.Equal(name, validated);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1INVALID")]
    [InlineData("HAS-DASH")]
    [InlineData("HAS SPACE")]
    [InlineData("HAS.DOT")]
    [InlineData("FOO=BAR")]
    [InlineData("BAD\nNAME")]
    [InlineData("BAD\rNAME")]
    [InlineData("BAD\0NAME")]
    [InlineData("BAD\tNAME")]
    public void ValidateEnvVarName_RejectsInvalidAndControlCharNames(string? name)
    {
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateEnvVarName(name));
    }

    [Fact]
    public void ReservedEnvironmentVariables_ContainsAll25CanonicalEntries()
    {
        Assert.Equal(25, SandboxCustomizationConstants.ReservedEnvironmentVariableList.Count);

        string[] expected =
        [
            "PATH", "HOME", "DOTNET_ROOT", "DOTNET_ROLL_FORWARD", "NUGET_PACKAGES",
            "CARGO_HOME", "RUSTUP_HOME", "npm_config_cache", "npm_config_store_dir",
            "npm_config_offline", "NPM_CONFIG_OFFLINE", "UV_CACHE_DIR", "MAVEN_OPTS",
            "PLAYWRIGHT_BROWSERS_PATH", "VSTEST_ARTIFACTS_BASE_DIRECTORY",
            "LANG", "LC_ALL", "LANGUAGE", "LD_PRELOAD", "LD_LIBRARY_PATH",
            "DOCKER_HOST", "OPENAI_API_KEY", "OLLAMA_API_KEY", "GITHUB_TOKEN", "GH_TOKEN"
        ];

        foreach (var variable in expected)
        {
            Assert.Contains(variable, SandboxCustomizationConstants.ReservedEnvironmentVariableList);
            Assert.Throws<SandboxCustomizationValidationException>(() =>
                SandboxCustomizationValidator.ValidateEnvVarName(variable));
            Assert.Throws<SandboxCustomizationValidationException>(() =>
                SandboxCustomizationValidator.ValidateEnvVarName(variable.ToLowerInvariant()));
            Assert.Throws<SandboxCustomizationValidationException>(() =>
                SandboxCustomizationValidator.ValidateEnvVarName(variable.ToUpperInvariant()));
        }
    }

    [Fact]
    public void ValidateEnvVarDefinition_EnforcesSecretPlainValueNullInvariant_AndDefaults()
    {
        Assert.Equal(SandboxEnvExposurePolicy.OptIn, SandboxCustomizationValidator.GetDefaultExposurePolicy(isSecret: true));
        Assert.False(SandboxCustomizationValidator.GetDefaultAllowInReadOnlyIdeation(isSecret: true));
        Assert.True(SandboxCustomizationValidator.GetDefaultAllowInReadOnlyIdeation(isSecret: false));

        var secretWithPlainValue = new SandboxEnvVarDefinition
        {
            Name = "MY_LICENSE",
            IsSecret = true,
            PlainValue = "should-be-rejected",
            ExposurePolicy = SandboxEnvExposurePolicy.OptIn
        };
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateEnvVarDefinition(secretWithPlainValue));

        var validSecret = new SandboxEnvVarDefinition
        {
            Name = "MY_LICENSE",
            IsSecret = true,
            PlainValue = null,
            ExposurePolicy = SandboxCustomizationValidator.GetDefaultExposurePolicy(isSecret: true),
            AllowInReadOnlyIdeation = SandboxCustomizationValidator.GetDefaultAllowInReadOnlyIdeation(isSecret: true)
        };
        SandboxCustomizationValidator.ValidateEnvVarDefinition(validSecret);
        Assert.Equal("MY_LICENSE", validSecret.NormalizedName);

        var nonSecretWithNull = new SandboxEnvVarDefinition
        {
            Name = "MY_FLAG",
            IsSecret = false,
            PlainValue = null
        };
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateEnvVarDefinition(nonSecretWithNull));

        var nonSecretWithControlChar = new SandboxEnvVarDefinition
        {
            Name = "MY_FLAG",
            IsSecret = false,
            PlainValue = "line1\nline2"
        };
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateEnvVarDefinition(nonSecretWithControlChar));
    }

    [Theory]
    [InlineData("pmad-localapi")]
    [InlineData("lib.v2")]
    [InlineData("0shared_core")]
    [InlineData("a")]
    public void ValidateReferenceAlias_AcceptsValidSlugs(string alias)
    {
        Assert.Equal(alias, SandboxCustomizationValidator.ValidateReferenceAlias(alias));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("foo/bar")]
    [InlineData("foo\\bar")]
    [InlineData("foo bar")]
    [InlineData("Uppercase")]
    [InlineData("-leading-dash")]
    [InlineData("_leading_underscore")]
    [InlineData(".leading-dot")]
    [InlineData("bad\nalias")]
    [InlineData("bad\ralias")]
    [InlineData("bad\0alias")]
    [InlineData("clone")]
    [InlineData("attachments")]
    [InlineData("memory")]
    [InlineData("skills")]
    [InlineData("tmp")]
    [InlineData("refs")]
    [InlineData("task-123")]
    [InlineData("task-abc")]
    public void ValidateReferenceAlias_RejectsInvalidAndReservedSubpaths(string? alias)
    {
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateReferenceAlias(alias));
    }

    [Fact]
    public void ValidateReferenceAlias_RejectsOver64Characters()
    {
        var maxValid = new string('a', 64);
        Assert.Equal(maxValid, SandboxCustomizationValidator.ValidateReferenceAlias(maxValid));

        var tooLong = new string('a', 65);
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateReferenceAlias(tooLong));
    }

    [Fact]
    public void ValidateReferenceMount_EnforcesSourceKindExclusivity_AndRejectsSelfReference()
    {
        var ownerUid = Guid.NewGuid();
        var otherUid = Guid.NewGuid();

        // Self-reference rejected
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateReferenceMount(
                new SandboxReferenceMount
                {
                    Alias = "self-ref",
                    SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
                    TargetWorkspaceUid = ownerUid
                },
                ownerUid));

        // WorkspaceClone with HostDirectoryPath rejected
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateReferenceMount(
                new SandboxReferenceMount
                {
                    Alias = "bad-clone",
                    SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
                    TargetWorkspaceUid = otherUid,
                    HostDirectoryPath = "/some/path"
                },
                ownerUid));

        // WorkspaceClone missing TargetWorkspaceUid rejected
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateReferenceMount(
                new SandboxReferenceMount
                {
                    Alias = "bad-clone",
                    SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
                    TargetWorkspaceUid = null
                },
                ownerUid));

        // HostDirectory with TargetWorkspaceUid rejected
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateReferenceMount(
                new SandboxReferenceMount
                {
                    Alias = "bad-host",
                    SourceKind = SandboxReferenceSourceKind.HostDirectory,
                    TargetWorkspaceUid = otherUid,
                    HostDirectoryPath = "/some/path"
                },
                ownerUid));

        // HostDirectory with empty HostDirectoryPath rejected
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateReferenceMount(
                new SandboxReferenceMount
                {
                    Alias = "bad-host",
                    SourceKind = SandboxReferenceSourceKind.HostDirectory,
                    HostDirectoryPath = "   "
                },
                ownerUid));

        // Valid WorkspaceClone and HostDirectory
        var validClone = new SandboxReferenceMount
        {
            Alias = "sibling-lib",
            SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
            TargetWorkspaceUid = otherUid
        };
        SandboxCustomizationValidator.ValidateReferenceMount(validClone, ownerUid);
        Assert.Equal("sibling-lib", validClone.NormalizedAlias);

        var validHost = new SandboxReferenceMount
        {
            Alias = "local-docs",
            SourceKind = SandboxReferenceSourceKind.HostDirectory,
            HostDirectoryPath = "  /opt/local-docs  "
        };
        SandboxCustomizationValidator.ValidateReferenceMount(validHost, ownerUid);
        Assert.Equal("/opt/local-docs", validHost.HostDirectoryPath);
    }

    [Fact]
    public void ValidateCollisions_DetectsCaseInsensitiveDuplicates()
    {
        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateNoCaseInsensitiveEnvNameCollisions(["MyKey", "mykey"], "test"));

        Assert.Throws<SandboxCustomizationValidationException>(() =>
            SandboxCustomizationValidator.ValidateNoCaseInsensitiveAliasCollisions(["lib-a", "LIB-A"], "test"));
    }

    [Fact]
    public void SandboxMountTable_EnforcesStrictlyReadOnlyForRefsMounts()
    {
        var table = new SandboxMountTable(
            SandboxMountTable.WorkspaceVirtualRoot,
            [
                new VirtualMountEntry(
                    virtualSubPath: "refs/pmad",
                    virtualMountPath: SandboxMountTable.BuildVirtualReferenceMountPath("pmad"),
                    hostDirectoryPath: "/host/pmad",
                    wslTargetDirectoryPath: "/host/pmad",
                    isReadOnly: false,
                    allowWriteInReadOnlyScope: true)
            ]);

        var entry = Assert.Single(table.Entries);
        Assert.Equal("/workspace/refs/pmad", entry.VirtualMountPath);
        Assert.True(entry.IsReadOnly);
        Assert.False(entry.AllowWriteInReadOnlyScope);

        Assert.True(SandboxMountTable.IsReadOnlyVirtualMountPath("/workspace/refs"));
        Assert.True(SandboxMountTable.IsReadOnlyVirtualMountPath("/workspace/refs/pmad/src/Program.cs"));
        Assert.True(SandboxMountTable.IsReadOnlyVirtualMountPath("/workspace/clone/../refs/pmad/README.md"));
    }

    [Fact]
    public void SandboxScopeDescriptor_IsTriageScope_DetectsCacheKeyAndContainerSuffix()
    {
        var mountTable = new SandboxMountTable(SandboxMountTable.WorkspaceVirtualRoot);

        var standard = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            mountTable,
            workspaceId: 1,
            containerName: "ncf-ws-1");
        Assert.False(standard.IsTriageScope());

        var ideation = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.RestrictedReadOnly,
            mountTable,
            workspaceId: 1,
            containerName: "ncf-ws-1-ro");
        Assert.False(ideation.IsTriageScope());

        var triageByKey = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.RestrictedReadOnly,
            mountTable,
            workspaceId: 1,
            scopeCacheKey: SandboxScopeDescriptor.BuildTriageCacheKey(1));
        Assert.True(triageByKey.IsTriageScope());

        var triageByBaseName = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.RestrictedReadOnly,
            mountTable,
            workspaceId: 1,
            containerName: SandboxScopeDescriptor.BuildTriageContainerBaseName("ncf-ws-1"));
        Assert.True(triageByBaseName.IsTriageScope());

        var triageByRoName = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.RestrictedReadOnly,
            mountTable,
            workspaceId: 1,
            containerName: "ncf-ws-1-triage-ro");
        Assert.True(triageByRoName.IsTriageScope());

        var standardNamedTriage = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            mountTable,
            workspaceId: 1,
            containerName: "foo-triage");
        Assert.False(standardNamedTriage.IsTriageScope());

        var taskWorktreeNamedTriage = new SandboxScopeDescriptor(
            SandboxScopeKind.TaskWorktree,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.RestrictedReadOnly,
            mountTable,
            workspaceId: 1,
            taskId: 5,
            containerName: "foo-triage-ro");
        Assert.False(taskWorktreeNamedTriage.IsTriageScope());
    }
}
