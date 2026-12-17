using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using EC = global::EditorConfig.Core;

namespace NightCodeForge.Agents.Tools.EditorConfig;

/// <summary>
/// Service to resolve EditorConfig settings hierarchically up to root = true,
/// with bounded caching and ancestor-chain invalidation.
/// </summary>
public class EditorConfigService : IEditorConfigService
{
    private const int MaxCacheEntries = 512;
    private const string EditorConfigFileName = ".editorconfig";

    private static readonly StringComparer PathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    private readonly ILogger<EditorConfigService> _logger;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, CachedEditorConfigEntry> _cache = new(PathComparer);
    private readonly LinkedList<string> _lruOrder = new();

    public EditorConfigService(ILogger<EditorConfigService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<EditorConfigSettings> GetSettingsForPathAsync(string filePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Task.FromResult(new EditorConfigSettings());
        }

        var cacheKey = NormalizeCacheKey(filePath);
        if (TryGetValidCachedEntry(cacheKey, out var cached))
        {
            return Task.FromResult(cached!);
        }

        try
        {
            var parser = new EC.EditorConfigParser();
            var config = parser.Parse(filePath);
            var settings = MapConfiguration(config);
            var stamps = CaptureAncestorStamps(cacheKey);
            StoreCacheEntry(cacheKey, settings, stamps);
            return Task.FromResult(settings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to parse .editorconfig settings for '{FilePath}'. Falling back to default settings.", filePath);
            return Task.FromResult(new EditorConfigSettings());
        }
    }

    private string NormalizeCacheKey(string filePath)
    {
        try
        {
            return Path.GetFullPath(filePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _logger.LogDebug(ex, "Could not normalize path '{FilePath}' for .editorconfig cache key; using raw path.", filePath);
            return filePath;
        }
    }

    private bool TryGetValidCachedEntry(string cacheKey, out EditorConfigSettings? settings)
    {
        CachedEditorConfigEntry? entry;
        lock (_cacheLock)
        {
            if (!_cache.TryGetValue(cacheKey, out entry))
            {
                settings = null;
                return false;
            }
        }

        if (!AreStampsValid(entry.AncestorStamps))
        {
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, entry))
                {
                    _cache.Remove(cacheKey);
                    _lruOrder.Remove(entry.Node);
                }
            }

            settings = null;
            return false;
        }

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, entry))
            {
                _lruOrder.Remove(entry.Node);
                _lruOrder.AddFirst(entry.Node);
            }
        }

        settings = entry.Settings;
        return true;
    }

    private void StoreCacheEntry(string cacheKey, EditorConfigSettings settings, IReadOnlyList<EditorConfigFileStamp> stamps)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cacheKey, out var existing))
            {
                _lruOrder.Remove(existing.Node);
                _cache.Remove(cacheKey);
            }
            else if (_cache.Count >= MaxCacheEntries && _lruOrder.Last != null)
            {
                var lruKey = _lruOrder.Last.Value;
                _lruOrder.RemoveLast();
                _cache.Remove(lruKey);
            }

            var node = _lruOrder.AddFirst(cacheKey);
            _cache[cacheKey] = new CachedEditorConfigEntry(settings, stamps, node);
        }
    }

    private static IReadOnlyList<EditorConfigFileStamp> CaptureAncestorStamps(string normalizedFilePath)
    {
        var stamps = new List<EditorConfigFileStamp>();
        string? directory;
        try
        {
            directory = Path.GetDirectoryName(normalizedFilePath);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
        {
            return stamps;
        }

        while (!string.IsNullOrEmpty(directory))
        {
            var editorConfigPath = Path.Combine(directory, EditorConfigFileName);
            stamps.Add(ReadFileStamp(editorConfigPath));
            var parent = Directory.GetParent(directory);
            directory = parent?.FullName;
        }

        return stamps;
    }

    private static bool AreStampsValid(IReadOnlyList<EditorConfigFileStamp> stamps)
    {
        foreach (var stamp in stamps)
        {
            var current = ReadFileStamp(stamp.EditorConfigPath);
            if (current != stamp)
            {
                return false;
            }
        }

        return true;
    }

    private static EditorConfigFileStamp ReadFileStamp(string editorConfigPath)
    {
        try
        {
            var info = new FileInfo(editorConfigPath);
            if (!info.Exists)
            {
                return new EditorConfigFileStamp(editorConfigPath, Exists: false, 0, 0, string.Empty);
            }

            using var stream = new FileStream(
                editorConfigPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var contentHash = Convert.ToHexString(SHA256.HashData(stream));
            return new EditorConfigFileStamp(editorConfigPath, Exists: true, info.LastWriteTimeUtc.Ticks, info.Length, contentHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Distinct (-1, -1) sentinel ensures transiently unreadable ancestors never match missing (0, 0) stamps
            return new EditorConfigFileStamp(editorConfigPath, Exists: false, -1, -1, string.Empty);
        }
    }

    private readonly record struct EditorConfigFileStamp(
        string EditorConfigPath,
        bool Exists,
        long LastWriteTimeUtcTicks,
        long Length,
        string ContentHash);

    private sealed record CachedEditorConfigEntry(
        EditorConfigSettings Settings,
        IReadOnlyList<EditorConfigFileStamp> AncestorStamps,
        LinkedListNode<string> Node);

    private static EditorConfigSettings MapConfiguration(EC.FileConfiguration config)
    {
        EndOfLine? eol = null;
        if (config.EndOfLine.HasValue)
        {
            eol = config.EndOfLine.Value switch
            {
                EC.EndOfLine.LF => EndOfLine.Lf,
                EC.EndOfLine.CRLF => EndOfLine.CrLf,
                EC.EndOfLine.CR => EndOfLine.Cr,
                _ => null
            };
        }

        IndentStyle? indentStyle = null;
        if (config.IndentStyle.HasValue)
        {
            indentStyle = config.IndentStyle.Value switch
            {
                EC.IndentStyle.Space => IndentStyle.Space,
                EC.IndentStyle.Tab => IndentStyle.Tab,
                _ => null
            };
        }

        int? indentSize = null;
        if (config.IndentSize != null && !config.IndentSize.IsUnset)
        {
            indentSize = config.IndentSize.NumberOfColumns;
        }

        int? tabWidth = config.TabWidth;
        bool? insertFinalNewline = config.InsertFinalNewline;
        bool? trimTrailingWhitespace = config.TrimTrailingWhitespace;

        Encoding? charset = null;
        if (config.Charset.HasValue)
        {
            charset = config.Charset.Value switch
            {
                EC.Charset.UTF8 => new UTF8Encoding(false),
                EC.Charset.UTF8BOM => new UTF8Encoding(true),
                EC.Charset.Latin1 => Encoding.Latin1,
                _ => null
            };
        }

        return new EditorConfigSettings(
            EndOfLine: eol,
            IndentStyle: indentStyle,
            IndentSize: indentSize,
            TabWidth: tabWidth,
            InsertFinalNewline: insertFinalNewline,
            TrimTrailingWhitespace: trimTrailingWhitespace,
            Charset: charset
        );
    }
}
