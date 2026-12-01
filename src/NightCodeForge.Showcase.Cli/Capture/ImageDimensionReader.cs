using System.Buffers.Binary;

namespace NightCodeForge.Showcase.Cli.Capture;

/// <summary>
/// Pure header reader extracting exact pixel dimensions from exported PNG, WebP, and JPEG files
/// without external imaging dependencies or loading large images onto the LOH.
/// </summary>
public static class ImageDimensionReader
{
    private const int InitialHeaderBytes = 30;
    private const byte WebpVp8LLosslessSignature = 0x2F;

    public static (int WidthPx, int HeightPx) ReadDimensions(string imagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);

        using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadDimensions(stream);
    }

    public static (int WidthPx, int HeightPx) ReadDimensions(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> header = stackalloc byte[InitialHeaderBytes];
        int totalRead = ReadUpTo(stream, header);
        var headerSlice = header[..totalRead];

        if (TryReadPngOrWebp(headerSlice, out var dims))
        {
            return dims;
        }

        if (totalRead >= 2 && headerSlice[0] == 0xFF && headerSlice[1] == 0xD8)
        {
            if (stream.CanSeek)
            {
                stream.Position = 2;
                return ReadJpegFromStream(stream);
            }
        }

        throw new InvalidDataException("Unsupported or unrecognized image header (expected PNG, WebP, or JPEG).");
    }

    public static (int WidthPx, int HeightPx) ReadDimensions(ReadOnlySpan<byte> bytes)
    {
        if (TryReadPngOrWebp(bytes, out var dims))
        {
            return dims;
        }

        if (TryReadJpeg(bytes, out dims))
        {
            return dims;
        }

        throw new InvalidDataException("Unsupported or unrecognized image header (expected PNG, WebP, or JPEG).");
    }

    private static bool TryReadPngOrWebp(ReadOnlySpan<byte> bytes, out (int WidthPx, int HeightPx) dimensions)
    {
        dimensions = default;

        // PNG: full 8-byte signature + IHDR chunk (length 4 + "IHDR" 4 + width 4 + height 4)
        if (bytes.Length >= 24 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A &&
            bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R')
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
            ValidatePositiveDimensions(width, height, "PNG");
            dimensions = (width, height);
            return true;
        }

        // RIFF....WEBP (VP8L minimum header is 25 bytes; VP8X/VP8 minimum is 30 bytes)
        if (bytes.Length >= 25 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            var chunk = bytes.Slice(12, 4);

            // VP8X extended WebP: canvas width/height stored as 24-bit little-endian minus 1 at offsets 24 and 27
            if (chunk[0] == (byte)'V' && chunk[1] == (byte)'P' && chunk[2] == (byte)'8' && chunk[3] == (byte)'X' &&
                bytes.Length >= 30)
            {
                var width = 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
                var height = 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16));
                ValidatePositiveDimensions(width, height, "WebP VP8X");
                dimensions = (width, height);
                return true;
            }

            // VP8L lossless WebP: signature byte 0x2F at offset 20, 14-bit width/height at byte 21..24
            if (chunk[0] == (byte)'V' && chunk[1] == (byte)'P' && chunk[2] == (byte)'8' && chunk[3] == (byte)'L' &&
                bytes.Length >= 25 &&
                bytes[20] == WebpVp8LLosslessSignature)
            {
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(21, 4));
                var width = (int)(bits & 0x3FFF) + 1;
                var height = (int)((bits >> 14) & 0x3FFF) + 1;
                ValidatePositiveDimensions(width, height, "WebP VP8L");
                dimensions = (width, height);
                return true;
            }

            // VP8 lossy WebP: keyframe header after 20 bytes
            if (chunk[0] == (byte)'V' && chunk[1] == (byte)'P' && chunk[2] == (byte)'8' && chunk[3] == (byte)' ' &&
                bytes.Length >= 30 &&
                bytes[23] == 0x9D && bytes[24] == 0x01 && bytes[25] == 0x2A)
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF;
                var height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF;
                ValidatePositiveDimensions(width, height, "WebP VP8");
                dimensions = (width, height);
                return true;
            }
        }

        return false;
    }

    private static bool TryReadJpeg(ReadOnlySpan<byte> bytes, out (int WidthPx, int HeightPx) dimensions)
    {
        dimensions = default;
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return false;
        }

        int pos = 2;
        while (pos < bytes.Length)
        {
            while (pos < bytes.Length && bytes[pos] != 0xFF)
            {
                pos++;
            }
            while (pos < bytes.Length && bytes[pos] == 0xFF)
            {
                pos++;
            }
            if (pos >= bytes.Length)
            {
                break;
            }

            var marker = bytes[pos++];
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue;
            }
            if (marker == 0xD9 || marker == 0xDA)
            {
                break;
            }

            if (pos + 2 > bytes.Length)
            {
                break;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos, 2));
            if (segmentLength < 2 || pos + segmentLength > bytes.Length)
            {
                break;
            }

            if (IsJpegSofMarker(marker))
            {
                if (segmentLength < 7 || pos + 7 > bytes.Length)
                {
                    break;
                }

                var height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 5, 2));
                ValidatePositiveDimensions(width, height, "JPEG");
                dimensions = (width, height);
                return true;
            }

            pos += segmentLength;
        }

        return false;
    }

    private static (int WidthPx, int HeightPx) ReadJpegFromStream(Stream stream)
    {
        Span<byte> lenBuf = stackalloc byte[2];
        Span<byte> sofPayload = stackalloc byte[5];

        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0)
            {
                break;
            }
            if (b != 0xFF)
            {
                continue;
            }

            int marker;
            do
            {
                marker = stream.ReadByte();
            } while (marker == 0xFF);

            if (marker < 0 || marker == 0xD9 || marker == 0xDA)
            {
                break;
            }
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue;
            }

            stream.ReadExactly(lenBuf);
            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
            if (segmentLength < 2)
            {
                throw new InvalidDataException($"Corrupt JPEG segment length {segmentLength}.");
            }

            if (IsJpegSofMarker((byte)marker))
            {
                if (segmentLength < 7)
                {
                    throw new InvalidDataException($"Truncated JPEG SOF segment length {segmentLength}.");
                }

                stream.ReadExactly(sofPayload);
                var height = BinaryPrimitives.ReadUInt16BigEndian(sofPayload.Slice(1, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(sofPayload.Slice(3, 2));
                ValidatePositiveDimensions(width, height, "JPEG");
                return (width, height);
            }

            var remaining = segmentLength - 2;
            if (remaining > 0)
            {
                stream.Seek(remaining, SeekOrigin.Current);
            }
        }

        throw new InvalidDataException("JPEG image header did not contain a valid Start-Of-Frame (SOF) marker.");
    }

    private static bool IsJpegSofMarker(byte marker) =>
        marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;

    private static void ValidatePositiveDimensions(int width, int height, string formatName)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"Invalid {formatName} dimensions {width}x{height}.");
        }
    }

    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int n = stream.Read(buffer[totalRead..]);
            if (n == 0)
            {
                break;
            }
            totalRead += n;
        }
        return totalRead;
    }
}
