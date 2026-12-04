using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Datasets;

/// <summary>
/// Pure managed streaming RFC-4180 CSV-to-JSONL converter producing strict UTF-8 without BOM and LF line endings.
/// </summary>
public static class CsvToJsonlConverter
{
    private const int ReadBufferSize = 65536;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> ConvertAsync(
        string csvPath,
        string jsonlPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(csvPath))
        {
            throw new BenchmarkDatasetException("CSV input path cannot be empty.", csvPath);
        }

        if (string.IsNullOrWhiteSpace(jsonlPath))
        {
            throw new BenchmarkDatasetException("JSONL output path cannot be empty.", jsonlPath);
        }

        var fullCsvPath = Path.GetFullPath(csvPath.Trim());
        if (!File.Exists(fullCsvPath))
        {
            throw new BenchmarkDatasetException($"CSV input file '{fullCsvPath}' does not exist.", fullCsvPath);
        }

        var fullJsonlPath = Path.GetFullPath(jsonlPath.Trim());
        var outDir = Path.GetDirectoryName(fullJsonlPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(outDir);

        var tempPath = Path.Combine(outDir, $".{Path.GetFileName(fullJsonlPath)}.{Guid.NewGuid():N}.tmp");
        int rowCount = 0;

        try
        {
            using var reader = new StreamReader(fullCsvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: ReadBufferSize);
            await using (var outStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(outStream, Utf8NoBom) { NewLine = "\n" })
            {
                var parser = new StreamingCsvParser(reader, fullCsvPath);
                var headers = await parser.ReadRecordAsync(cancellationToken).ConfigureAwait(false);
                if (headers != null)
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = await parser.ReadRecordAsync(cancellationToken).ConfigureAwait(false);
                        if (row == null)
                        {
                            break;
                        }

                        var obj = new Dictionary<string, string?>(headers.Count, StringComparer.Ordinal);
                        for (int i = 0; i < headers.Count; i++)
                        {
                            obj[headers[i]] = i < row.Count ? row[i] : null;
                        }

                        var jsonLine = JsonSerializer.Serialize(obj, JsonOptions);
                        await writer.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
                        rowCount++;
                    }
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
            throw new BenchmarkDatasetException($"Failed to convert CSV '{fullCsvPath}' to JSONL: {ex.Message}", ex, fullCsvPath);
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

    private sealed class StreamingCsvParser
    {
        private readonly StreamReader _reader;
        private readonly string _csvPath;
        private readonly char[] _buffer = new char[ReadBufferSize];
        private readonly StringBuilder _fieldBuilder = new();
        private int _pos;
        private int _len;
        private bool _eof;

        public StreamingCsvParser(StreamReader reader, string csvPath)
        {
            _reader = reader;
            _csvPath = csvPath;
        }

        public async Task<List<string>?> ReadRecordAsync(CancellationToken cancellationToken)
        {
            var fields = new List<string>();
            _fieldBuilder.Clear();
            bool inQuotes = false;
            bool atFieldStart = true;
            bool justClosedQuote = false;
            bool anyCharRead = false;

            while (true)
            {
                int chInt = await ReadCharAsync(cancellationToken).ConfigureAwait(false);
                if (chInt < 0)
                {
                    if (inQuotes)
                    {
                        throw new BenchmarkDatasetException(
                            $"Malformed CSV in '{_csvPath}': unterminated quoted field at end of file.",
                            _csvPath);
                    }

                    if (!anyCharRead && atFieldStart && fields.Count == 0 && !justClosedQuote)
                    {
                        return null;
                    }

                    fields.Add(_fieldBuilder.ToString());
                    return fields;
                }

                anyCharRead = true;
                char ch = (char)chInt;

                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        int next = await PeekCharAsync(cancellationToken).ConfigureAwait(false);
                        if (next == '"')
                        {
                            await ReadCharAsync(cancellationToken).ConfigureAwait(false);
                            _fieldBuilder.Append('"');
                        }
                        else
                        {
                            inQuotes = false;
                            justClosedQuote = true;
                        }
                    }
                    else
                    {
                        _fieldBuilder.Append(ch);
                    }

                    continue;
                }

                if (ch == '"' && atFieldStart)
                {
                    inQuotes = true;
                    atFieldStart = false;
                    continue;
                }

                if (ch == ',')
                {
                    fields.Add(_fieldBuilder.ToString());
                    _fieldBuilder.Clear();
                    atFieldStart = true;
                    justClosedQuote = false;
                    continue;
                }

                if (ch == '\r' || ch == '\n')
                {
                    if (ch == '\r')
                    {
                        int next = await PeekCharAsync(cancellationToken).ConfigureAwait(false);
                        if (next == '\n')
                        {
                            await ReadCharAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }

                    if (fields.Count == 0 && _fieldBuilder.Length == 0 && !justClosedQuote)
                    {
                        anyCharRead = false;
                        atFieldStart = true;
                        continue;
                    }

                    fields.Add(_fieldBuilder.ToString());
                    return fields;
                }

                _fieldBuilder.Append(ch);
                atFieldStart = false;
                justClosedQuote = false;
            }
        }

        private async Task<int> ReadCharAsync(CancellationToken cancellationToken)
        {
            if (_pos >= _len && !await FillBufferAsync(cancellationToken).ConfigureAwait(false))
            {
                return -1;
            }

            return _buffer[_pos++];
        }

        private async Task<int> PeekCharAsync(CancellationToken cancellationToken)
        {
            if (_pos >= _len && !await FillBufferAsync(cancellationToken).ConfigureAwait(false))
            {
                return -1;
            }

            return _buffer[_pos];
        }

        private async Task<bool> FillBufferAsync(CancellationToken cancellationToken)
        {
            if (_eof)
            {
                return false;
            }

            _pos = 0;
            _len = await _reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (_len == 0)
            {
                _eof = true;
                return false;
            }

            return true;
        }
    }
}
