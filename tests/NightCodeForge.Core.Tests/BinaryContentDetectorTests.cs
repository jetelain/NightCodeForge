using System.Text;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Core.Tests;

public class BinaryContentDetectorTests
{
    [Fact]
    public void InspectBytes_EmptyBuffer_IsNotBinary()
    {
        var result = BinaryContentDetector.InspectBytes([]);

        Assert.False(result.IsBinary);
        Assert.Equal(BinaryDetectionReason.None, result.Reason);
    }

    [Fact]
    public void InspectText_EmptyAndWhitespace_IsNotBinary()
    {
        Assert.False(BinaryContentDetector.InspectText("").IsBinary);
        Assert.False(BinaryContentDetector.InspectText("   \r\n\t  ").IsBinary);
    }

    [Fact]
    public void InspectBytes_ValidMultilingualUtf8AndSplitMultiByteAtSampleBoundary_IsNotBinary()
    {
        // 3-byte CJK + 4-byte emoji placed across an 8-byte sample boundary
        var text = "Hello café 日本語 🚀✨!";
        var bytes = Encoding.UTF8.GetBytes(text);

        Assert.False(BinaryContentDetector.IsBinary(bytes, maxSampleBytes: 8));
        Assert.False(BinaryContentDetector.IsBinary(bytes, maxSampleBytes: 12));
        Assert.False(BinaryContentDetector.IsBinary(bytes, maxSampleBytes: 14));
        Assert.True(BinaryContentDetector.TryDecodeText(bytes, out var decoded, out var inspection));
        Assert.False(inspection.IsBinary);
        Assert.Equal(text, decoded);
    }

    [Fact]
    public void InspectBytes_Utf16AndUtf32BomValidText_AreNotClassifiedAsBinaryDueToNullBytes()
    {
        var sampleText = "public class Hello { /* café 日本語 */ }\n";

        var utf16Le = WithBom([0xFF, 0xFE], Encoding.Unicode.GetBytes(sampleText));
        var utf16Be = WithBom([0xFE, 0xFF], Encoding.BigEndianUnicode.GetBytes(sampleText));
        var utf32Le = WithBom([0xFF, 0xFE, 0x00, 0x00], Encoding.UTF32.GetBytes(sampleText));
        var utf32Be = WithBom([0x00, 0x00, 0xFE, 0xFF], new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetBytes(sampleText));

        foreach (var payload in new[] { utf16Le, utf16Be, utf32Le, utf32Be })
        {
            Assert.True(BinaryContentDetector.TryDecodeText(payload, out var decoded, out var inspection));
            Assert.False(inspection.IsBinary);
            Assert.Equal(sampleText, decoded);
        }
    }

    [Fact]
    public void InspectBytes_Utf32LeWithEmbeddedNullCodePoint_IsDetectedAsBinary()
    {
        var corrupted = WithBom([0xFF, 0xFE, 0x00, 0x00], [0x41, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        var result = BinaryContentDetector.InspectBytes(corrupted);

        Assert.True(result.IsBinary);
        Assert.Equal(BinaryDetectionReason.NulByte, result.Reason);
    }

    [Fact]
    public void InspectBytes_RawNulByte_TriggersNulByteBinaryDetection()
    {
        var bytes = "ELF\0\x01\x02\x03"u8.ToArray();
        var result = BinaryContentDetector.InspectBytes(bytes);

        Assert.True(result.IsBinary);
        Assert.Equal(BinaryDetectionReason.NulByte, result.Reason);
        Assert.False(BinaryContentDetector.TryDecodeText(bytes, out _, out _));
    }

    [Fact]
    public void InspectText_AnsiColoredLog_IsNotBinary()
    {
        var log = "\x1B[32mPASS\x1B[0m \x1B]8;;https://example.test\x07link\x1B]8;;\x07\nAll 42 tests passed.\n";
        var result = BinaryContentDetector.InspectText(log, stripAnsiSequences: true);

        Assert.False(result.IsBinary);
    }

    [Fact]
    public void InspectText_IsolatedStrayReplacementOrControlChar_DoesNotFalsePositive()
    {
        var validTextWithStray = new string('a', 200) + "\uFFFD" + new string('b', 200) + "\x01";
        var result = BinaryContentDetector.InspectText(validTextWithStray);

        Assert.False(result.IsBinary);
    }

    [Fact]
    public void InspectBytes_HighControlCharacterDensity_IsBinary()
    {
        var bytes = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, (byte)'A', (byte)'B' };
        var result = BinaryContentDetector.InspectBytes(bytes);

        Assert.True(result.IsBinary);
        Assert.Equal(BinaryDetectionReason.HighControlCharacterDensity, result.Reason);
    }

    [Fact]
    public void InspectBytes_Utf8EncodedReplacementSequences_IsDetectedAsBinary()
    {
        // U+FFFD encoded in UTF-8 is EF BF BD (what SystemProcessRunner produces when capturing invalid UTF-8)
        var bytes = new List<byte>();
        for (var i = 0; i < 10; i++)
        {
            bytes.AddRange([0xEF, 0xBF, 0xBD]);
        }
        bytes.AddRange("abc"u8.ToArray());

        var result = BinaryContentDetector.InspectBytes(bytes.ToArray());

        Assert.True(result.IsBinary);
        Assert.Equal(BinaryDetectionReason.HighReplacementCharacterDensity, result.Reason);
    }

    [Fact]
    public void TryDecodeText_StripsUtf8Bom()
    {
        var bytes = WithBom([0xEF, 0xBB, 0xBF], "hello\nworld"u8.ToArray());
        Assert.True(BinaryContentDetector.TryDecodeText(bytes, out var decoded, out _));
        Assert.Equal("hello\nworld", decoded);
    }

    [Fact]
    public void TryDecodeTextPreview_DecodesUtf16BomAndRespectsUtf8MultiByteBoundaries()
    {
        var utf16Payload = WithBom([0xFF, 0xFE], Encoding.Unicode.GetBytes("Hello World\nLine 2"));
        Assert.True(BinaryContentDetector.TryDecodeTextPreview(utf16Payload, maxSampleBytes: 15, out var utf16Preview, out var utf16Info));
        Assert.False(utf16Info.IsBinary);
        Assert.Equal("Hello ", utf16Preview);

        var utf8EmojiBytes = Encoding.UTF8.GetBytes("Hi 🚀!");
        Assert.True(BinaryContentDetector.TryDecodeTextPreview(utf8EmojiBytes, maxSampleBytes: 5, out var utf8Preview, out var utf8Info));
        Assert.False(utf8Info.IsBinary);
        Assert.Equal("Hi ", utf8Preview);

        var binaryBytes = "ELF\0\x01\x02"u8.ToArray();
        Assert.False(BinaryContentDetector.TryDecodeTextPreview(binaryBytes, maxSampleBytes: 16, out var binPreview, out var binInfo));
        Assert.True(binInfo.IsBinary);
        Assert.Equal(string.Empty, binPreview);
    }

    [Fact]
    public void InspectBytes_InvalidUtf8OverlongLeadByteAtSampleBoundary_IsNotSilentlyTrimmed()
    {
        var bytes = new byte[] { (byte)'a', 0xC0, 0xC0, (byte)'z' };
        var result = BinaryContentDetector.InspectBytes(bytes, maxSampleBytes: 3);

        Assert.True(result.IsBinary);
        Assert.Equal(BinaryDetectionReason.HighReplacementCharacterDensity, result.Reason);
    }

    [Fact]
    public void InspectTextWindow_DilutionResistant_CatchesBinaryAfterLargeCleanPrefix_InStderr_AndBeforeLargeTrailingText()
    {
        var cleanPrefix = new string('A', 40_000) + "\n";
        var binaryBurst = new string('\uFFFD', 80) + "\x01\x02\x03\x04";
        var trailingBeyondWindow = new string('Z', WorkflowDefaults.MaxToolInlineChars + 10_000);

        var afterLargeLead = BinaryContentDetector.InspectTextWindow(cleanPrefix + binaryBurst);
        Assert.True(afterLargeLead.IsBinary);
        Assert.Equal(BinaryDetectionReason.HighReplacementCharacterDensity, afterLargeLead.Reason);

        var insideStderr = BinaryContentDetector.InspectTextWindow(cleanPrefix + "[STDERR]\n" + binaryBurst);
        Assert.True(insideStderr.IsBinary);

        var beforeLargeTail = BinaryContentDetector.InspectTextWindow(binaryBurst + trailingBeyondWindow);
        Assert.True(beforeLargeTail.IsBinary);

        // Binary burst straddling a 512-char segment boundary is still caught by overlapping 1024-char segment.
        var boundaryStraddling = new string('B', 490) + new string('\uFFFD', 60) + new string('C', 10_000);
        Assert.True(BinaryContentDetector.InspectTextWindow(boundaryStraddling).IsBinary);
    }

    [Fact]
    public void InspectTextWindow_ValidLargeMultilingualAndAnsiLogs_ZeroFalsePositives()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 400; i++)
        {
            sb.Append("\x1B[32mPASS\x1B[0m café 日本語 🚀 ┌──┐ \x1B]8;;https://example.test\x07link\x1B]8;;\x07\n");
        }

        // Add isolated stray replacement/control characters far below density thresholds.
        sb.Append("Note: stray \uFFFD and \x01 inside valid log.\n");
        for (int i = 0; i < 100; i++)
        {
            sb.Append("All integration checks succeeded cleanly without errors.\n");
        }

        var result = BinaryContentDetector.InspectTextWindow(sb.ToString());
        Assert.False(result.IsBinary);
        Assert.Equal(BinaryDetectionReason.None, result.Reason);
    }

    [Fact]
    public async Task InspectFilePrefixAsync_HandlesEmpty_MultiByteBoundary_Utf16SurrogateBoundary_Utf32_AndBinaryCaptures()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf-bcd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. 0-byte file -> not binary
            var emptyPath = Path.Combine(tempDir, "empty.txt");
            await File.WriteAllBytesAsync(emptyPath, []);
            Assert.False((await BinaryContentDetector.InspectFilePrefixAsync(emptyPath)).IsBinary);

            // 2. UTF-8 multi-byte emoji split across exact 8192-byte sample boundary -> not binary
            var splitUtf8Path = Path.Combine(tempDir, "utf8-boundary.txt");
            var utf8Prefix = new byte[BinaryContentDetector.DefaultRawByteSampleSize - 1];
            Array.Fill(utf8Prefix, (byte)'a');
            var emojiBytes = Encoding.UTF8.GetBytes("🚀 trailing valid text");
            await File.WriteAllBytesAsync(splitUtf8Path, [.. utf8Prefix, .. emojiBytes]);
            Assert.False((await BinaryContentDetector.InspectFilePrefixAsync(splitUtf8Path)).IsBinary);

            // 3. UTF-16LE file > 8 KB with surrogate pair split across 8192-byte sample boundary -> not binary
            var splitUtf16Path = Path.Combine(tempDir, "utf16-surrogate-boundary.txt");
            // 2-byte BOM + 4094 BMP chars (8188 bytes) => 8190 bytes; next surrogate pair starts at byte 8190..8193.
            var utf16Text = new string('A', 4094) + "🚀" + new string('B', 200);
            var utf16Bytes = WithBom([0xFF, 0xFE], Encoding.Unicode.GetBytes(utf16Text));
            await File.WriteAllBytesAsync(splitUtf16Path, utf16Bytes);
            Assert.False((await BinaryContentDetector.InspectFilePrefixAsync(splitUtf16Path)).IsBinary);

            // 4. UTF-32LE BOM file > 8 KB -> not binary
            var utf32Path = Path.Combine(tempDir, "utf32-large.txt");
            var utf32Text = new string('Z', 3000) + "日本語";
            var utf32Bytes = WithBom([0xFF, 0xFE, 0x00, 0x00], Encoding.UTF32.GetBytes(utf32Text));
            await File.WriteAllBytesAsync(utf32Path, utf32Bytes);
            Assert.False((await BinaryContentDetector.InspectFilePrefixAsync(utf32Path)).IsBinary);

            // 5. Corrupted UTF-16LE BOM file -> binary
            var corruptUtf16Path = Path.Combine(tempDir, "utf16-corrupt.txt");
            var corruptUtf16 = WithBom([0xFF, 0xFE], Encoding.Unicode.GetBytes(new string('\uFFFD', 40) + "bad"));
            await File.WriteAllBytesAsync(corruptUtf16Path, corruptUtf16);
            var corruptUtf16Res = await BinaryContentDetector.InspectFilePrefixAsync(corruptUtf16Path);
            Assert.True(corruptUtf16Res.IsBinary);

            // 6. .coverage-style binary file > 8 KB -> binary (NUL bytes)
            var coveragePath = Path.Combine(tempDir, "output.coverage");
            var covBytes = new byte[BinaryContentDetector.DefaultRawByteSampleSize + 512];
            "MICROSOFT_COVERAGE\0\x01\x02\x03"u8.ToArray().CopyTo(covBytes, 0);
            await File.WriteAllBytesAsync(coveragePath, covBytes);
            var covRes = await BinaryContentDetector.InspectFilePrefixAsync(coveragePath);
            Assert.True(covRes.IsBinary);
            Assert.Equal(BinaryDetectionReason.NulByte, covRes.Reason);

            // 7. Offloaded UTF-8 EF BF BD capture > 8 KB without NUL bytes -> binary
            var replacementCapturePath = Path.Combine(tempDir, "bash-offload.txt");
            var repBytes = new List<byte>(BinaryContentDetector.DefaultRawByteSampleSize + 256);
            while (repBytes.Count < BinaryContentDetector.DefaultRawByteSampleSize + 128)
            {
                repBytes.AddRange([0xEF, 0xBF, 0xBD]);
            }
            await File.WriteAllBytesAsync(replacementCapturePath, repBytes.ToArray());
            var repRes = await BinaryContentDetector.InspectFilePrefixAsync(replacementCapturePath);
            Assert.True(repRes.IsBinary);
            Assert.Equal(BinaryDetectionReason.HighReplacementCharacterDensity, repRes.Reason);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void KnownNonImageBinaryExtensions_CoversExpectedFormats_AndExcludesImagesAndTextFormats()
    {
        foreach (var expectedBinary in new[] { ".coverage", ".dll", ".exe", ".pdb", ".zip", ".nupkg", ".db", ".sqlite", ".pdf", ".docx", "coverage" })
        {
            Assert.True(BinaryContentDetector.IsKnownNonImageBinaryExtension(expectedBinary), $"Expected {expectedBinary} to be binary.");
        }

        foreach (var textOrSvg in new[] { ".svg", ".html", ".htm", ".xhtml", ".xml", ".json", ".cs", ".md", ".txt", null, "", "  " })
        {
            Assert.False(BinaryContentDetector.IsKnownNonImageBinaryExtension(textOrSvg), $"Expected '{textOrSvg}' not to be classified as known binary.");
        }

        foreach (var imageExt in AttachmentConstants.ImageExtensions)
        {
            Assert.False(BinaryContentDetector.IsKnownNonImageBinaryExtension(imageExt));
        }

        foreach (var plainTextExt in AttachmentConstants.PlainTextExtensions)
        {
            Assert.False(BinaryContentDetector.IsKnownNonImageBinaryExtension(plainTextExt));
        }
    }

    [Fact]
    public void InspectText_OscSequenceCannotHideBinaryPayload_WhileValidOscAndCsiRemainAllowed()
    {
        var validAnsi = "\x1B[32mPASS\x1B[0m \x1B]8;;https://example.test\x07link\x1B]8;;\x07 \x1B]0;Build Title\x1B\\done\n";
        Assert.False(BinaryContentDetector.InspectText(validAnsi, stripAnsiSequences: true).IsBinary);

        var oscWithNul = "\x1B]8;;" + new string('\0', 10) + "\x07" + new string('A', 200);
        var nulRes = BinaryContentDetector.InspectText(oscWithNul, stripAnsiSequences: true);
        Assert.True(nulRes.IsBinary);
        Assert.Equal(BinaryDetectionReason.NulByte, nulRes.Reason);

        var oscWithReplacement = "\x1B]8;;" + new string('\uFFFD', 60) + "\x07" + new string('A', 10_000);
        var repRes = BinaryContentDetector.InspectText(oscWithReplacement, stripAnsiSequences: true);
        Assert.True(repRes.IsBinary);
        Assert.Equal(BinaryDetectionReason.HighReplacementCharacterDensity, repRes.Reason);
    }

    [Fact]
    public void InspectText_TrailingPartialHalfSegmentBurst_IsDetectedWithoutFalsePositivesOnIsolatedStrayChars()
    {
        var trailingBurst = new string('A', 512) + new string('B', 471) + new string('\uFFFD', 40);
        var burstResult = BinaryContentDetector.InspectText(trailingBurst);
        Assert.True(burstResult.IsBinary);
        Assert.Equal(BinaryDetectionReason.HighReplacementCharacterDensity, burstResult.Reason);

        var isolatedTrailingStray = new string('A', 512) + "ok\uFFFD\uFFFD";
        Assert.False(BinaryContentDetector.InspectText(isolatedTrailingStray).IsBinary);
    }

    [Fact]
    public void InspectText_MixedControlAndReplacementDensity_IsDetectedAsBinary()
    {
        var mixed = new string('A', 472) + new string('\x01', 20) + new string('\uFFFD', 20);
        var result = BinaryContentDetector.InspectText(mixed);
        Assert.True(result.IsBinary);
    }

    [Fact]
    public async Task InspectStreamPrefixAsync_WhenMaxSampleBytesAtOrAboveArrayMaxLength_ThrowsArgumentOutOfRangeException()
    {
        using var stream = new MemoryStream("abc"u8.ToArray());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            BinaryContentDetector.InspectStreamPrefixAsync(stream, maxSampleBytes: int.MaxValue));
    }

    private static byte[] WithBom(byte[] bom, byte[] body)
    {
        var result = new byte[bom.Length + body.Length];
        bom.CopyTo(result, 0);
        body.CopyTo(result, bom.Length);
        return result;
    }
}
