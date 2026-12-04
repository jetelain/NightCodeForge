using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NightCodeForge.Benchmark.Cli.Models;
using Parquet.Serialization;

namespace NightCodeForge.Benchmark.Cli.Datasets;

/// <summary>
/// Pure managed Parquet-to-JSONL converter powered by <c>Parquet.Net</c>, writing strict UTF-8 without BOM and LF line endings.
/// </summary>
public static class ParquetToJsonlConverter
{
    private const int ReadBufferSize = 65536;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> ConvertAsync(
        string parquetPath,
        string jsonlPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parquetPath))
        {
            throw new BenchmarkDatasetException("Parquet input path cannot be empty.", parquetPath);
        }

        if (string.IsNullOrWhiteSpace(jsonlPath))
        {
            throw new BenchmarkDatasetException("JSONL output path cannot be empty.", jsonlPath);
        }

        var fullParquetPath = Path.GetFullPath(parquetPath.Trim());
        if (!File.Exists(fullParquetPath))
        {
            throw new BenchmarkDatasetException($"Parquet input file '{fullParquetPath}' does not exist.", fullParquetPath);
        }

        var fullJsonlPath = Path.GetFullPath(jsonlPath.Trim());
        var outDir = Path.GetDirectoryName(fullJsonlPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(outDir);

        var tempPath = Path.Combine(outDir, $".{Path.GetFileName(fullJsonlPath)}.{Guid.NewGuid():N}.tmp");
        int rowCount = 0;

        try
        {
            await using var inStream = new FileStream(
                fullParquetPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: ReadBufferSize,
                useAsync: true);

            var deserialized = await ParquetSerializer
                .DeserializeUntypedAsync(inStream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            await using (var outStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(outStream, Utf8NoBom) { NewLine = "\n" })
            {
                foreach (var row in deserialized.Data)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalizedRow = new Dictionary<string, object?>(row.Count, StringComparer.Ordinal);
                    foreach (var kvp in row)
                    {
                        normalizedRow[kvp.Key] = NormalizeValue(kvp.Value);
                    }

                    var jsonLine = JsonSerializer.Serialize(normalizedRow, JsonOptions);
                    await writer.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
                    rowCount++;
                }

                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, fullJsonlPath, overwrite: true);
            return rowCount;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
        catch (BenchmarkException)
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteTempFile(tempPath);
            throw new BenchmarkDatasetException($"Failed to convert Parquet '{fullParquetPath}' to JSONL: {ex.Message}", ex, fullParquetPath);
        }
    }

    internal static object? NormalizeValue(object? value)
    {
        switch (value)
        {
            case null:
            case string:
            case bool:
            case byte:
            case sbyte:
            case short:
            case ushort:
            case int:
            case uint:
            case long:
            case ulong:
            case decimal:
                return value;
            case float f:
                return float.IsFinite(f) ? f : f.ToString(CultureInfo.InvariantCulture);
            case double d:
                return double.IsFinite(d) ? d : d.ToString(CultureInfo.InvariantCulture);
            case DateTime dt:
                return dt.ToString("O", CultureInfo.InvariantCulture);
            case DateTimeOffset dto:
                return dto.ToString("O", CultureInfo.InvariantCulture);
            case DateOnly d:
                return d.ToString("O", CultureInfo.InvariantCulture);
            case TimeOnly t:
                return t.ToString("O", CultureInfo.InvariantCulture);
            case byte[] bytes:
                return Encoding.UTF8.GetString(bytes);
            case IDictionary dict:
            {
                var normalizedDict = new Dictionary<string, object?>(dict.Count, StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dict)
                {
                    var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    normalizedDict[key] = NormalizeValue(entry.Value);
                }

                return normalizedDict;
            }
            case IEnumerable seq:
            {
                var list = new List<object?>();
                foreach (var item in seq)
                {
                    list.Add(NormalizeValue(item));
                }

                return list;
            }
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Failed to delete temporary JSONL file '{tempPath}': {ex.Message}");
        }
    }
}
