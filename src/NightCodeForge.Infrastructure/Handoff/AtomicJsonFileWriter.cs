using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Writes JSON-serialized state documents atomically via a unique sibling temp file and overwrite move.
/// </summary>
internal static class AtomicJsonFileWriter
{
    internal static void WriteAtomically<T>(
        string filePath,
        T payload,
        JsonSerializerOptions jsonOptions,
        Encoding encoding,
        ILogger logger,
        string fileKindLabel)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(payload, jsonOptions);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, encoding);
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException ex)
                {
                    logger.LogDebug(ex, "Failed to remove temporary {FileKindLabel} file '{TempPath}'.", fileKindLabel, tempPath);
                }
            }
        }
    }
}
