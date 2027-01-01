using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Skills;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Components.Workspaces;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class WorkspaceSettingsTabSkillsTests : BunitContext, IDisposable
{
    private readonly WorkspaceStateService _workspaceState = new();
    private readonly InMemoryWorkspaceRepository _workspaceRepo = new();
    private readonly Mock<IWslMetadataService> _wslMock = new();
    private readonly Mock<IGitMirrorSyncService> _mirrorMock = new();
    private readonly ToastService _toastService;
    private readonly string _tempWorkspaceDir;

    public WorkspaceSettingsTabSkillsTests()
    {
        _toastService = TestServices.CreateToastService();
        _tempWorkspaceDir = Path.Combine(Path.GetTempPath(), "ws-skills-tab-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempWorkspaceDir);

        _wslMock.Setup(w => w.GetDefaultDistributionName())
            .Returns("Ubuntu");
        _wslMock.Setup(w => w.GetDefaultUserName())
            .Returns("user");

        Services.AddSingleton(_workspaceState);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepo);
        Services.AddSingleton(_wslMock.Object);
        Services.AddSingleton(_mirrorMock.Object);
        Services.AddSingleton(_toastService);

        var skillsService = new SkillsService();
        var bundledProvider = new BundledSkillsProvider();
        var factory = new WorkspaceSkillsServiceFactory(skillsService, bundledProvider, NullLogger<WorkspaceSkillsService>.Instance);
        Services.AddSingleton<IWorkspaceSkillsServiceFactory>(factory);
        Services.AddSingleton(Mock.Of<IWorkspaceVerificationUiService>());
    }

    public new void Dispose()
    {
        base.Dispose();
        if (Directory.Exists(_tempWorkspaceDir))
        {
            Directory.Delete(_tempWorkspaceDir, true);
        }
    }

    [Fact]
    public void WorkspaceSettingsTab_RendersGlobalSkillsSection_AndCandidateSkills()
    {
        var ws = new Workspace
        {
            Id = 1,
            Name = "TestRepo",
            RepositoryPath = _tempWorkspaceDir,
            GlobalSkillsInjectionMode = GlobalSkillsInjectionMode.Inherit
        };
        _workspaceState.SetActiveWorkspace(ws);

        var cut = Render<WorkspaceSettingsTab>();

        Assert.Contains("Global Skills Injection &amp; Stack Tooling", cut.Markup);
        Assert.Contains("csharp-nav", cut.Markup);
        Assert.Contains("mdfetch", cut.Markup);
        Assert.Contains("codecondenser", cut.Markup);

        var select = cut.Find("select[value='Inherit']");
        Assert.NotNull(select);
    }

    [Fact]
    public void WorkspaceSettingsTab_ChangingInjectionMode_UpdatesWorkspaceEntity()
    {
        var ws = new Workspace
        {
            Id = 2,
            Name = "ModeChangeRepo",
            RepositoryPath = _tempWorkspaceDir,
            GlobalSkillsInjectionMode = GlobalSkillsInjectionMode.Inherit
        };
        _workspaceState.SetActiveWorkspace(ws);

        var cut = Render<WorkspaceSettingsTab>();

        // Find the injection mode select
        var select = cut.Find("#global-skills-injection-mode");
        select.Change("ForceDisabled");

        Assert.Equal(GlobalSkillsInjectionMode.ForceDisabled, ws.GlobalSkillsInjectionMode);
        Assert.Contains("Disabled via Local Workspace Override", cut.Markup);

        var updatedSelect = cut.Find("#global-skills-injection-mode");
        updatedSelect.Change("ForceEnabled");
        Assert.Equal(GlobalSkillsInjectionMode.ForceEnabled, ws.GlobalSkillsInjectionMode);
        Assert.Contains("Force Enabled", cut.Markup);
    }

    [Fact]
    public void WorkspaceSettingsTab_TogglingCandidateSkill_UpdatesDisabledGlobalSkillsJson()
    {
        var ws = new Workspace
        {
            Id = 3,
            Name = "SkillToggleRepo",
            RepositoryPath = _tempWorkspaceDir,
            GlobalSkillsInjectionMode = GlobalSkillsInjectionMode.Inherit,
            DisabledGlobalSkillsJson = null
        };
        _workspaceState.SetActiveWorkspace(ws);

        var cut = Render<WorkspaceSettingsTab>();

        // Find checkbox for csharp-nav by id
        var checkbox = cut.Find("#skill-toggle-csharp-nav");

        // Uncheck csharp-nav
        checkbox.Change(false);

        Assert.NotNull(ws.DisabledGlobalSkillsJson);
        Assert.Contains("csharp-nav", ws.DisabledGlobalSkillsJson);

        // Re-check it
        var updatedCheckbox = cut.Find("#skill-toggle-csharp-nav");
        updatedCheckbox.Change(true);

        Assert.NotNull(ws.DisabledGlobalSkillsJson);
        Assert.DoesNotContain("csharp-nav", ws.DisabledGlobalSkillsJson);
    }

    [Fact]
    public async Task WorkspaceSettingsTab_OnNonWindows_HidesWslDirect_ShowsV7Preview_AndPersistsCapabilitiesWhenModified()
    {
        File.WriteAllText(Path.Combine(_tempWorkspaceDir, "MyApp.csproj"), "<Project />");
        var ws = new Workspace
        {
            Id = 4,
            Name = "LinuxContainerRepo",
            RepositoryPath = _tempWorkspaceDir,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ContainerImage = null
        };
        await _workspaceRepo.CreateAsync(ws);
        _workspaceState.SetActiveWorkspace(ws);

        var cut = Render<WorkspaceSettingsTab>(ps => ps.Add(p => p.IsWindowsOverride, false));

        var modeOptions = cut.FindAll("#ws-execution-mode-select option").Select(o => o.GetAttribute("value")).ToList();
        Assert.DoesNotContain("WslDirect", modeOptions);
        Assert.Contains("ncf-agent-dotnet:v7", cut.Find("#ws-stack-image-preview").TextContent);

        cut.Find("#ws-cap-playwright").Change(true);
        cut.Find("#ws-cap-workloads").Input("maui-android");
        await cut.Find(".ws-settings-save-btn").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var persisted = WorkspaceContainerConfigStore.Read(_tempWorkspaceDir);
        Assert.NotNull(persisted);
        Assert.True(persisted.IncludePlaywrightDeps);
        Assert.Equal(["maui-android"], persisted.DotnetWorkloads);
    }

    [Fact]
    public void WorkspaceSettingsTab_MalformedConfigJson_DisplaysExplicitWarning()
    {
        var cfgDir = Path.Combine(_tempWorkspaceDir, ".nightcodeforge");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(Path.Combine(cfgDir, "config.json"), "{ broken");

        var ws = new Workspace
        {
            Id = 5,
            Name = "BrokenConfigRepo",
            RepositoryPath = _tempWorkspaceDir,
            ExecutionMode = ExecutionMode.ContainerSandbox
        };
        _workspaceState.SetActiveWorkspace(ws);

        var cut = Render<WorkspaceSettingsTab>(ps => ps.Add(p => p.IsWindowsOverride, false));

        Assert.Contains("Malformed JSON", cut.Find("#ws-container-config-error").TextContent);
    }

    [Fact]
    public void WorkspaceSettingsTab_PinnedStockImageBypassingComposedStack_ShowsWarningAndClearsOnClick()
    {
        var mobileDir = Path.Combine(_tempWorkspaceDir, "src", "Mobile");
        Directory.CreateDirectory(mobileDir);
        File.WriteAllText(Path.Combine(mobileDir, "Mobile.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <UseMaui Condition="'$(CI)' == 'false'">true</UseMaui>
                <TargetFrameworks>net10.0;net10.0-android</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);

        var ws = new Workspace
        {
            Id = 6,
            Name = "PinnedMauiRepo",
            RepositoryPath = _tempWorkspaceDir,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ContainerImage = "ncf-agent-dotnet:v7"
        };
        _workspaceState.SetActiveWorkspace(ws);

        var cut = Render<WorkspaceSettingsTab>(ps => ps.Add(p => p.IsWindowsOverride, false));

        var warning = cut.Find("#ws-pinned-image-warning");
        Assert.Contains("ncf-agent-dotnet:v7", warning.TextContent);
        Assert.Contains("ncf-stack-<composed>:v7", warning.TextContent);
        Assert.Contains("maui-tizen", cut.Markup);

        cut.Find("#ws-use-auto-resolved-image-btn").Click();

        Assert.Null(ws.ContainerImage);
        Assert.Empty(cut.FindAll("#ws-pinned-image-warning"));
        Assert.Contains("ncf-stack-<composed>:v7", cut.Find("#ws-stack-image-preview").TextContent);
    }
}
