namespace NightCodeForge.Core.Domain;

/// <summary>
/// Central compile-time model and authentication defaults.
/// </summary>
public static class KnownDefaultModels
{
    /// <summary>
    /// Fallback dummy API key used for unauthenticated local endpoints (LM Studio, local vLLM)
    /// to satisfy SDK ApiKeyCredential validation without throwing ArgumentException.
    /// </summary>
    public const string LocalAuthBypassKey = "local-auth-bypass";
}
