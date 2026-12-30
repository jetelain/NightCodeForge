using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

/// <summary>
/// Helper to construct OrchestratorHubClientConnection for tests using test doubles.
/// </summary>
public static class TestHubConnectionHelper
{
    public static OrchestratorHubClientConnection Create(
        NavigationManager? nav = null,
        ILogger<OrchestratorHubClientConnection>? logger = null,
        WorkerStateService? workerStateService = null,
        IServer? server = null,
        IApiKeyStore? apiKeyStore = null,
        IShowcaseOverlayProvider? showcaseOverlayProvider = null,
        bool autoStartNoOp = true)
    {
        nav ??= new TestNavigationManager();
        logger ??= Mock.Of<ILogger<OrchestratorHubClientConnection>>();
        workerStateService ??= WorkerStateTestHelper.Create(Mock.Of<IOperationsTelemetryService>());
        server ??= CreateStubServer();
        apiKeyStore ??= CreateStubApiKeyStore();
        showcaseOverlayProvider ??= Mock.Of<IShowcaseOverlayProvider>();

        if (autoStartNoOp)
        {
            return new TestOrchestratorHubClientConnection(nav, logger, workerStateService, server, apiKeyStore, showcaseOverlayProvider);
        }

        return new OrchestratorHubClientConnection(nav, logger, workerStateService, server, apiKeyStore, showcaseOverlayProvider);
    }

    public static IServer CreateStubServer(params string[] addresses)
    {
        var features = new FeatureCollection();
        var addressesFeature = new ServerAddressesFeature();
        foreach (var addr in addresses)
        {
            addressesFeature.Addresses.Add(addr);
        }
        features.Set<IServerAddressesFeature>(addressesFeature);

        var server = new Mock<IServer>();
        server.SetupGet(s => s.Features).Returns(features);
        return server.Object;
    }

    public static IApiKeyStore CreateStubApiKeyStore(string defaultKey = "test-default-key")
    {
        var store = new Mock<IApiKeyStore>();
        store.Setup(s => s.GetDefaultKey()).Returns(defaultKey);
        return store.Object;
    }

    private sealed class TestOrchestratorHubClientConnection : OrchestratorHubClientConnection
    {
        public TestOrchestratorHubClientConnection(
            NavigationManager nav,
            ILogger<OrchestratorHubClientConnection> logger,
            WorkerStateService workerState,
            IServer server,
            IApiKeyStore apiKeyStore,
            IShowcaseOverlayProvider showcaseOverlayProvider)
            : base(nav, logger, workerState, server, apiKeyStore, showcaseOverlayProvider)
        {
        }

        public override Task StartAsync() => Task.CompletedTask;
    }
}

public sealed class TestNavigationManager : NavigationManager
{
    public TestNavigationManager(string baseUri = "http://localhost/")
    {
        Initialize(baseUri, baseUri);
    }

    protected override void NavigateToCore(string uri, NavigationOptions options)
    {
        Uri = ToAbsoluteUri(uri).ToString();
        NotifyLocationChanged(options.HistoryEntryState != null);
    }
}
