using System.Text;
using NightCodeForge.Cli.Common;

namespace NightCodeForge.Cli.Server;

/// <summary>
/// Reads and follows NightCodeForge server and launcher logs with non-blocking shared file access,
/// handling partial lines, multi-byte UTF-8 boundaries, file truncation, and Serilog daily file rotation.
/// </summary>
public sealed class ServerLogTailer
{
    public const FileShare SharedLogReadMode = FileShare.ReadWrite | FileShare.Delete;
    private const byte NewLineByte = (byte)'\n';
    private const byte CarriageReturnByte = (byte)'\r';

    public string? ResolveTargetLogFile(CliResolvedInstance instance, bool isLauncher)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if (isLauncher)
        {
            return CliInstanceResolver.ResolveLauncherLogPath(instance);
        }

        return FindLatestServerLogFile(instance.LogsDirectory);
    }

    public string? FindLatestServerLogFile(string logsDirectory)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory) || !Directory.Exists(logsDirectory))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateFiles(logsDirectory, CliInstanceResolver.LogFileSearchPattern, SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ThenByDescending(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()
                ?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Justification: Transient directory access issue while scanning rolling logs; caller reports missing/unavailable log.
            _ = ex;
            return null;
        }
    }

    public IReadOnlyList<string> ReadTailLines(string filePath, int tailCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (tailCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tailCount), "Tail line count cannot be negative.");
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, SharedLogReadMode);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        if (tailCount == 0)
        {
            var allLines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                allLines.Add(line);
            }

            return allLines;
        }

        var buffer = new Queue<string>(tailCount);
        while (reader.ReadLine() is { } line)
        {
            if (buffer.Count == tailCount)
            {
                buffer.Dequeue();
            }

            buffer.Enqueue(line);
        }

        return buffer.ToArray();
    }

    internal static IReadOnlyList<string> ReadInitialTailForFollow(
        string filePath,
        int tailCount,
        out long consumedByteOffset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (tailCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tailCount), "Tail line count cannot be negative.");
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, SharedLogReadMode);
        var bytes = ReadAllAvailableBytes(stream, startOffset: 0);
        if (bytes.Length == 0)
        {
            consumedByteOffset = 0;
            return [];
        }

        var bomOffset = HasUtf8Bom(bytes) ? 3 : 0;
        var lastNewLine = Array.LastIndexOf(bytes, NewLineByte);
        if (lastNewLine < bomOffset)
        {
            // Only an incomplete trailing line exists so far; wait for newline on next poll so we never split or duplicate it.
            consumedByteOffset = 0;
            return [];
        }

        consumedByteOffset = lastNewLine + 1;
        var completeLength = lastNewLine + 1 - bomOffset;
        var completeLines = DecodeLines(bytes.AsSpan(bomOffset, completeLength));

        if (tailCount == 0 || completeLines.Count <= tailCount)
        {
            return completeLines;
        }

        return completeLines.Skip(completeLines.Count - tailCount).ToArray();
    }

    public async Task FollowAsync(
        CliResolvedInstance instance,
        bool isLauncher,
        int tailCount,
        Action<string> writeLine,
        Action<string> writeError,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        var currentFile = ResolveTargetLogFile(instance, isLauncher);
        long offset = 0;

        if (!string.IsNullOrWhiteSpace(currentFile) && File.Exists(currentFile))
        {
            try
            {
                foreach (var line in ReadInitialTailForFollow(currentFile, tailCount, out offset))
                {
                    writeLine(line);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                writeError($"[ncf] Warning: Could not read initial log tail from '{currentFile}': {ex.Message}");
            }
        }
        else
        {
            var effectiveLogsDir = !string.IsNullOrWhiteSpace(currentFile)
                ? Path.GetDirectoryName(currentFile) ?? instance.LogsDirectory
                : instance.LogsDirectory;
            writeError($"[ncf] Waiting for log file in '{effectiveLogsDir}'...");
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var latestFile = ResolveTargetLogFile(instance, isLauncher);
            if (!string.IsNullOrWhiteSpace(latestFile) &&
                !string.Equals(latestFile, currentFile, GetPathComparison()))
            {
                // Drain remaining lines (including any final unterminated line) from the rotated-out file before switching.
                if (!string.IsNullOrWhiteSpace(currentFile) && File.Exists(currentFile))
                {
                    EmitNewLines(currentFile, offset, flushPartialTrailingLine: true, writeLine, writeError);
                }

                currentFile = latestFile;
                offset = 0;
            }

            if (string.IsNullOrWhiteSpace(currentFile) || !File.Exists(currentFile))
            {
                continue;
            }

            offset = EmitNewLines(currentFile, offset, flushPartialTrailingLine: false, writeLine, writeError);
        }
    }

    private static long EmitNewLines(
        string filePath,
        long currentOffset,
        bool flushPartialTrailingLine,
        Action<string> writeLine,
        Action<string> writeError)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, SharedLogReadMode);
            var fileLength = stream.Length;

            // File was truncated or overwritten in-place: restart from byte 0.
            if (fileLength < currentOffset)
            {
                currentOffset = 0;
            }

            if (fileLength == currentOffset)
            {
                return currentOffset;
            }

            var bytes = ReadAllAvailableBytes(stream, currentOffset);
            if (bytes.Length == 0)
            {
                return currentOffset;
            }

            var decodeStart = currentOffset == 0 && HasUtf8Bom(bytes) ? 3 : 0;
            if (flushPartialTrailingLine)
            {
                var length = bytes.Length - decodeStart;
                if (length > 0)
                {
                    foreach (var line in DecodeLines(bytes.AsSpan(decodeStart, length)))
                    {
                        writeLine(line);
                    }
                }

                return currentOffset + bytes.Length;
            }

            // Only emit complete newline-terminated lines so partial lines and multi-byte UTF-8 sequences are never split.
            var lastNewLine = Array.LastIndexOf(bytes, NewLineByte);
            if (lastNewLine < decodeStart)
            {
                return currentOffset;
            }

            var completeLength = lastNewLine + 1 - decodeStart;
            foreach (var line in DecodeLines(bytes.AsSpan(decodeStart, completeLength)))
            {
                writeLine(line);
            }

            return currentOffset + lastNewLine + 1;
        }
        catch (FileNotFoundException)
        {
            // Justification: Log file may have been rotated/deleted between discovery and open; next poll picks up the replacement.
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            writeError($"[ncf] Warning: Error reading '{filePath}': {ex.Message}");
            return currentOffset;
        }
    }

    private static byte[] ReadAllAvailableBytes(FileStream stream, long startOffset)
    {
        var remaining = stream.Length - startOffset;
        if (remaining <= 0)
        {
            return [];
        }

        stream.Seek(startOffset, SeekOrigin.Begin);
        var buffer = new byte[remaining];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead == buffer.Length ? buffer : buffer[..totalRead];
    }

    private static List<string> DecodeLines(ReadOnlySpan<byte> completeUtf8Bytes)
    {
        var lines = new List<string>();
        var sliceStart = 0;
        for (var i = 0; i < completeUtf8Bytes.Length; i++)
        {
            if (completeUtf8Bytes[i] != NewLineByte)
            {
                continue;
            }

            var lineLength = i - sliceStart;
            if (lineLength > 0 && completeUtf8Bytes[sliceStart + lineLength - 1] == CarriageReturnByte)
            {
                lineLength--;
            }

            lines.Add(Encoding.UTF8.GetString(completeUtf8Bytes.Slice(sliceStart, lineLength)));
            sliceStart = i + 1;
        }

        if (sliceStart < completeUtf8Bytes.Length)
        {
            var lineLength = completeUtf8Bytes.Length - sliceStart;
            if (lineLength > 0 && completeUtf8Bytes[sliceStart + lineLength - 1] == CarriageReturnByte)
            {
                lineLength--;
            }

            lines.Add(Encoding.UTF8.GetString(completeUtf8Bytes.Slice(sliceStart, lineLength)));
        }

        return lines;
    }

    private static bool HasUtf8Bom(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    private static StringComparison GetPathComparison() =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
