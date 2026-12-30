using System.Text;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Agents.Context;

/// <summary>
/// Formats the lean, deterministic, secret-free <c>&lt;sandbox_context&gt;</c> prompt section describing
/// active read-only <c>/workspace/refs/&lt;alias&gt;</c> reference mounts and injected environment variable names.
/// </summary>
public static class SandboxContextPromptFormatter
{
    public const string OpenTag = "<sandbox_context>";
    public const string CloseTag = "</sandbox_context>";

    public static string Format(ResolvedSandboxCustomization resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);

        if (resolved.IsDisabledForScope ||
            (resolved.ReferenceMounts.Count == 0 && resolved.EnvironmentVariables.Count == 0))
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine(OpenTag);

        if (resolved.ReferenceMounts.Count > 0)
        {
            sb.AppendLine("Read-only reference mounts (inspect with existing read, rg, bash, and csnav tools; never attempt to modify):");
            foreach (var mount in resolved.ReferenceMounts.OrderBy(m => m.Alias, StringComparer.OrdinalIgnoreCase))
            {
                var sourceLabel = mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone
                    ? "sibling workspace clone"
                    : "host directory";
                sb.Append($"- `{mount.VirtualMountPath}` (read-only, {sourceLabel})");
                if (!string.IsNullOrWhiteSpace(mount.Description))
                {
                    sb.Append($": {SanitizeSingleLine(mount.Description)}");
                }
                sb.AppendLine();
            }
        }

        if (resolved.EnvironmentVariables.Count > 0)
        {
            if (resolved.ReferenceMounts.Count > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine("Configured environment variables (values omitted; reference by variable name in commands/builds):");
            foreach (var envVar in resolved.EnvironmentVariables.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                var kindLabel = envVar.IsSecret ? "secret" : "plain";
                sb.Append($"- `{envVar.Name}` ({kindLabel})");
                if (!string.IsNullOrWhiteSpace(envVar.Description))
                {
                    sb.Append($": {SanitizeSingleLine(envVar.Description)}");
                }
                sb.AppendLine();
            }
        }

        sb.Append(CloseTag);
        return sb.ToString();
    }

    private static string SanitizeSingleLine(string text) =>
        text.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace(CloseTag, "&lt;/sandbox_context&gt;", StringComparison.OrdinalIgnoreCase)
            .Replace(OpenTag, "&lt;sandbox_context&gt;", StringComparison.OrdinalIgnoreCase)
            .Trim();
}
