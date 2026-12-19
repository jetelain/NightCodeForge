using Pmad.AI.Vision;

namespace NightCodeForge.Core.Domain;

/// <summary>
/// Named constants and canonical message/marker formatters for multimodal vision inspection,
/// context compaction budgeting, sliding-window image eviction, and UI capability badges.
/// Shared vision primitives delegate to <see cref="VisionDefaults"/> and <see cref="VisionTokenEstimator"/>.
/// </summary>
public static class VisionConstants
{
    public const long MaxVisionImageBytes = VisionDefaults.MaxVisionImageBytes;
    public const int MaxVisionImageDimensionPx = VisionDefaults.MaxVisionImageDimensionPx;
    public const int MaxImagesInActiveWindow = VisionDefaults.MaxImagesInActiveWindow;

    public const int MaxSourceImageDimensionPx = VisionDefaults.MaxSourceImageDimensionPx;
    public const long MaxSourceImagePixels = VisionDefaults.MaxSourceImagePixels;
    public const int ThumbnailMaxDimensionPx = VisionDefaults.ThumbnailMaxDimensionPx;
    public const long MaxClipboardSignalRMessageBytes = 16L * 1024 * 1024;

    public const int VisionTileSizePx = VisionDefaults.VisionTileSizePx;
    public const int VisionBaseTokens = VisionDefaults.VisionBaseTokens;
    public const int VisionTokensPerTile = VisionDefaults.VisionTokensPerTile;
    public const int DefaultFallbackImageTokens = VisionDefaults.DefaultFallbackImageTokens;

    public const int DefaultJpegEncodeQuality = VisionDefaults.DefaultJpegEncodeQuality;
    public const int DefaultThumbnailJpegEncodeQuality = VisionDefaults.DefaultThumbnailJpegEncodeQuality;
    public const int Sha256PrefixLength = VisionDefaults.Sha256PrefixLength;

    public const string VisionBadgeLabel = "👁️ Vision";
    public const string ImageMediaTypePrefix = VisionDefaults.ImageMediaTypePrefix;
    public const string TopLevelImageMediaType = VisionDefaults.TopLevelImageMediaType;
    public const string InLoopVisualInspectionLabel = "In-Loop Visual Inspection";

    // AdditionalProperties keys attached to DataContent and injected visual ChatMessage instances
    public const string PropSourcePath = VisionDefaults.PropSourcePath;
    public const string PropSha256 = VisionDefaults.PropSha256;
    public const string PropWidthPx = VisionDefaults.PropWidthPx;
    public const string PropHeightPx = VisionDefaults.PropHeightPx;
    public const string PropCallId = VisionDefaults.PropCallId;
    public const string PropIsInjectedVisual = VisionDefaults.PropIsInjectedVisual;
    public const string PropInjectedCallIds = VisionDefaults.PropInjectedCallIds;

    public const string LoadedImageToolResultPrefix = VisionDefaults.DefaultLoadedImageToolResultPrefix;
    public const string EvictedImageMarkerPrefix = VisionDefaults.EvictedImageMarkerPrefix;
    public const string DefaultImageOnlyPrompt = "Please inspect the attached image(s).";
    public const string VisionNotSupportedEnvironmentHint =
        "- Visual Inspection: Vision is NOT supported by the active model. Do not call 'read' on image files.";

    public static MultimodalToolInjectionOptions CreateMultimodalToolInjectionOptions() => new()
    {
        MaxImagesInActiveWindow = MaxImagesInActiveWindow,
        EvictedImageMarkerFormatter = FormatEvictedImageMarker
    };

    public static string FormatEvictedImageMarker(string sourcePath) =>
        VisionDefaults.FormatEvictedImageMarker(sourcePath, $"re-invoke read(\"{sourcePath}\") if needed");

    public static string FormatVisionDisabledOmittedImageMarker(string sourcePath) =>
        VisionDefaults.FormatVisionDisabledOmittedImageMarker(sourcePath);

    public static string FormatMissingImageMarker(string sourcePath) =>
        VisionDefaults.FormatMissingImageMarker(sourcePath);

    public static string FormatVisualHeader(string sourcePath, string? callId, int widthPx, int heightPx) =>
        VisionDefaults.FormatVisualHeader(sourcePath, callId, widthPx, heightPx);

    public static string FormatReadImageToolResult(string sourcePath, int widthPx, int heightPx, string mediaType, int estimatedTokens) =>
        VisionDefaults.FormatLoadedImageToolResult(sourcePath, widthPx, heightPx, mediaType, estimatedTokens);

    public static string FormatTranscriptImageSummary(string mediaType, int? widthPx, int? heightPx, int byteCount, string? sha256) =>
        VisionDefaults.FormatTranscriptImageSummary(mediaType, widthPx, heightPx, byteCount, sha256);

    public static string FormatCompactionImagePlaceholder(string sourcePath, int? widthPx, int? heightPx, string mediaType) =>
        VisionDefaults.FormatCompactionImagePlaceholder(sourcePath, widthPx, heightPx, mediaType);

    public static string FormatSha256Prefix(string? sha256) =>
        VisionDefaults.FormatSha256Prefix(sha256);

    public static int EstimateVisionTokens(int widthPx, int heightPx) =>
        VisionTokenEstimator.EstimateTokens(widthPx, heightPx);
}
