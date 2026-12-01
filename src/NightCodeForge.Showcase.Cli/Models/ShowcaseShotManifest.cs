using System.Text.Json;
using System.Text.Json.Serialization;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli.Models;

/// <summary>
/// Declarative Playwright capture manifest (<c>showcase-shots.json</c>).
/// </summary>
public sealed record ShowcaseShotManifest
{
    public IReadOnlyDictionary<string, ShowcaseViewportProfile>? Viewports { get; init; }
    public bool ReducedMotion { get; init; } = true;
    public bool HideCarets { get; init; } = true;
    public int DefaultStabilizeMs { get; init; } = ShowcaseCliConstants.DefaultStabilizeMs;
    public IReadOnlyList<ShowcaseShotDefinition> Shots { get; init; } = [];
}

public sealed record ShowcaseViewportProfile(
    int Width,
    int Height,
    double DeviceScaleFactor = 2.0,
    bool IsMobile = false,
    bool HasTouch = false);

public sealed record ShowcaseShotDefinition
{
    public string Id { get; init; } = string.Empty;
    public string? Output { get; init; }
    public string Route { get; init; } = "/";
    public IReadOnlyList<ShowcaseViewportSpec> Viewports { get; init; } = [new ShowcaseViewportSpec("desktop", null)];
    public IReadOnlyList<ShowcaseShotAction>? Actions { get; init; }
    public ShowcaseCaptureSpec Capture { get; init; } = new();
}

[JsonConverter(typeof(ShowcaseViewportSpecJsonConverter))]
public sealed record ShowcaseViewportSpec(
    string? ProfileName,
    ShowcaseViewportInline? Inline)
{
    public string Name => !string.IsNullOrWhiteSpace(Inline?.Name)
        ? Inline.Name
        : (!string.IsNullOrWhiteSpace(ProfileName) ? ProfileName : "custom");
}

public sealed record ShowcaseViewportInline(
    string? Name,
    int Width,
    int Height,
    double DeviceScaleFactor = 2.0,
    bool IsMobile = false,
    bool HasTouch = false);

public enum ShowcaseShotActionType
{
    Click,
    WaitForSelector,
    SelectOption,
    ScrollIntoView,
    WaitMs
}

public sealed record ShowcaseShotAction
{
    public ShowcaseShotActionType Type { get; init; }
    public string? Selector { get; init; }
    public string? WaitUntilVisibleSelector { get; init; }
    public string? Value { get; init; }
    public int? TimeoutMs { get; init; }
}

public enum ShowcaseCaptureMode
{
    Viewport,
    FullPage,
    Selector
}

public sealed record ShowcaseCaptureSpec
{
    public ShowcaseCaptureMode Mode { get; init; } = ShowcaseCaptureMode.Viewport;
    public string? Selector { get; init; }
    public int PaddingPx { get; init; }
    public string? WaitForSelector { get; init; }
    public int? StabilizeMs { get; init; }
    public int? Quality { get; init; }
}

/// <summary>
/// Capture report JSON written alongside exported screenshot assets (<c>capture-report.json</c>).
/// </summary>
public sealed record ShowcaseCaptureReport(
    DateTime CapturedAtUtc,
    string BundleDirectory,
    string OutputDirectory,
    string BaseUrl,
    IReadOnlyList<ShowcaseCapturedShotEntry> Shots);

public sealed record ShowcaseCapturedShotEntry(
    string ShotId,
    string Viewport,
    string Route,
    string OutputPath,
    string Format,
    int PixelWidth,
    int PixelHeight,
    long FileSizeBytes,
    DateTime CapturedAtUtc);

/// <summary>
/// Deserializes viewport specifications from either a named profile string (e.g. <c>"desktop"</c>)
/// or an inline object (<c>{ "name": "wide", "width": 1600, "height": 900, "deviceScaleFactor": 2 }</c>).
/// </summary>
public sealed class ShowcaseViewportSpecJsonConverter : JsonConverter<ShowcaseViewportSpec>
{
    public override ShowcaseViewportSpec Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var profile = reader.GetString();
            if (string.IsNullOrWhiteSpace(profile))
            {
                throw new JsonException("Viewport profile name cannot be empty.");
            }
            return new ShowcaseViewportSpec(profile.Trim(), null);
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var inline = JsonSerializer.Deserialize<ShowcaseViewportInline>(ref reader, options)
                ?? throw new JsonException("Inline viewport object cannot be null.");
            if (inline.Width <= 0 || inline.Height <= 0)
            {
                throw new JsonException("Inline viewport width and height must be positive integers.");
            }
            if (inline.DeviceScaleFactor <= 0)
            {
                throw new JsonException("Inline viewport deviceScaleFactor must be greater than zero.");
            }
            return new ShowcaseViewportSpec(null, inline);
        }

        throw new JsonException($"Unexpected JSON token {reader.TokenType} for viewport specification.");
    }

    public override void Write(Utf8JsonWriter writer, ShowcaseViewportSpec value, JsonSerializerOptions options)
    {
        if (value.Inline != null)
        {
            JsonSerializer.Serialize(writer, value.Inline, options);
        }
        else
        {
            writer.WriteStringValue(value.ProfileName);
        }
    }
}

public static class ShowcaseShotManifestLoader
{
    public static readonly JsonSerializerOptions SerializerOptions = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static ShowcaseShotManifest Load(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new ShowcaseCliException($"Showcase shot manifest file was not found: '{fullPath}'.");
        }

        try
        {
            var json = File.ReadAllText(fullPath);
            var manifest = JsonSerializer.Deserialize<ShowcaseShotManifest>(json, SerializerOptions)
                ?? throw new ShowcaseCliException($"Showcase shot manifest '{fullPath}' deserialized to null.");
            ValidateManifest(manifest, fullPath);
            return manifest;
        }
        catch (JsonException ex)
        {
            throw new ShowcaseCliException($"Malformed showcase shot manifest JSON in '{fullPath}': {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ShowcaseCliException($"Failed to read showcase shot manifest '{fullPath}': {ex.Message}", ex);
        }
    }

    public static void ValidateManifest(ShowcaseShotManifest manifest, string? sourceLabel = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var context = string.IsNullOrWhiteSpace(sourceLabel) ? "shot manifest" : $"shot manifest '{sourceLabel}'";

        if (manifest.DefaultStabilizeMs < 0)
        {
            throw new ShowcaseCliException($"Invalid {context}: 'defaultStabilizeMs' must be non-negative.");
        }

        if (manifest.Viewports != null)
        {
            foreach (var (name, profile) in manifest.Viewports)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new ShowcaseCliException($"Invalid {context}: viewport profile name cannot be empty.");
                }
                if (profile == null || profile.Width <= 0 || profile.Height <= 0 || profile.DeviceScaleFactor <= 0)
                {
                    throw new ShowcaseCliException(
                        $"Invalid viewport profile '{name}' in {context}: width, height, and deviceScaleFactor must be positive.");
                }
            }
        }

        if (manifest.Shots == null || manifest.Shots.Count == 0)
        {
            throw new ShowcaseCliException($"Showcase {context} contains zero shots.");
        }

        foreach (var shot in manifest.Shots)
        {
            if (shot == null || string.IsNullOrWhiteSpace(shot.Id))
            {
                throw new ShowcaseCliException($"Shot definition in {context} is missing a non-empty 'id'.");
            }

            if (string.IsNullOrWhiteSpace(shot.Route) ||
                !shot.Route.StartsWith('/') ||
                shot.Route.StartsWith("//", StringComparison.Ordinal))
            {
                throw new ShowcaseCliException(
                    $"Shot '{shot.Id}' in {context} has invalid relative route '{shot.Route}'; route must start with a single '/'.");
            }

            if (shot.Viewports == null)
            {
                throw new ShowcaseCliException($"Shot '{shot.Id}' in {context} has null 'viewports'.");
            }

            foreach (var vp in shot.Viewports)
            {
                if (vp == null)
                {
                    throw new ShowcaseCliException($"Shot '{shot.Id}' in {context} contains a null viewport entry.");
                }
                if (vp.Inline != null && (vp.Inline.Width <= 0 || vp.Inline.Height <= 0 || vp.Inline.DeviceScaleFactor <= 0))
                {
                    throw new ShowcaseCliException(
                        $"Shot '{shot.Id}' inline viewport '{vp.Name}' in {context} must have positive width, height, and deviceScaleFactor.");
                }
            }

            if (shot.Capture == null)
            {
                throw new ShowcaseCliException($"Shot '{shot.Id}' in {context} has null 'capture' specification.");
            }

            if (shot.Capture.PaddingPx < 0)
            {
                throw new ShowcaseCliException($"Shot '{shot.Id}' in {context} has negative 'capture.paddingPx'.");
            }

            if (shot.Capture.StabilizeMs is < 0)
            {
                throw new ShowcaseCliException($"Shot '{shot.Id}' in {context} has negative 'capture.stabilizeMs'.");
            }

            if (shot.Capture.Quality is < 1 or > 100)
            {
                throw new ShowcaseCliException($"Shot '{shot.Id}' in {context} has invalid 'capture.quality' (expected 1..100).");
            }

            if (shot.Actions != null)
            {
                foreach (var action in shot.Actions)
                {
                    if (action == null)
                    {
                        throw new ShowcaseCliException($"Shot '{shot.Id}' in {context} contains a null action.");
                    }
                    if (action.TimeoutMs is <= 0)
                    {
                        throw new ShowcaseCliException($"Shot '{shot.Id}' action '{action.Type}' in {context} must have positive 'timeoutMs'.");
                    }
                }
            }
        }
    }
}
