namespace NightCodeForge.Web.Services;

/// <summary>
/// Viewport client dimensions returned by the browser measurement JS helper.
/// </summary>
public sealed record DagViewportSize(double Width, double Height);

/// <summary>
/// Pure zoom-scale helper shared by the Visual DAG toolbar controls and one-click Fit action.
/// </summary>
public static class DagFitZoomCalculator
{
    public const float MinZoom = 0.2f;
    public const float MaxZoom = 2.0f;
    public const float DefaultZoom = 1.0f;
    public const float ZoomStep = 0.15f;
    public const double ViewportPaddingPx = 32.0;

    public static float ClampZoom(float zoom)
    {
        if (float.IsNaN(zoom) || float.IsInfinity(zoom))
        {
            return DefaultZoom;
        }

        return Math.Clamp((float)Math.Round(zoom, 2), MinZoom, MaxZoom);
    }

    public static float ZoomIn(float currentZoom) =>
        ClampZoom(currentZoom + ZoomStep);

    public static float ZoomOut(float currentZoom) =>
        ClampZoom(currentZoom - ZoomStep);

    /// <summary>
    /// Computes a clamped zoom scale that fits the full graph bounds inside the visible viewport.
    /// Gracefully returns <see cref="DefaultZoom"/> for zero, negative, or non-finite inputs.
    /// </summary>
    public static float CalculateFitZoom(
        double graphWidth,
        double graphHeight,
        double viewportWidth,
        double viewportHeight)
    {
        if (!IsPositiveFinite(graphWidth) ||
            !IsPositiveFinite(graphHeight) ||
            !IsPositiveFinite(viewportWidth) ||
            !IsPositiveFinite(viewportHeight))
        {
            return DefaultZoom;
        }

        var availableWidth = viewportWidth > ViewportPaddingPx ? viewportWidth - ViewportPaddingPx : viewportWidth;
        var availableHeight = viewportHeight > ViewportPaddingPx ? viewportHeight - ViewportPaddingPx : viewportHeight;

        var scaleX = availableWidth / graphWidth;
        var scaleY = availableHeight / graphHeight;
        var rawScale = Math.Min(scaleX, scaleY);

        return ClampZoom((float)rawScale);
    }

    private static bool IsPositiveFinite(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value > 0;
}
