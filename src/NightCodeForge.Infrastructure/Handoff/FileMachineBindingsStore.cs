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
/// Persists machine-local workspace bindings and <see cref="MachineRoutingTargetOverride"/>
/// in <c>config/machine-bindings.json</c> using atomic temp-file writes.
/// </summary>
public sealed class FileMachineBindingsStore : IMachineBindingsStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly ILogger<FileMachineBindingsStore> _logger;
    private MachineBindingsDocument _cachedDocument;
    private DateTime? _lastWriteUtc;
    private long? _lastFileLength;
    private bool _lastExisted;

    [ActivatorUtilitiesConstructor]
    public FileMachineBindingsStore(
        IHostEnvironment hostEnvironment,
        ILogger<FileMachineBindingsStore> logger)
        : this(
            (hostEnvironment ?? throw new ArgumentNullException(nameof(hostEnvironment))).ContentRootPath,
            logger)
    {
    }

    public FileMachineBindingsStore(string contentRootPath, ILogger<FileMachineBindingsStore> logger)
    {
        if (string.IsNullOrWhiteSpace(contentRootPath))
        {
            throw new ArgumentException("Content root path cannot be empty.", nameof(contentRootPath));
        }

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        FilePath = Path.Combine(contentRootPath, HandoffConstants.ConfigDirectoryName, HandoffConstants.MachineBindingsFileName);
        _cachedDocument = LoadCore();
    }

    public FileMachineBindingsStore(string contentRootPath)
        : this(contentRootPath, NullLogger<FileMachineBindingsStore>.Instance)
    {
    }

    public string FilePath { get; }

    public MachineRoutingTargetOverride CurrentOverride
    {
        get
        {
            lock (_gate)
            {
                RefreshCacheIfChangedOnDisk();
                return _cachedDocument.RoutingTargetOverride;
            }
        }
    }

    public event Action<MachineRoutingTargetOverride>? RoutingOverrideChanged;
    public event Action<MachineBindingsDocument>? BindingsChanged;

    public MachineBindingsDocument Load()
    {
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            return CloneDocument(_cachedDocument);
        }
    }

    public void Save(MachineBindingsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) saved;
        lock (_gate)
        {
            saved = SaveLocked(document);
        }

        NotifyAfterSave(saved.Snapshot, saved.ChangedOverride);
    }

    public WorkspaceMachineBinding? GetWorkspaceBinding(Guid workspaceUid)
    {
        if (workspaceUid == Guid.Empty)
        {
            return null;
        }

        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            return _cachedDocument.Workspaces.TryGetValue(workspaceUid, out var binding)
                ? binding with { }
                : null;
        }
    }

    public void UpsertWorkspaceBinding(Guid workspaceUid, WorkspaceMachineBinding binding)
    {
        if (workspaceUid == Guid.Empty)
        {
            throw new ArgumentException("Workspace Uid cannot be empty.", nameof(workspaceUid));
        }

        ArgumentNullException.ThrowIfNull(binding);

        (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) saved;
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            var updated = CloneDocument(_cachedDocument);
            updated.Workspaces[workspaceUid] = binding with { };
            saved = SaveLocked(updated);
        }

        NotifyAfterSave(saved.Snapshot, saved.ChangedOverride);
    }

    public void RemoveWorkspaceBinding(Guid workspaceUid)
    {
        if (workspaceUid == Guid.Empty)
        {
            return;
        }

        (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) saved;
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            if (!_cachedDocument.Workspaces.ContainsKey(workspaceUid))
            {
                return;
            }

            var updated = CloneDocument(_cachedDocument);
            updated.Workspaces.Remove(workspaceUid);
            saved = SaveLocked(updated);
        }

        NotifyAfterSave(saved.Snapshot, saved.ChangedOverride);
    }

    public string? GetSandboxReferencePath(Guid refMountUid)
    {
        if (refMountUid == Guid.Empty)
        {
            return null;
        }

        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            return _cachedDocument.SandboxReferencePaths.TryGetValue(refMountUid, out var hostPath) &&
                   !string.IsNullOrWhiteSpace(hostPath)
                ? hostPath
                : null;
        }
    }

    public void UpsertSandboxReferencePath(Guid refMountUid, string hostPath)
    {
        if (refMountUid == Guid.Empty)
        {
            throw new ArgumentException("Reference mount Uid cannot be empty.", nameof(refMountUid));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(hostPath);
        var trimmedPath = hostPath.Trim();

        (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) saved;
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            var updated = CloneDocument(_cachedDocument);
            updated.SandboxReferencePaths[refMountUid] = trimmedPath;
            saved = SaveLocked(updated);
        }

        NotifyAfterSave(saved.Snapshot, saved.ChangedOverride);
    }

    public void RemoveSandboxReferencePath(Guid refMountUid)
    {
        if (refMountUid == Guid.Empty)
        {
            return;
        }

        (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) saved;
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            if (!_cachedDocument.SandboxReferencePaths.ContainsKey(refMountUid))
            {
                return;
            }

            var updated = CloneDocument(_cachedDocument);
            updated.SandboxReferencePaths.Remove(refMountUid);
            saved = SaveLocked(updated);
        }

        NotifyAfterSave(saved.Snapshot, saved.ChangedOverride);
    }

    public void SetRoutingTargetOverride(MachineRoutingTargetOverride routingTargetOverride)
    {
        (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) saved;
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            if (_cachedDocument.RoutingTargetOverride == routingTargetOverride)
            {
                return;
            }

            var updated = CloneDocument(_cachedDocument) with
            {
                RoutingTargetOverride = routingTargetOverride
            };
            saved = SaveLocked(updated);
        }

        NotifyAfterSave(saved.Snapshot, saved.ChangedOverride);
    }

    public void SetDefaultRepositoryRoot(string? defaultRepositoryRoot)
    {
        (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) saved;
        lock (_gate)
        {
            RefreshCacheIfChangedOnDisk();
            var normalizedRoot = string.IsNullOrWhiteSpace(defaultRepositoryRoot)
                ? null
                : defaultRepositoryRoot.Trim();
            if (string.Equals(_cachedDocument.DefaultRepositoryRoot, normalizedRoot, StringComparison.Ordinal))
            {
                return;
            }

            var updated = CloneDocument(_cachedDocument) with
            {
                DefaultRepositoryRoot = normalizedRoot
            };
            saved = SaveLocked(updated);
        }

        NotifyAfterSave(saved.Snapshot, saved.ChangedOverride);
    }

    private (MachineBindingsDocument Snapshot, MachineRoutingTargetOverride? ChangedOverride) SaveLocked(MachineBindingsDocument document)
    {
        var previousOverride = _cachedDocument.RoutingTargetOverride;
        var normalized = NormalizeDocument(document);
        WriteDocumentAtomically(normalized);

        _cachedDocument = normalized;
        UpdateDiskStamp();
        var snapshot = CloneDocument(normalized);
        MachineRoutingTargetOverride? changedOverride = previousOverride != normalized.RoutingTargetOverride
            ? normalized.RoutingTargetOverride
            : null;
        return (snapshot, changedOverride);
    }

    private void NotifyAfterSave(MachineBindingsDocument snapshot, MachineRoutingTargetOverride? changedOverride)
    {
        BindingsChanged?.Invoke(snapshot);
        if (changedOverride.HasValue)
        {
            RoutingOverrideChanged?.Invoke(changedOverride.Value);
        }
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

        _cachedDocument = LoadCore();
    }

    private MachineBindingsDocument LoadCore()
    {
        if (!File.Exists(FilePath))
        {
            _lastExisted = false;
            _lastWriteUtc = null;
            _lastFileLength = null;
            return new MachineBindingsDocument();
        }

        try
        {
            var json = File.ReadAllText(FilePath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new HandoffConfigurationException(
                    FilePath,
                    $"Machine bindings file '{FilePath}' is empty.");
            }

            var parsed = JsonSerializer.Deserialize<MachineBindingsDocument>(json, JsonOptions);
            if (parsed == null)
            {
                throw new HandoffConfigurationException(
                    FilePath,
                    $"Machine bindings file '{FilePath}' could not be deserialized.");
            }

            var normalized = NormalizeDocument(parsed);
            UpdateDiskStamp();
            return normalized;
        }
        catch (HandoffConfigurationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Failed to read machine bindings file at '{FilePath}'.", FilePath);
            throw new HandoffConfigurationException(
                FilePath,
                $"Failed to load machine bindings from '{FilePath}': {ex.Message}",
                ex);
        }
    }

    private void WriteDocumentAtomically(MachineBindingsDocument document) =>
        AtomicJsonFileWriter.WriteAtomically(FilePath, document, JsonOptions, Utf8NoBom, _logger, "bindings");

    private void UpdateDiskStamp()
    {
        var info = new FileInfo(FilePath);
        _lastExisted = info.Exists;
        _lastWriteUtc = _lastExisted ? info.LastWriteTimeUtc : null;
        _lastFileLength = _lastExisted ? info.Length : null;
    }

    private static MachineBindingsDocument NormalizeDocument(MachineBindingsDocument document)
    {
        var workspaces = new Dictionary<Guid, WorkspaceMachineBinding>();
        if (document.Workspaces != null)
        {
            foreach (var (uid, binding) in document.Workspaces)
            {
                if (uid == Guid.Empty || binding == null)
                {
                    continue;
                }

                workspaces[uid] = binding with
                {
                    RepositoryPath = (binding.RepositoryPath ?? string.Empty).Trim(),
                    WslDistribution = string.IsNullOrWhiteSpace(binding.WslDistribution)
                        ? null
                        : binding.WslDistribution.Trim()
                };
            }
        }

        var sandboxReferencePaths = new Dictionary<Guid, string>();
        if (document.SandboxReferencePaths != null)
        {
            foreach (var (uid, hostPath) in document.SandboxReferencePaths)
            {
                if (uid == Guid.Empty || string.IsNullOrWhiteSpace(hostPath))
                {
                    continue;
                }

                sandboxReferencePaths[uid] = hostPath.Trim();
            }
        }

        return new MachineBindingsDocument
        {
            SchemaVersion = document.SchemaVersion <= 0 ? HandoffConstants.MachineBindingsSchemaVersion : document.SchemaVersion,
            DefaultRepositoryRoot = string.IsNullOrWhiteSpace(document.DefaultRepositoryRoot)
                ? null
                : document.DefaultRepositoryRoot.Trim(),
            RoutingTargetOverride = document.RoutingTargetOverride,
            Workspaces = workspaces,
            SandboxReferencePaths = sandboxReferencePaths
        };
    }

    private static MachineBindingsDocument CloneDocument(MachineBindingsDocument document)
    {
        var copy = new Dictionary<Guid, WorkspaceMachineBinding>(document.Workspaces.Count);
        foreach (var (uid, binding) in document.Workspaces)
        {
            copy[uid] = binding with { };
        }

        var refPathsCopy = new Dictionary<Guid, string>(document.SandboxReferencePaths.Count);
        foreach (var (uid, hostPath) in document.SandboxReferencePaths)
        {
            refPathsCopy[uid] = hostPath;
        }

        return document with
        {
            Workspaces = copy,
            SandboxReferencePaths = refPathsCopy
        };
    }
}
