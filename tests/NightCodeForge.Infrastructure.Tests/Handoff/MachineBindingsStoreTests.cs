using System.Text.Json;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Infrastructure.Handoff;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public class MachineBindingsStoreTests : IDisposable
{
    private readonly string _tempRoot;

    public MachineBindingsStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf_bindings_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CrudAndEvents_PersistCamelCaseJsonAndFireRoutingOverrideChanged()
    {
        var store = new FileMachineBindingsStore(_tempRoot);
        var overrideEvents = new List<MachineRoutingTargetOverride>();
        var docEvents = new List<MachineBindingsDocument>();
        store.RoutingOverrideChanged += o => overrideEvents.Add(o);
        store.BindingsChanged += d => docEvents.Add(d);

        var uid = Guid.NewGuid();
        store.SetDefaultRepositoryRoot(@"C:\Users\dev\source\repos");
        store.SetRoutingTargetOverride(MachineRoutingTargetOverride.RemapLocalToRemote);
        store.UpsertWorkspaceBinding(uid, new WorkspaceMachineBinding
        {
            RepositoryPath = @"C:\Users\dev\source\repos\my-app",
            UseWslForContainers = true,
            WslDistribution = "Ubuntu",
            LastBoundAtUtc = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)
        });

        Assert.Single(overrideEvents);
        Assert.Equal(MachineRoutingTargetOverride.RemapLocalToRemote, overrideEvents[0]);
        Assert.Equal(3, docEvents.Count);

        var rawJson = File.ReadAllText(store.FilePath);
        using var jsonDoc = JsonDocument.Parse(rawJson);
        Assert.Equal("RemapLocalToRemote", jsonDoc.RootElement.GetProperty("routingTargetOverride").GetString());
        Assert.Equal(@"C:\Users\dev\source\repos", jsonDoc.RootElement.GetProperty("defaultRepositoryRoot").GetString());
        Assert.True(jsonDoc.RootElement.GetProperty("workspaces").TryGetProperty(uid.ToString(), out var wsElem));
        Assert.Equal("Ubuntu", wsElem.GetProperty("wslDistribution").GetString());

        // Reload from fresh store instance
        var reloaded = new FileMachineBindingsStore(_tempRoot);
        Assert.Equal(MachineRoutingTargetOverride.RemapLocalToRemote, reloaded.CurrentOverride);
        var loadedBinding = reloaded.GetWorkspaceBinding(uid);
        Assert.NotNull(loadedBinding);
        Assert.Equal(@"C:\Users\dev\source\repos\my-app", loadedBinding!.RepositoryPath);

        reloaded.RemoveWorkspaceBinding(uid);
        Assert.Null(reloaded.GetWorkspaceBinding(uid));
    }

    [Fact]
    public void CorruptJson_FailsFastWithHandoffConfigurationException()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, HandoffConstants.MachineBindingsFileName), "{ invalid json");

        var ex = Assert.Throws<HandoffConfigurationException>(() => new FileMachineBindingsStore(_tempRoot));
        Assert.Contains("machine-bindings.json", ex.FilePath);
    }

    [Fact]
    public async Task Events_FireOutsideStoreLock_AndDiskStampDetectsExternalLengthChange()
    {
        var store = new FileMachineBindingsStore(_tempRoot);
        var uid = Guid.NewGuid();
        Task<MachineBindingsDocument>? loadFromCallback = null;
        Task<MachineRoutingTargetOverride>? overrideFromCallback = null;

        store.BindingsChanged += _ =>
        {
            loadFromCallback ??= Task.Run(() => store.Load());
        };
        store.RoutingOverrideChanged += _ =>
        {
            overrideFromCallback ??= Task.Run(() => store.CurrentOverride);
        };

        store.SetDefaultRepositoryRoot(@"C:\repos");
        store.UpsertWorkspaceBinding(uid, new WorkspaceMachineBinding { RepositoryPath = @"C:\repos\a" });
        store.SetRoutingTargetOverride(MachineRoutingTargetOverride.ForceRemote);
        store.RemoveWorkspaceBinding(uid);

        Assert.NotNull(loadFromCallback);
        Assert.NotNull(overrideFromCallback);
        var completedLoad = await Task.WhenAny(loadFromCallback!, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(loadFromCallback, completedLoad);
        var completedOverride = await Task.WhenAny(overrideFromCallback!, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(overrideFromCallback, completedOverride);
        Assert.Equal(MachineRoutingTargetOverride.ForceRemote, await overrideFromCallback!);

        // Simulate external write on disk with preserved timestamp but different file length
        var originalWriteUtc = File.GetLastWriteTimeUtc(store.FilePath);
        var updatedJson = """
            {
              "schemaVersion": 1,
              "defaultRepositoryRoot": "C:\\external-root-with-different-length",
              "routingTargetOverride": "ForceAuto",
              "workspaces": {}
            }
            """;
        File.WriteAllText(store.FilePath, updatedJson);
        File.SetLastWriteTimeUtc(store.FilePath, originalWriteUtc);

        Assert.Equal(MachineRoutingTargetOverride.ForceAuto, store.CurrentOverride);
        Assert.Equal(@"C:\external-root-with-different-length", store.Load().DefaultRepositoryRoot);
    }
}
