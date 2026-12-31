using System.Net;
using System.Text.Json;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneMemoryEndpointsTests
{
    [Fact]
    public async Task ListMemory_ReturnsDisambiguatedSharedAndLocalWithPinnedBudget()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 1, Name = "ws", RepositoryPath = ctx.TempRoot });
        ctx.MemoryService.Setup(m => m.ListAsync(1, AgentMemoryScope.SharedRepository, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MemoryFileEntry(AgentMemoryScope.SharedRepository, "AGENTS.md", 120, 10, DateTime.UtcNow, "Rules")]);
        ctx.MemoryService.Setup(m => m.ListAsync(1, AgentMemoryScope.LocalWorkspace, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MemoryFileEntry(AgentMemoryScope.LocalWorkspace, "MEMORY.md", 10_000, 130, DateTime.UtcNow, "Pinned")]);

        var readKey = await ctx.MintKeyAsync("read-key", ControlPlaneScopes.ApiRead);
        using var client = ctx.CreateAuthorizedClient(readKey);

        var resp = await client.GetAsync("/api/v1/workspaces/1/memory");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("shared").GetArrayLength());
        Assert.Equal(1, doc.RootElement.GetProperty("local").GetArrayLength());
        Assert.True(doc.RootElement.GetProperty("pinnedBudget").GetProperty("isNearBudget").GetBoolean());
    }

    [Fact]
    public async Task ReadSharedMemory_Returns400OnTraversal()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        ctx.MemoryService.Setup(m => m.ReadAsync(1, AgentMemoryScope.SharedRepository, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MemoryValidationException("not a committed memory file"));

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var resp = await client.GetAsync("/api/v1/workspaces/1/memory/shared/%2e%2e%2fsecret.md");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(resp, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.MemoryValidationError);
    }

    [Fact]
    public async Task PutAndDeleteLocalMemory_RequireTasksPolicy_AndEnforceStandby()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        ctx.MemoryService.Setup(m => m.SaveLocalAsync(1, "notes.md", "# Hello", It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentMemoryChangeKind.Created);
        ctx.MemoryService.Setup(m => m.DeleteLocalAsync(1, "notes.md", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Read-only key rejected with 403
        var readKey = await ctx.MintKeyAsync("read-key", ControlPlaneScopes.ApiRead);
        using var readClient = ctx.CreateAuthorizedClient(readKey);
        var forbiddenPut = await readClient.PutAsync("/api/v1/workspaces/1/memory/local/notes.md", ControlPlaneStep1268CTestHost.JsonBody("""{"content":"# Hello"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenPut.StatusCode);

        // Tasks key allowed
        var tasksKey = await ctx.MintKeyAsync("tasks-key", ControlPlaneScopes.ApiTasks);
        using var tasksClient = ctx.CreateAuthorizedClient(tasksKey);
        var okPut = await tasksClient.PutAsync("/api/v1/workspaces/1/memory/local/notes.md", ControlPlaneStep1268CTestHost.JsonBody("""{"content":"# Hello"}"""));
        Assert.Equal(HttpStatusCode.OK, okPut.StatusCode);
        var okDel = await tasksClient.DeleteAsync("/api/v1/workspaces/1/memory/local/notes.md");
        Assert.Equal(HttpStatusCode.OK, okDel.StatusCode);

        // Standby rejects PUT and DELETE with 409
        await using var standbyCtx = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        using var standbyClient = standbyCtx.CreateAuthorizedClient(standbyCtx.GetDefaultKey());
        var standbyPut = await standbyClient.PutAsync("/api/v1/workspaces/1/memory/local/notes.md", ControlPlaneStep1268CTestHost.JsonBody("""{"content":"# Hello"}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(standbyPut, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);
        var standbyDel = await standbyClient.DeleteAsync("/api/v1/workspaces/1/memory/local/notes.md");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(standbyDel, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);
    }

    [Fact]
    public async Task PutLocalMemory_Returns400OnFlatFilenameOrByteCapViolation()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        ctx.MemoryService.Setup(m => m.SaveLocalAsync(1, "bad.txt", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MemoryValidationException("Memory files must be markdown (.md)."));

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var resp = await client.PutAsync("/api/v1/workspaces/1/memory/local/bad.txt", ControlPlaneStep1268CTestHost.JsonBody("""{"content":"hi"}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(resp, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.MemoryValidationError);
    }
}
