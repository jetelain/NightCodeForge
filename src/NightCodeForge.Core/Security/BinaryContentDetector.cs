using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Reason a payload was classified as binary by <see cref="BinaryContentDetector"/>.
/// </summary>
public enum BinaryDetectionReason
{
    None = 0,
    NulByte = 1,
    HighControlCharacterDensity = 2,
    HighReplacementCharacterDensity = 3
}

/// <summary>
/// Result of inspecting a raw-byte or text payload for binary content.
/// </summary>
/// <param name="IsBinary">Whether the payload was classified as binary.</param>
/// <param name="Reason">The detection signal that triggered binary classification, if any.</param>
/// <param name="DetectedEncoding">Detected text encoding (UTF-8, UTF-16, or UTF-32).</param>
public sealed record BinaryContentInspectionResult(
    bool IsBinary,
    BinaryDetectionReason Reason,
    Encoding DetectedEncoding);

/// <summary>
/// Deterministic binary content detector for raw byte buffers and decoded text payloads.
/// Shared by repository file inspection and tool output guards.
/// </summary>
public static class BinaryContentDetector
{
    public const int DefaultRawByteSampleSize = 8 * 1024;
    public const int DefaultTextInspectionWindowChars = WorkflowDefaults.MaxToolInlineChars;
    public const int DefaultTextInspectionSegmentChars = 1024;
    public const int DefaultTextInspectionHalfSegmentChars = DefaultTextInspectionSegmentChars / 2;
    public const double MaxControlCharacterRatio = 0.05d;
    public const int MinControlCharactersForDensityTrigger = 3;
    public const double ShortPayloadHighDensityRatio = 0.50d;
    public const int MinShortPayloadControlOrReplacementCount = 2;
    public const double MaxReplacementCharacterRatio = 0.05d;
    public const int MinReplacementCharactersForDensityTrigger = 3;
    public const double MaxCombinedBinaryCharacterRatio = 0.05d;
    public const int MinCombinedBinaryCharactersForDensityTrigger = 3;
    public const char Utf8ReplacementChar = '\uFFFD';

    public const string BinaryOutputNoticePrefix = "[BINARY OUTPUT DETECTED:";
    public const string BinaryFileNoticePrefix = "[BINARY FILE DETECTED:";
    public const string BinaryStderrNoticePrefix = "[BINARY STDERR DETECTED:";
    public const string BinaryAuditPlaceholderPrefix = "[BINARY OUTPUT OMITTED:";
    public const string BinaryOutputActionableHint = "Hint: Use text-structured output flags (e.g., '-f cobertura', '-f xml', '--format json') for coverage/CLI tools, or inspect with 'file', 'strings', or bounded 'hexdump -C -n 256'.";
    public const string BinaryFileActionableHint = "Hint: Use appropriate inspection tools (e.g., 'file', 'strings', or bounded 'hexdump -C -n 256') or convert/export to a text-structured format (e.g., '-f cobertura', '-f xml', '--format json').";

    /// <summary>
    /// Known non-image binary extensions (excludes multimodal vision extensions in <c>AttachmentConstants.ImageExtensions</c>
    /// and text-based formats such as <c>.svg</c>, <c>.html</c>, <c>.xml</c>, and <c>.json</c>).
    /// </summary>
    public static readonly IReadOnlySet<string> KnownNonImageBinaryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Compiled / coverage / native / managed binaries
        ".coverage", ".dll", ".exe", ".pdb", ".so", ".dylib", ".a", ".lib", ".obj", ".o",
        ".class", ".pyc", ".pyo", ".wasm", ".node", ".msi", ".apk", ".ipa", ".jar", ".war", ".ear",
        ".nupkg", ".snupkg",
        // Archives / compressed bundles
        ".zip", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".7z", ".rar", ".zst", ".lz4", ".cab", ".iso", ".dmg",
        // Databases / binary data
        ".db", ".sqlite", ".sqlite3", ".mdb", ".accdb", ".parquet", ".avro", ".orc", ".bin", ".dat",
        // Rich binary documents (read via converted .md sidecars, never raw bytes)
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".epub",
        // Audio / video / fonts / non-vision raster formats
        ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".mp4", ".mkv", ".avi", ".mov", ".webm",
        ".woff", ".woff2", ".ttf", ".otf", ".eot", ".ico", ".bmp", ".tiff", ".tif", ".psd", ".heic", ".avif"
    };

    private const char EscapeChar = '\x1B';
    private const char BellChar = '\x07';
    private const int MaxCsiSequenceLength = 128;
    private const int MaxOscSequenceLength = 2048;

    private static readonly Encoding Utf8NoBomNonThrowing = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly Encoding Utf16LeNoBomNonThrowing = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);
    private static readonly Encoding Utf16BeNoBomNonThrowing = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: false);
    private static readonly Encoding Utf32LeNoBomNonThrowing = new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: false);
    private static readonly Encoding Utf32BeNoBomNonThrowing = new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: false);

    private enum BomKind
    {
        None,
        Utf8,
        Utf16Le,
        Utf16Be,
        Utf32Le,
        Utf32Be
    }

    /// <summary>
    /// Returns true when <paramref name="extension"/> matches a known non-image binary format.
    /// </summary>
    public static bool IsKnownNonImageBinaryExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var trimmed = extension.Trim();
        var normalized = trimmed.StartsWith('.') ? trimmed : "." + trimmed;
        return KnownNonImageBinaryExtensions.Contains(normalized);
    }

    /// <summary>
    /// Inspects raw bytes (optionally bounded to <paramref name="maxSampleBytes"/>) for binary signals.
    /// </summary>
    public static BinaryContentInspectionResult InspectBytes(ReadOnlySpan<byte> rawBytes, int? maxSampleBytes = null) =>
        InspectAndDecodeCore(rawBytes, maxSampleBytes, isTruncatedSample: false, decodeText: false, stripAnsiSequences: true, out _);

    /// <summary>
    /// Inspects a pre-read raw-byte prefix sample where <paramref name="isTruncatedSample"/> indicates
    /// whether additional bytes exist beyond <paramref name="sampleBytes"/>.
    /// </summary>
    public static BinaryContentInspectionResult InspectBytesSample(ReadOnlySpan<byte> sampleBytes, bool isTruncatedSample) =>
        InspectAndDecodeCore(sampleBytes, maxSampleBytes: null, isTruncatedSample: isTruncatedSample, decodeText: false, stripAnsiSequences: true, out _);

    /// <summary>
    /// Returns true when the raw byte buffer is classified as binary.
    /// </summary>
    public static bool IsBinary(ReadOnlySpan<byte> rawBytes, int? maxSampleBytes = null) =>
        InspectBytes(rawBytes, maxSampleBytes).IsBinary;

    /// <summary>
    /// Reads up to <paramref name="maxSampleBytes"/> from <paramref name="stream"/> and inspects the prefix
    /// while accurately detecting whether the stream extends beyond the sampled prefix.
    /// </summary>
    public static async Task<BinaryContentInspectionResult> InspectStreamPrefixAsync(
        Stream stream,
        int maxSampleBytes = DefaultRawByteSampleSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSampleBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(maxSampleBytes, Array.MaxLength);

        // Read up to maxSampleBytes + 1 so we know whether the stream extends past the sample boundary.
        var buffer = new byte[maxSampleBytes + 1];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (bytesRead == 0)
            {
                break;
            }

            totalRead += bytesRead;
        }

        bool isTruncatedSample = totalRead > maxSampleBytes;
        int sampleLength = isTruncatedSample ? maxSampleBytes : totalRead;
        return InspectBytesSample(buffer.AsSpan(0, sampleLength), isTruncatedSample);
    }

    /// <summary>
    /// Opens <paramref name="filePath"/> read-only with permissive sharing and inspects a bounded leading prefix sample.
    /// </summary>
    public static async Task<BinaryContentInspectionResult> InspectFilePrefixAsync(
        string filePath,
        int maxSampleBytes = DefaultRawByteSampleSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSampleBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(maxSampleBytes, Array.MaxLength);

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: Math.Min(maxSampleBytes, DefaultRawByteSampleSize),
            useAsync: true);

        return await InspectStreamPrefixAsync(stream, maxSampleBytes, cancellationToken);
    }

    /// <summary>
    /// Inspects the leading inlineable window (up to <paramref name="maxWindowChars"/>) of a text payload
    /// in a dilution-resistant manner.
    /// </summary>
    public static BinaryContentInspectionResult InspectTextWindow(
        ReadOnlySpan<char> text,
        int maxWindowChars = DefaultTextInspectionWindowChars,
        bool stripAnsiSequences = true)
    {
        if (maxWindowChars > 0 && text.Length > maxWindowChars)
        {
            text = text[..maxWindowChars];
        }

        return InspectText(text, stripAnsiSequences);
    }

    /// <summary>
    /// Inspects decoded text for NUL characters, non-printable control character density, and replacement character density
    /// across overlapping segments and overall payload so localized binary bursts are not diluted by surrounding text.
    /// </summary>
    public static BinaryContentInspectionResult InspectText(ReadOnlySpan<char> text, bool stripAnsiSequences = true)
    {
        if (text.IsEmpty)
        {
            return new BinaryContentInspectionResult(false, BinaryDetectionReason.None, Utf8NoBomNonThrowing);
        }

        var totalAnalyzed = 0;
        var totalControl = 0;
        var totalReplacement = 0;

        var prevHalfAnalyzed = 0;
        var prevHalfControl = 0;
        var prevHalfReplacement = 0;

        var currHalfAnalyzed = 0;
        var currHalfControl = 0;
        var currHalfReplacement = 0;

        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\0')
            {
                return new BinaryContentInspectionResult(true, BinaryDetectionReason.NulByte, Utf8NoBomNonThrowing);
            }

            if (stripAnsiSequences && ch == EscapeChar && TrySkipAnsiEscapeSequence(text, i, out var nextIndex))
            {
                i = nextIndex - 1;
                continue;
            }

            totalAnalyzed++;
            currHalfAnalyzed++;

            if (ch == Utf8ReplacementChar)
            {
                totalReplacement++;
                currHalfReplacement++;
            }
            else if (IsNonPrintableControlChar(ch))
            {
                totalControl++;
                currHalfControl++;
            }

            if (currHalfAnalyzed == DefaultTextInspectionHalfSegmentChars)
            {
                var halfReason = EvaluateDensity(currHalfAnalyzed, currHalfControl, currHalfReplacement);
                if (halfReason != BinaryDetectionReason.None)
                {
                    return new BinaryContentInspectionResult(true, halfReason, Utf8NoBomNonThrowing);
                }

                if (prevHalfAnalyzed > 0)
                {
                    var overlapReason = EvaluateDensity(
                        prevHalfAnalyzed + currHalfAnalyzed,
                        prevHalfControl + currHalfControl,
                        prevHalfReplacement + currHalfReplacement);
                    if (overlapReason != BinaryDetectionReason.None)
                    {
                        return new BinaryContentInspectionResult(true, overlapReason, Utf8NoBomNonThrowing);
                    }
                }

                prevHalfAnalyzed = currHalfAnalyzed;
                prevHalfControl = currHalfControl;
                prevHalfReplacement = currHalfReplacement;

                currHalfAnalyzed = 0;
                currHalfControl = 0;
                currHalfReplacement = 0;
            }
        }

        if (totalAnalyzed == 0)
        {
            return new BinaryContentInspectionResult(false, BinaryDetectionReason.None, Utf8NoBomNonThrowing);
        }

        if (currHalfAnalyzed > 0 && prevHalfAnalyzed > 0)
        {
            var trailingHalfReason = EvaluateDensity(
                DefaultTextInspectionHalfSegmentChars,
                currHalfControl,
                currHalfReplacement);
            if (trailingHalfReason != BinaryDetectionReason.None)
            {
                return new BinaryContentInspectionResult(true, trailingHalfReason, Utf8NoBomNonThrowing);
            }

            var trailingOverlapReason = EvaluateDensity(
                prevHalfAnalyzed + currHalfAnalyzed,
                prevHalfControl + currHalfControl,
                prevHalfReplacement + currHalfReplacement);
            if (trailingOverlapReason != BinaryDetectionReason.None)
            {
                return new BinaryContentInspectionResult(true, trailingOverlapReason, Utf8NoBomNonThrowing);
            }
        }

        var overallReason = EvaluateDensity(totalAnalyzed, totalControl, totalReplacement);
        return overallReason != BinaryDetectionReason.None
            ? new BinaryContentInspectionResult(true, overallReason, Utf8NoBomNonThrowing)
            : new BinaryContentInspectionResult(false, BinaryDetectionReason.None, Utf8NoBomNonThrowing);
    }

    private static BinaryDetectionReason EvaluateDensity(int analyzedLength, int controlCount, int replacementCount)
    {
        if (analyzedLength <= 0)
        {
            return BinaryDetectionReason.None;
        }

        var controlRatio = (double)controlCount / analyzedLength;
        if ((controlCount >= MinControlCharactersForDensityTrigger && controlRatio >= MaxControlCharacterRatio) ||
            (controlCount >= MinShortPayloadControlOrReplacementCount && controlRatio >= ShortPayloadHighDensityRatio))
        {
            return BinaryDetectionReason.HighControlCharacterDensity;
        }

        var replacementRatio = (double)replacementCount / analyzedLength;
        if ((replacementCount >= MinReplacementCharactersForDensityTrigger && replacementRatio >= MaxReplacementCharacterRatio) ||
            (replacementCount >= MinShortPayloadControlOrReplacementCount && replacementRatio >= ShortPayloadHighDensityRatio))
        {
            return BinaryDetectionReason.HighReplacementCharacterDensity;
        }

        var combinedCount = controlCount + replacementCount;
        var combinedRatio = (double)combinedCount / analyzedLength;
        if ((combinedCount >= MinCombinedBinaryCharactersForDensityTrigger && combinedRatio >= MaxCombinedBinaryCharacterRatio) ||
            (combinedCount >= MinShortPayloadControlOrReplacementCount && combinedRatio >= ShortPayloadHighDensityRatio))
        {
            return replacementCount >= controlCount
                ? BinaryDetectionReason.HighReplacementCharacterDensity
                : BinaryDetectionReason.HighControlCharacterDensity;
        }

        return BinaryDetectionReason.None;
    }

    /// <summary>
    /// Returns a human-readable description for a <see cref="BinaryDetectionReason"/>.
    /// </summary>
    public static string DescribeReason(BinaryDetectionReason reason) => reason switch
    {
        BinaryDetectionReason.NulByte => "NUL bytes detected",
        BinaryDetectionReason.HighControlCharacterDensity => "high non-printable control character density",
        BinaryDetectionReason.HighReplacementCharacterDensity => "high UTF-8 replacement character density",
        _ => "binary content detected"
    };

    /// <summary>
    /// Formats the structured inline notice returned by <c>bash</c> / CLI filtering when binary output is detected.
    /// </summary>
    public static string FormatBinaryOutputNotice(int charCount, BinaryDetectionReason reason, string? virtualTmpPath = null)
    {
        var formattedChars = charCount.ToString(CultureInfo.InvariantCulture);
        var reasonDesc = DescribeReason(reason);
        var header = !string.IsNullOrWhiteSpace(virtualTmpPath)
            ? $"{BinaryOutputNoticePrefix} {formattedChars} chars ({reasonDesc}) — omitted from inline context to protect token budget. Full output saved to {virtualTmpPath}]"
            : $"{BinaryOutputNoticePrefix} {formattedChars} chars ({reasonDesc}) — omitted from inline context to protect token budget.]";

        return $"{header}\n{BinaryOutputActionableHint}";
    }

    /// <summary>
    /// Formats a sanitized placeholder for <c>BashExecutionAuditEntry.RawOutput</c> so raw binary bytes are never persisted.
    /// </summary>
    public static string FormatBinaryAuditPlaceholder(int charCount, BinaryDetectionReason reason, string? virtualTmpPath = null)
    {
        var formattedChars = charCount.ToString(CultureInfo.InvariantCulture);
        var reasonDesc = DescribeReason(reason);
        return !string.IsNullOrWhiteSpace(virtualTmpPath)
            ? $"{BinaryAuditPlaceholderPrefix} {formattedChars} chars ({reasonDesc}); raw capture saved to {virtualTmpPath}]"
            : $"{BinaryAuditPlaceholderPrefix} {formattedChars} chars ({reasonDesc})]";
    }

    /// <summary>
    /// Formats a sanitized notice for <c>BashToolExecutionResult.Error</c> when standard error contains binary content.
    /// </summary>
    public static string FormatBinaryStderrNotice(int charCount, BinaryDetectionReason reason) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{BinaryStderrNoticePrefix} {charCount} chars ({DescribeReason(reason)}) — omitted to prevent binary leakage.]");

    /// <summary>
    /// Formats the structured notice returned by <c>read</c> when a binary file is blocked.
    /// </summary>
    public static string FormatBinaryFileNotice(string path, long byteSize, string? knownExtension, BinaryDetectionReason reason)
    {
        var formattedBytes = byteSize.ToString(CultureInfo.InvariantCulture);
        var detail = !string.IsNullOrWhiteSpace(knownExtension)
            ? $"known binary format '{knownExtension}'"
            : DescribeReason(reason);

        return $"{BinaryFileNoticePrefix} '{path}' ({formattedBytes} bytes, {detail}) — binary file content cannot be read into inline context.]\n{BinaryFileActionableHint}";
    }

    /// <summary>
    /// Inspects the full byte buffer and decodes it to text (stripping any recognized BOM) in a single pass if it is not binary.
    /// </summary>
    public static bool TryDecodeText(
        ReadOnlySpan<byte> rawBytes,
        out string text,
        out BinaryContentInspectionResult inspection)
    {
        inspection = InspectAndDecodeCore(rawBytes, maxSampleBytes: null, isTruncatedSample: false, decodeText: true, stripAnsiSequences: true, out text);
        return !inspection.IsBinary;
    }

    /// <summary>
    /// Inspects up to <paramref name="maxSampleBytes"/> of <paramref name="rawBytes"/> (respecting BOM and multi-byte encoding boundaries)
    /// and returns a cleanly decoded preview string when the sampled bytes are non-binary.
    /// </summary>
    public static bool TryDecodeTextPreview(
        ReadOnlySpan<byte> rawBytes,
        int maxSampleBytes,
        out string preview,
        out BinaryContentInspectionResult inspection)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSampleBytes);
        inspection = InspectAndDecodeCore(rawBytes, maxSampleBytes, isTruncatedSample: false, decodeText: true, stripAnsiSequences: true, out preview);
        return !inspection.IsBinary;
    }

    private static BinaryContentInspectionResult InspectAndDecodeCore(
        ReadOnlySpan<byte> rawBytes,
        int? maxSampleBytes,
        bool isTruncatedSample,
        bool decodeText,
        bool stripAnsiSequences,
        out string decodedText)
    {
        decodedText = string.Empty;
        if (rawBytes.IsEmpty)
        {
            return new BinaryContentInspectionResult(false, BinaryDetectionReason.None, Utf8NoBomNonThrowing);
        }

        var (bomKind, bomLength, encoding) = DetectBom(rawBytes);
        var hasOversizeBuffer = maxSampleBytes.HasValue && maxSampleBytes.Value > 0 && rawBytes.Length > maxSampleBytes.Value;
        var wasTruncated = isTruncatedSample || hasOversizeBuffer;
        var sample = hasOversizeBuffer ? rawBytes[..maxSampleBytes!.Value] : rawBytes;

        if (sample.Length <= bomLength)
        {
            return new BinaryContentInspectionResult(false, BinaryDetectionReason.None, encoding);
        }

        var payload = sample[bomLength..];

        if (bomKind is BomKind.Utf32Le or BomKind.Utf32Be or BomKind.Utf16Le or BomKind.Utf16Be)
        {
            var unitBytes = bomKind is BomKind.Utf32Le or BomKind.Utf32Be ? 4 : 2;
            if (wasTruncated)
            {
                var alignedLength = payload.Length - (payload.Length % unitBytes);
                payload = payload[..alignedLength];

                // If a UTF-16 surrogate pair is split across the sample boundary, trim the trailing high surrogate
                // so decoding does not introduce a spurious U+FFFD replacement character.
                if (bomKind is BomKind.Utf16Le or BomKind.Utf16Be && payload.Length >= 2)
                {
                    var lastCodeUnit = bomKind == BomKind.Utf16Le
                        ? BinaryPrimitives.ReadUInt16LittleEndian(payload[^2..])
                        : BinaryPrimitives.ReadUInt16BigEndian(payload[^2..]);
                    if (char.IsHighSurrogate((char)lastCodeUnit))
                    {
                        payload = payload[..^2];
                    }
                }
            }

            if (payload.IsEmpty)
            {
                return new BinaryContentInspectionResult(false, BinaryDetectionReason.None, encoding);
            }

            var decodedUnicode = encoding.GetString(payload);
            var textResult = InspectText(decodedUnicode, stripAnsiSequences: stripAnsiSequences) with { DetectedEncoding = encoding };
            if (decodeText && !textResult.IsBinary)
            {
                decodedText = decodedUnicode;
            }

            return textResult;
        }

        if (payload.IndexOf((byte)0) >= 0)
        {
            return new BinaryContentInspectionResult(true, BinaryDetectionReason.NulByte, encoding);
        }

        if (wasTruncated)
        {
            payload = TrimIncompleteTrailingUtf8Sequence(payload);
        }

        if (payload.IsEmpty)
        {
            return new BinaryContentInspectionResult(false, BinaryDetectionReason.None, encoding);
        }

        var decodedUtf8 = Utf8NoBomNonThrowing.GetString(payload);
        var utf8Result = InspectText(decodedUtf8, stripAnsiSequences: stripAnsiSequences);
        if (decodeText && !utf8Result.IsBinary)
        {
            decodedText = decodedUtf8;
        }

        return utf8Result;
    }

    private static (BomKind Kind, int Length, Encoding Encoding) DetectBom(ReadOnlySpan<byte> rawBytes)
    {
        // Check 4-byte UTF-32 BOMs BEFORE 2-byte UTF-16 BOMs because UTF-32 LE (FF FE 00 00) starts with FF FE.
        if (rawBytes.Length >= 4)
        {
            if (rawBytes[0] == 0xFF && rawBytes[1] == 0xFE && rawBytes[2] == 0x00 && rawBytes[3] == 0x00)
            {
                return (BomKind.Utf32Le, 4, Utf32LeNoBomNonThrowing);
            }

            if (rawBytes[0] == 0x00 && rawBytes[1] == 0x00 && rawBytes[2] == 0xFE && rawBytes[3] == 0xFF)
            {
                return (BomKind.Utf32Be, 4, Utf32BeNoBomNonThrowing);
            }
        }

        if (rawBytes.Length >= 3 &&
            rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
        {
            return (BomKind.Utf8, 3, Utf8NoBomNonThrowing);
        }

        if (rawBytes.Length >= 2)
        {
            if (rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
            {
                return (BomKind.Utf16Le, 2, Utf16LeNoBomNonThrowing);
            }

            if (rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)
            {
                return (BomKind.Utf16Be, 2, Utf16BeNoBomNonThrowing);
            }
        }

        return (BomKind.None, 0, Utf8NoBomNonThrowing);
    }

    private static ReadOnlySpan<byte> TrimIncompleteTrailingUtf8Sequence(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return payload;
        }

        var lastByte = payload[^1];
        if (lastByte < 0x80)
        {
            return payload;
        }

        // Walk back up to 3 continuation bytes (10xxxxxx) to locate the leading byte.
        var idx = payload.Length - 1;
        var minIdx = Math.Max(0, payload.Length - 4);
        while (idx > minIdx && (payload[idx] & 0xC0) == 0x80)
        {
            idx--;
        }

        var lead = payload[idx];
        int expectedLength;
        if ((lead & 0x80) == 0)
        {
            expectedLength = 1;
        }
        else if (lead is >= 0xC2 and <= 0xDF)
        {
            expectedLength = 2;
        }
        else if (lead is >= 0xE0 and <= 0xEF)
        {
            expectedLength = 3;
        }
        else if (lead is >= 0xF0 and <= 0xF4)
        {
            expectedLength = 4;
        }
        else
        {
            // Invalid leading/continuation byte (e.g. 0xC0, 0xC1, 0xF5..0xFF, or stray continuation byte);
            // leave intact so inspection catches actual corruption.
            return payload;
        }

        var availableLength = payload.Length - idx;
        return availableLength < expectedLength ? payload[..idx] : payload;
    }

    private static bool IsNonPrintableControlChar(char ch) =>
        (ch < 0x20 && ch != '\t' && ch != '\r' && ch != '\n') || ch == 0x7F;

    private static bool TrySkipAnsiEscapeSequence(ReadOnlySpan<char> text, int escIndex, out int nextIndex)
    {
        nextIndex = escIndex + 1;
        if (nextIndex >= text.Length)
        {
            return false;
        }

        var prefix = text[nextIndex];
        if (prefix == '[')
        {
            // CSI sequence: ESC [ <parameter/intermediate bytes 0x20..0x3F> <final byte 0x40..0x7E>
            var i = nextIndex + 1;
            var maxEnd = Math.Min(text.Length, escIndex + MaxCsiSequenceLength);
            while (i < maxEnd)
            {
                var c = text[i];
                if (c >= 0x40 && c <= 0x7E)
                {
                    nextIndex = i + 1;
                    return true;
                }

                if (c < 0x20 || c > 0x3F)
                {
                    return false;
                }

                i++;
            }

            return false;
        }

        if (prefix == ']')
        {
            // OSC sequence: ESC ] ... (BEL \x07 or ST ESC \)
            var i = nextIndex + 1;
            var maxEnd = Math.Min(text.Length, escIndex + MaxOscSequenceLength);
            while (i < maxEnd)
            {
                if (text[i] == BellChar)
                {
                    nextIndex = i + 1;
                    return true;
                }

                if (text[i] == EscapeChar && i + 1 < text.Length && text[i + 1] == '\\')
                {
                    nextIndex = i + 2;
                    return true;
                }

                var c = text[i];
                if (c == '\0' || c == '\r' || c == '\n' || c == Utf8ReplacementChar || IsNonPrintableControlChar(c))
                {
                    return false;
                }

                i++;
            }

            return false;
        }

        return false;
    }
}
