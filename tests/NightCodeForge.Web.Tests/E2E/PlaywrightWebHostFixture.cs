using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using NightCodeForge.Infrastructure.Data;
using Pmad.LocalApi.Security;
using Xunit;

namespace NightCodeForge.Web.Tests.E2E;

[CollectionDefinition("PlaywrightUiE2E", DisableParallelization = true)]
public class PlaywrightUiE2ECollection : ICollectionFixture<PlaywrightWebHostFixture>
{
}

[CollectionDefinition("E2E_EnvironmentSeed", DisableParallelization = true)]
public class E2EEnvironmentSeedCollection
{
}

/// <summary>
/// Reusable, LLM-free Playwright Web Host Fixture.
/// Boots NightCodeForge.Web against an isolated temporary SQLite database and synthetic environment,
/// exposes fast direct database seeding helpers, and manages isolated browser contexts and temp directories.
/// </summary>
public class PlaywrightWebHostFixture : IAsyncLifetime
{
    private const string DefaultWorkspaceSeed = "1001000";
    private const int StartingPort = 5274;
    private const int PortSearchRange = 100;
    private const int ServerStartupTimeoutSeconds = 45;

    private readonly string _tempDbPath = Path.Combine(Path.GetTempPath(), $"nightcodeforge_uie2e_{Guid.NewGuid():N}.db");
    private readonly string _tempHangfireDbPath = Path.Combine(Path.GetTempPath(), $"nightcodeforge_uie2e_hangfire_{Guid.NewGuid():N}.db");
    private readonly string _tempContentRoot = Path.Combine(Path.GetTempPath(), $"ncf-e2e-content-{Guid.NewGuid():N}");
    private readonly ConcurrentBag<string> _tempDirectories = new();

    private Process? _webServerProcess;
    private TextWriter? _serverLogWriter;
    private IPlaywright _playwright = default!;
    private IBrowser _browser = default!;

    public string BaseUrl { get; private set; } = string.Empty;
    public string TempDbPath => _tempDbPath;
    public string ContentRootPath => _tempContentRoot;

    /// <summary>
    /// Reads the running test host's <c>config/default-key.dat</c> and mints a single-use pairing OTP
    /// via <c>POST /api/companion/auth/otp</c>, returning the <c>/auth/otp?otp=...</c> exchange path.
    /// </summary>
    public Task<string> MintPairingExchangePathAsync(
        string returnUrl = "/",
        string[]? allowedNetworks = null,
        Dictionary<string, string>? extraHeaders = null) =>
        MintPairingExchangePathAsync(BaseUrl, _tempContentRoot, returnUrl, allowedNetworks, extraHeaders);

    /// <summary>
    /// Authenticates a Playwright browser context via the single-use OTP exchange endpoint.
    /// </summary>
    public Task AuthenticateContextAsync(
        IBrowserContext context,
        string returnUrl = "/",
        string[]? allowedNetworks = null) =>
        AuthenticateContextAsync(context, BaseUrl, _tempContentRoot, returnUrl, allowedNetworks);

    internal static async Task<string> MintPairingExchangePathAsync(
        string baseUrl,
        string contentRootPath,
        string returnUrl = "/",
        string[]? allowedNetworks = null,
        Dictionary<string, string>? extraHeaders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);

        var reader = DefaultKeyReader.CreateForApp(
            appDirectoryName: "NightCodeForge",
            unixDotDirectoryName: "nightcodeforge",
            homeEnvironmentVariable: "NIGHTCODEFORGE_HOME",
            configDirectory: contentRootPath);

        var defaultKey = reader.ReadDefaultKey()
            ?? throw new InvalidOperationException($"Could not read default-key.dat under '{contentRootPath}'.");

        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/companion/auth/otp")
        {
            Content = JsonContent.Create(new
            {
                returnUrl,
                allowedNetworks = allowedNetworks ?? new[] { "local", "tailscale" },
                keyNamePrefix = "e2e-ui"
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", defaultKey);
        if (extraHeaders is not null)
        {
            foreach (var (key, value) in extraHeaders)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("exchangePath").GetString()
            ?? throw new InvalidOperationException("OTP response did not include exchangePath.");
    }

    internal static async Task AuthenticateContextAsync(
        IBrowserContext context,
        string baseUrl,
        string contentRootPath,
        string returnUrl = "/",
        string[]? allowedNetworks = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var exchangePath = await MintPairingExchangePathAsync(baseUrl, contentRootPath, returnUrl, allowedNetworks);
        var page = await context.NewPageAsync();
        try
        {
            var response = await page.GotoAsync($"{baseUrl}{exchangePath}");
            Assert.NotNull(response);
            Assert.True(response!.Ok, $"OTP exchange failed with status {response.Status} at {page.Url}");
            Assert.False(
                page.Url.Contains("/login", StringComparison.OrdinalIgnoreCase),
                $"OTP exchange redirected back to login page: {page.Url}");
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    public async Task InitializeAsync()
    {
        BaseUrl = DetermineBaseUrl();

        // 1. Start isolated NightCodeForge.Web process on BaseUrl
        await StartWebServerAsync();

        // 2. Initialize Playwright and Chromium
        _playwright = await Playwright.CreateAsync();
        var isHeaded = Environment.GetEnvironmentVariable("HEADED") == "true" || Environment.GetEnvironmentVariable("DEBUG") == "true";

        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = !isHeaded,
            SlowMo = isHeaded ? 100 : null
        });
    }

    public string CreateTempWorkspaceDirectory(string prefix = "synthetic_ws")
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirectories.Add(path);
        return path;
    }

    public async Task<IBrowserContext> CreateContextAsync(
        ViewportSize? viewport = null,
        IEnumerable<KeyValuePair<string, string>>? extraHttpHeaders = null,
        bool authenticate = true)
    {
        var videoDir = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "videos");
        Directory.CreateDirectory(videoDir);

        var context = await _browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = viewport ?? new ViewportSize { Width = 1440, Height = 900 },
            RecordVideoDir = videoDir,
            ExtraHTTPHeaders = extraHttpHeaders
        });

        if (authenticate)
        {
            await AuthenticateContextAsync(context);
        }

        return context;
    }

    public async Task SeedDatabaseAsync(Func<AppDbContext, Task> seedAction)
    {
        ArgumentNullException.ThrowIfNull(seedAction);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_tempDbPath};Pooling=False;Default Timeout=30;")
            .Options;

        await using var context = new AppDbContext(options);
        await seedAction(context);
        await context.SaveChangesAsync();
    }

    public async Task<T> QueryDatabaseAsync<T>(Func<AppDbContext, Task<T>> queryAction)
    {
        ArgumentNullException.ThrowIfNull(queryAction);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_tempDbPath};Pooling=False;Default Timeout=30;")
            .Options;

        await using var context = new AppDbContext(options);
        return await queryAction(context);
    }

    public static async Task ClickUntilVisibleAsync(ILocator button, ILocator target, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (await target.CountAsync() > 0 && await target.First.IsVisibleAsync())
            {
                return;
            }

            try
            {
                if (await button.CountAsync() > 0 && await button.First.IsVisibleAsync())
                {
                    await button.First.ClickAsync();
                }
            }
            catch (PlaywrightException)
            {
                // Transient Blazor circuit re-render while clicking
            }

            await Task.Delay(500);
        }

        await target.First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 5000 });
    }

    public static async Task<T?> WaitForConditionAsync<T>(Func<Task<T?>> condition, TimeSpan timeout) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var result = await condition();
            if (result != null)
            {
                return result;
            }
            await Task.Delay(300);
        }
        return await condition();
    }

    public async Task DisposeAsync()
    {
        if (_browser != null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch (Exception)
            {
                // Best-effort browser shutdown during fixture disposal
            }
        }

        _playwright?.Dispose();

        if (_webServerProcess != null)
        {
            try
            {
                if (!_webServerProcess.HasExited)
                {
                    _webServerProcess.Kill(entireProcessTree: true);
                    await _webServerProcess.WaitForExitAsync();
                }
            }
            catch (Exception)
            {
                // Best-effort process termination during fixture disposal
            }
            finally
            {
                _webServerProcess.Dispose();
            }
        }

        if (_serverLogWriter != null)
        {
            try
            {
                await _serverLogWriter.FlushAsync();
                await _serverLogWriter.DisposeAsync();
            }
            catch (Exception)
            {
                // Best-effort log stream flush on teardown
            }
        }

        TryCleanupTempFiles();
    }

    private void TryCleanupTempFiles()
    {
        SqliteConnection.ClearAllPools();

        try
        {
            var prefix = Path.GetFileNameWithoutExtension(_tempDbPath);
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), $"{prefix}*"))
            {
                TryDeleteFileWithRetry(f);
            }

            var hgPrefix = Path.GetFileNameWithoutExtension(_tempHangfireDbPath);
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), $"{hgPrefix}*"))
            {
                TryDeleteFileWithRetry(f);
            }

            foreach (var dir in _tempDirectories.Append(_tempContentRoot))
            {
                if (Directory.Exists(dir))
                {
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            Directory.Delete(dir, recursive: true);
                            break;
                        }
                        catch (IOException) when (attempt < 4)
                        {
                            Thread.Sleep(100);
                        }
                        catch (Exception)
                        {
                            // Best-effort temporary workspace directory cleanup
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // Best-effort temp file enumeration cleanup
        }
    }

    private static void TryDeleteFileWithRetry(string filePath)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
            catch (Exception)
            {
                // Ignore if locked by OS handle release delay
                return;
            }
        }
    }

    private async Task StartWebServerAsync()
    {
        var repoRoot = FindRepoRoot();
        var webProjDir = Path.Combine(repoRoot, "src", "NightCodeForge.Web");
        var webDllPath = typeof(NightCodeForge.Web.Components.App).Assembly.Location;
        if (!File.Exists(webDllPath))
        {
            throw new FileNotFoundException($"Could not locate compiled NightCodeForge.Web.dll at {webDllPath}");
        }

        Directory.CreateDirectory(_tempContentRoot);
        CopyAppSettingsToContentRoot(webProjDir, _tempContentRoot);
        var webRootPath = Path.Combine(webProjDir, "wwwroot");

        var psi = new ProcessStartInfo("dotnet", $"\"{webDllPath}\" --urls {BaseUrl} --contentRoot \"{_tempContentRoot}\" --webroot \"{webRootPath}\"")
        {
            WorkingDirectory = _tempContentRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment[AppDbContext.WorkspaceIdSeedEnvironmentVariable] = DefaultWorkspaceSeed;
        psi.Environment["ConnectionStrings__DefaultConnection"] = $"Data Source={_tempDbPath};";
        psi.Environment["ConnectionStrings__HangfireConnection"] = $"Data Source={_tempHangfireDbPath};";
        E2ELlmConfiguration.ApplyTo(psi);

        var logDir = Path.Combine(repoRoot, "artifacts");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, "uie2e_webserver.log");
        var rawWriter = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        _serverLogWriter = TextWriter.Synchronized(rawWriter);

        _webServerProcess = new Process { StartInfo = psi };
        _webServerProcess.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                try { _serverLogWriter?.WriteLine($"[STDOUT] {e.Data}"); } catch (ObjectDisposedException) { }
            }
        };
        _webServerProcess.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                try { _serverLogWriter?.WriteLine($"[STDERR] {e.Data}"); } catch (ObjectDisposedException) { }
            }
        };

        if (!_webServerProcess.Start())
        {
            throw new InvalidOperationException("Failed to launch NightCodeForge.Web process for UI E2E tests.");
        }

        _webServerProcess.BeginOutputReadLine();
        _webServerProcess.BeginErrorReadLine();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(ServerStartupTimeoutSeconds))
        {
            await Task.Delay(300);
            try
            {
                var check = await http.GetAsync($"{BaseUrl}/api/handoff/health");
                if (check.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception)
            {
                if (_webServerProcess.HasExited)
                {
                    throw new InvalidOperationException($"NightCodeForge.Web exited prematurely with code {_webServerProcess.ExitCode}. Check {logPath}");
                }
            }
        }

        throw new TimeoutException($"Timed out waiting for NightCodeForge.Web at {BaseUrl} to start.");
    }

    private static string DetermineBaseUrl()
    {
        var envUrl = Environment.GetEnvironmentVariable("NCF_UIE2E_BASE_URL");
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            return envUrl.TrimEnd('/');
        }

        var port = GetAvailablePort(StartingPort);
        return $"http://127.0.0.1:{port}";
    }

    private static int GetAvailablePort(int startingPort)
    {
        for (var port = startingPort; port < startingPort + PortSearchRange; port++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch (SocketException)
            {
                // Port occupied, try next
            }
        }

        using var fallback = new TcpListener(IPAddress.Loopback, 0);
        fallback.Start();
        var dynamicPort = ((IPEndPoint)fallback.LocalEndpoint).Port;
        fallback.Stop();
        return dynamicPort;
    }

    internal static void CopyAppSettingsToContentRoot(string webProjDir, string contentRoot)
    {
        foreach (var appSettingsFile in new[] { "appsettings.json", "appsettings.Development.json" })
        {
            var sourceSettingsPath = Path.Combine(webProjDir, appSettingsFile);
            if (File.Exists(sourceSettingsPath))
            {
                File.Copy(sourceSettingsPath, Path.Combine(contentRoot, appSettingsFile), overwrite: true);
            }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NightCodeForge.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "NightCodeForge.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        return AppContext.BaseDirectory;
    }
}
