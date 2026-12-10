using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Persists machine-local ownership state (<c>Active</c>, <c>Transferring</c>, <c>Standby</c>)
/// in <c>config/handoff-state.json</c> using the canonical camelCase JSON contract shared with
/// external AOT consumers (<c>NightCodeForge.Installer</c>).
/// </summary>
public sealed class FileInstanceOwnershipStore : IInstanceOwnershipStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly ILogger<FileInstanceOwnershipStore> _logger;
    private InstanceOwnershipRecord _cachedRecord;
    private DateTime? _lastWriteUtc;
    private long? _lastFileLength;
    private bool _lastExisted;

    [ActivatorUtilitiesConstructor]
    public FileInstanceOwnershipStore(
        IHostEnvironment hostEnvironment,
        ILogger<FileInstanceOwnershipStore> logger)
        : this(
            (hostEnvironment ?? throw new ArgumentNullException(nameof(hostEnvironment))).ContentRootPath,
            logger)
    {
    }

    public FileInstanceOwnershipStore(string contentRootPath, ILogger<FileInstanceOwnershipStore> logger)
    {
        if (string.IsNullOrWhiteSpace(contentRootPath))
        {
            throw new ArgumentException("Content root path cannot be empty.", nameof(contentRootPath));
        }

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        FilePath = Path.Combine(contentRootPath, HandoffConstants.ConfigDirectoryName, HandoffConstants.HandoffStateFileName);
        _cachedRecord = LoadCore();
    }

    public FileInstanceOwnershipStore(string contentRootPath)
        : this(contentRootPath, NullLogger<FileInstanceOwnershipStore>.Instance)
    {
    }

    public string FilePath { get; }

    public event Action<InstanceOwnershipRecord>? OwnershipChanged;

    public InstanceOwnershipRecord GetCurrent()
    {
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            return _cachedRecord with { };
        }
    }

    public bool IsStandby => GetCurrent().State == InstanceOwnershipState.Standby;

    public void Save(InstanceOwnershipRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        InstanceOwnershipRecord snapshot;
        bool changed;

        lock (_gate)
        {
            var normalized = Normalize(record);
            changed = !Equals(_cachedRecord, normalized);
            WriteRecordAtomically(normalized);
            _cachedRecord = normalized;
            UpdateDiskStamp();
            snapshot = normalized with { };
        }

        if (changed)
        {
            OwnershipChanged?.Invoke(snapshot);
        }
    }

    public InstanceOwnershipRecord TransitionToTransferring(Guid bundleId, string? targetPeerLabel, string? sourceMachineName)
    {
        var record = new InstanceOwnershipRecord
        {
            State = InstanceOwnershipState.Transferring,
            BundleId = bundleId,
            TargetPeerLabel = string.IsNullOrWhiteSpace(targetPeerLabel) ? null : targetPeerLabel.Trim(),
            SourceMachineName = string.IsNullOrWhiteSpace(sourceMachineName) ? Environment.MachineName : sourceMachineName.Trim()
        };
        Save(record);
        return record;
    }

    public InstanceOwnershipRecord TransitionToStandby(Guid bundleId, DateTimeOffset handedOffAtUtc, string? targetPeerLabel, string? sourceMachineName)
    {
        var record = new InstanceOwnershipRecord
        {
            State = InstanceOwnershipState.Standby,
            HandedOffAtUtc = handedOffAtUtc,
            BundleId = bundleId,
            TargetPeerLabel = string.IsNullOrWhiteSpace(targetPeerLabel) ? null : targetPeerLabel.Trim(),
            SourceMachineName = string.IsNullOrWhiteSpace(sourceMachineName) ? Environment.MachineName : sourceMachineName.Trim()
        };
        Save(record);
        return record;
    }

    public InstanceOwnershipRecord ReclaimOwnership()
    {
        var record = InstanceOwnershipRecord.CreateActive();
        Save(record);
        return record;
    }

    private void RefreshCacheIfChangedOnDisk()
    {
        var info = new FileInfo(FilePath);
        var exists = info.Exists;
        DateTime? writeUtc = exists ? info.LastWriteTimeUtc : null;
        long? fileLength = exists ? info.Length : null;

        if (exists == _lastExisted && writeUtc == _lastWriteUtc && fileLength == _lastFileLength)
        {
            return;
        }

        _cachedRecord = LoadCore();
    }

    private InstanceOwnershipRecord LoadCore()
    {
        if (!File.Exists(FilePath))
        {
            _lastExisted = false;
            _lastWriteUtc = null;
            _lastFileLength = null;
            return InstanceOwnershipRecord.CreateActive();
        }

        try
        {
            var json = File.ReadAllText(FilePath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new HandoffConfigurationException(
                    FilePath,
                    $"Instance ownership file '{FilePath}' is empty.");
            }

            var parsed = JsonSerializer.Deserialize<InstanceOwnershipRecord>(json, JsonOptions);
            if (parsed == null)
            {
                throw new HandoffConfigurationException(
                    FilePath,
                    $"Instance ownership file '{FilePath}' could not be deserialized.");
            }

            UpdateDiskStamp();
            return Normalize(parsed);
        }
        catch (HandoffConfigurationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Failed to read instance ownership file at '{FilePath}'.", FilePath);
            throw new HandoffConfigurationException(
                FilePath,
                $"Failed to load instance ownership state from '{FilePath}': {ex.Message}",
                ex);
        }
    }

    private void WriteRecordAtomically(InstanceOwnershipRecord record)
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(record, JsonOptions);
        var tempPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, FilePath, overwrite: true);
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
                    _logger.LogDebug(ex, "Failed to remove temporary ownership file '{TempPath}'.", tempPath);
                }
            }
        }
    }

    private void UpdateDiskStamp()
    {
        var info = new FileInfo(FilePath);
        _lastExisted = info.Exists;
        _lastWriteUtc = _lastExisted ? info.LastWriteTimeUtc : null;
        _lastFileLength = _lastExisted ? info.Length : null;
    }

    private static InstanceOwnershipRecord Normalize(InstanceOwnershipRecord record) => record.State switch
    {
        InstanceOwnershipState.Active => InstanceOwnershipRecord.CreateActive(),
        _ => record with
        {
            TargetPeerLabel = string.IsNullOrWhiteSpace(record.TargetPeerLabel) ? null : record.TargetPeerLabel.Trim(),
            SourceMachineName = string.IsNullOrWhiteSpace(record.SourceMachineName) ? null : record.SourceMachineName.Trim()
        }
    };
}
