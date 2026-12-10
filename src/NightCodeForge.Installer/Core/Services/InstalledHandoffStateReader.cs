namespace NightCodeForge.Installer.Core.Services;

using System.Text.Json;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Serialization;

public sealed record InstalledHandoffStateSummary(
    bool IsStandby,
    string State,
    string? TargetPeerLabel,
    DateTimeOffset? HandedOffAtUtc);

/// <summary>
/// Reads <c>config/handoff-state.json</c> via AOT-safe source-generated JSON deserialization,
/// failing open to <c>Active</c> when absent or unreadable.
/// </summary>
public static class InstalledHandoffStateReader
{
    public static InstalledHandoffStateSummary Read(string? installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return CreateDefaultActive();
        }

        try
        {
            var path = Path.Combine(
                installDirectory.Trim(),
                InstallerConstants.ConfigDirectoryName,
                InstallerConstants.HandoffStateFileName);

            if (!File.Exists(path))
            {
                return CreateDefaultActive();
            }

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return CreateDefaultActive();
            }

            var dto = JsonSerializer.Deserialize(json, InstallerJsonContext.Default.HandoffStateDto);
            if (dto is null)
            {
                return CreateDefaultActive();
            }

            var isStandby = string.Equals(dto.State?.Trim(), InstallerConstants.HandoffStateStandby, StringComparison.OrdinalIgnoreCase);
            if (!isStandby)
            {
                return CreateDefaultActive();
            }

            return new InstalledHandoffStateSummary(
                IsStandby: true,
                State: InstallerConstants.HandoffStateStandby,
                TargetPeerLabel: string.IsNullOrWhiteSpace(dto.TargetPeerLabel) ? null : dto.TargetPeerLabel.Trim(),
                HandedOffAtUtc: dto.HandedOffAtUtc);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Justification: Fail-open read-only installer UI status must never crash if handoff-state.json is corrupt, transient, or path is invalid.
            _ = ex;
            return CreateDefaultActive();
        }
    }

    private static InstalledHandoffStateSummary CreateDefaultActive() =>
        new(false, InstallerConstants.HandoffStateActive, null, null);
}
