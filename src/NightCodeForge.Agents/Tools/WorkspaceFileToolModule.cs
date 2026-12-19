using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Memory;
using NightCodeForge.Agents.Tools.EditorConfig;
using Pmad.AI.Vision;
using Pmad.AI.Vision.ImageSharp;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Agents.Tools;

/// <summary>
/// Composable tool module encapsulating workspace file operations (<c>read</c>, <c>write</c>, <c>edit</c>),
/// fuzzy indentation-tolerant matching, <see cref="ReadOutputFormatter"/> byte-budgeting, <c>.editorconfig</c>
/// formatting, and <see cref="ITaskMarkdownValidator"/> dependency-cycle validation.
/// </summary>
public sealed partial class WorkspaceFileToolModule : IAgentToolModule
{
    public const string MissingModuleInstanceMessage = IAgentToolModule.MissingBoundModuleInstanceMessage;
    public const string MissingEditParametersMessage = "Error: Edit failed: either 'edits' array or both 'old_text' and 'new_text' must be provided.";

    public static readonly HashSet<string> IndentationSignificantExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".py", ".yaml", ".yml", ".nim", ".pug", "makefile"
    };

    [GeneratedRegex(@"\r\n|\r|\n")]
    private static partial Regex NewlineRegex();

    private readonly int? _workspaceId;
    private readonly int? _taskId;
    private readonly string _workspaceRoot;
    private readonly bool _isReadOnly;
    private readonly int _maxReadFileBytes;
    private static readonly ImageSharpVisionImageNormalizer ImageNormalizer = new();

    private readonly bool _supportsVision;
    private readonly string _activeModelId;
    private readonly IMultimodalAttachmentQueue? _multimodalAttachmentQueue;
    private readonly IEditorConfigService _editorConfigService;
    private readonly IEditorConfigFileApplier _editorConfigFileApplier;
    private readonly ILogger _logger;
    private ITaskMarkdownValidator? _defaultTaskMarkdownValidator;
    private ITaskMarkdownValidator? _explicitTaskMarkdownValidator;
    private bool _hasExplicitTaskMarkdownValidator;

    public ISandboxPathResolver SandboxPathResolver { get; set; }

    /// <summary>
    /// Single seam invoked after every successful write/edit of an agent memory file
    /// (<c>/workspace/memory/*.md</c>, <c>.agents/memory/*.md</c>, <c>AGENTS.md</c>). Assigned by the composition root
    /// to record the write in the attribution ledger and emit the memory-updated notification.
    /// </summary>
    public Func<AgentMemoryWriteEvent, CancellationToken, Task>? MemoryWriteObserver { get; set; }

    public IServiceScopeFactory? ScopeFactory { get; set; }

    public bool SupportsVision => _supportsVision;

    public IMultimodalAttachmentQueue? MultimodalAttachmentQueue => _multimodalAttachmentQueue;

    public ITaskMarkdownValidator? TaskMarkdownValidator
    {
        get => _hasExplicitTaskMarkdownValidator ? _explicitTaskMarkdownValidator : _defaultTaskMarkdownValidator;
        set
        {
            _explicitTaskMarkdownValidator = value;
            _hasExplicitTaskMarkdownValidator = true;
        }
    }

    public int MaxReadFileBytes => _maxReadFileBytes;

    private bool IsEffectiveReadOnly => _isReadOnly || SandboxPathResolver?.Scope?.IsReadOnly == true;

    public WorkspaceFileToolModule(
        CanonicalToolScope scope,
        ISandboxPathResolver sandboxPathResolver,
        IEditorConfigService editorConfigService,
        IEditorConfigFileApplier editorConfigFileApplier,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(scope);
        SandboxPathResolver = sandboxPathResolver ?? throw new ArgumentNullException(nameof(sandboxPathResolver));
        _editorConfigService = editorConfigService ?? throw new ArgumentNullException(nameof(editorConfigService));
        _editorConfigFileApplier = editorConfigFileApplier ?? throw new ArgumentNullException(nameof(editorConfigFileApplier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _workspaceId = scope.WorkspaceId;
        _taskId = (scope.TaskId.HasValue && scope.TaskId.Value > 0) ? scope.TaskId.Value : null;
        _workspaceRoot = string.IsNullOrWhiteSpace(scope.WorkspaceRoot) ? string.Empty : scope.ResolveNormalizedWorkspaceRoot();
        _isReadOnly = scope.IsReadOnly;
        _supportsVision = scope.SupportsVision;
        _activeModelId = scope.ActiveModelId ?? string.Empty;
        _multimodalAttachmentQueue = scope.MultimodalAttachmentQueue;

        if (scope.MaxReadFileBytes.HasValue && scope.MaxReadFileBytes.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scope), scope.MaxReadFileBytes.Value, "MaxReadFileBytes must be greater than zero.");
        }

        _maxReadFileBytes = scope.MaxReadFileBytes ?? WorkflowDefaults.MaxReadFileBytes;
    }

    public WorkspaceFileToolModule(
        CanonicalToolScope scope,
        ISandboxPathResolver sandboxPathResolver,
        IEditorConfigService editorConfigService,
        IEditorConfigFileApplier editorConfigFileApplier,
        IServiceScopeFactory scopeFactory,
        ILogger logger)
        : this(scope, sandboxPathResolver, editorConfigService, editorConfigFileApplier, logger)
    {
        ScopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    }

    public void ConfigureDefaultTaskMarkdownValidator(ITaskMarkdownValidator? defaultValidator, IServiceScopeFactory? scopeFactory)
    {
        _defaultTaskMarkdownValidator = defaultValidator;
        if (scopeFactory != null)
        {
            ScopeFactory = scopeFactory;
        }
    }

    public IReadOnlyList<AIFunction> CreateFunctions() => CreateFunctions(this, _maxReadFileBytes);

    public static IReadOnlyList<AIFunction> CreateFunctions(WorkspaceFileToolModule? module, int maxReadFileBytes)
    {
        int capKb = maxReadFileBytes / 1024;
        return
        [
            AIFunctionFactory.Create(
                async ([Description("Workspace-relative path to read")] string path,
                 [Description("1-indexed start line offset")] int? offset = null,
                 [Description("Maximum lines to read")] int? limit = null,
                 CancellationToken ct = default) =>
                {
                    if (module == null)
                    {
                        throw new InvalidOperationException(MissingModuleInstanceMessage);
                    }

                    try
                    {
                        return await module.ReadAsync(path, offset, limit, ct);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException
                                               or ModelVisionNotSupportedException
                                               or AttachmentTargetNotFoundException
                                               or AttachmentConversionException)
                    {
                        return $"Error: {ex.Message}";
                    }
                },
                CanonicalToolNames.Read,
                $"Reads a file with line numbers and optional line-based pagination (Output is capped to {capKb} KB to avoid overflowing context; use offset and limit for large files), or inspects a supported image file (.png, .jpg, .jpeg, .webp, .gif) when using a vision-capable model."),

            AIFunctionFactory.Create(
                async ([Description("Workspace-relative path to write")] string path,
                       [Description("Full file content")] string content,
                       CancellationToken ct = default) =>
                {
                    if (module == null)
                    {
                        throw new InvalidOperationException(MissingModuleInstanceMessage);
                    }

                    try
                    {
                        return await module.WriteAsync(path, content, ct);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
                    {
                        return $"Error: {ex.Message}";
                    }
                },
                CanonicalToolNames.Write,
                "Creates or overwrites a workspace file."),

            AIFunctionFactory.Create(
                async ([Description("Workspace-relative path to edit")] string path,
                       [Description("One or more disjoint edits applied in order; each chunk provides oldText (or old_text), newText (or new_text), and optional replaceAll (or replace_all)")] IReadOnlyList<EditChunk>? edits = null,
                       [Description("Shortcut for a single edit: exact character sequence to be replaced")] string? old_text = null,
                       [Description("Shortcut for a single edit: replacement character sequence")] string? new_text = null,
                       [Description("When true, replaces all occurrences of old_text")] bool replace_all = false,
                       CancellationToken ct = default) =>
                {
                    if (module == null)
                    {
                        throw new InvalidOperationException(MissingModuleInstanceMessage);
                    }

                    try
                    {
                        if (edits is { Count: > 0 } && edits.Any(c => !string.IsNullOrEmpty(c.OldText) || !string.IsNullOrEmpty(c.NewText)))
                        {
                            var effectiveEdits = replace_all
                                ? edits.Select(e => e.ReplaceAll ? e : e with { ReplaceAll = true }).ToList()
                                : edits;
                            return await module.EditAsync(path, effectiveEdits, ct);
                        }

                        if (old_text != null && new_text != null)
                        {
                            return await module.EditAsync(path, old_text, new_text, replace_all, ct);
                        }

                        return MissingEditParametersMessage;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
                    {
                        return $"Error: {ex.Message}";
                    }
                },
                CanonicalToolNames.Edit,
                "Replaces exact text snippets in a workspace file. Use 'edits' for one or several disjoint replacements in a single call, or 'replace_all' to replace all occurrences.")
        ];
    }

    public string ResolveFullPath(string path, bool forWrite = false) =>
        SandboxPathResolver.ResolveHostPath(path, forWrite);

    public async Task<string> ReadAsync(string path, int? offset = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        string fullPath;
        try
        {
            fullPath = SandboxPathResolver.ResolveHostPath(path, forWrite: false);
        }
        catch (UnauthorizedAccessException ex) when (!Core.Interfaces.SandboxPathResolver.IsAttachmentsPathOrReference(
            path,
            SandboxPathResolver?.MountTable,
            SandboxPathResolver?.Scope?.DefaultWorkingDirectory))
        {
            return $"Error: {ex.Message}";
        }

        var requestedExtension = Path.GetExtension(path);
        if (!_supportsVision && AttachmentConstants.ImageExtensions.Contains(requestedExtension))
        {
            throw new ModelVisionNotSupportedException(_activeModelId, path);
        }

        var readPath = await ValidateAndResolveAttachmentReadPathAsync(path, fullPath, cancellationToken);

        var extension = Path.GetExtension(readPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = Path.GetExtension(path);
        }

        if (AttachmentConstants.ImageExtensions.Contains(extension))
        {
            return await ReadImageAsync(path, readPath, cancellationToken);
        }

        if (!File.Exists(readPath))
        {
            _logger.LogWarning("CanonicalTools.read: File not found '{Path}' (resolved: '{FullPath}')", path, readPath);
            return $"Error: File not found: '{path}'";
        }

        var fileBytes = GetEffectiveFileLength(readPath);
        if (BinaryContentDetector.IsKnownNonImageBinaryExtension(extension))
        {
            _logger.LogWarning(
                "CanonicalTools.read: Blocked binary file read for '{Path}' ({FileBytes} bytes, known binary format '{Extension}').",
                path, fileBytes, extension);
            return BinaryContentDetector.FormatBinaryFileNotice(path, fileBytes, extension, BinaryDetectionReason.None);
        }

        var prefixInspection = await BinaryContentDetector.InspectFilePrefixAsync(
            readPath,
            BinaryContentDetector.DefaultRawByteSampleSize,
            cancellationToken);
        if (prefixInspection.IsBinary)
        {
            _logger.LogWarning(
                "CanonicalTools.read: Blocked binary file read for '{Path}' ({FileBytes} bytes, signal: {Reason}).",
                path, fileBytes, prefixInspection.Reason);
            return BinaryContentDetector.FormatBinaryFileNotice(path, fileBytes, knownExtension: null, prefixInspection.Reason);
        }

        var lines = await File.ReadAllLinesAsync(readPath, cancellationToken);
        int startLine = Math.Max(1, offset ?? 1);
        int startIndex = startLine - 1;

        if (startIndex >= lines.Length)
        {
            return $"[File has {lines.Length} lines. Requested offset {startLine} is beyond end of file.]";
        }

        int count = limit.HasValue ? Math.Max(1, limit.Value) : lines.Length - startIndex;
        var selectedLines = lines.Skip(startIndex).Take(count).ToList();

        var sliceInspection = InspectSelectedLinesForBinary(selectedLines, startLine, _maxReadFileBytes);
        if (sliceInspection.IsBinary)
        {
            _logger.LogWarning(
                "CanonicalTools.read: Blocked binary content in paginated read for '{Path}' at line {StartLine} ({FileBytes} bytes, signal: {Reason}).",
                path, startLine, fileBytes, sliceInspection.Reason);
            return BinaryContentDetector.FormatBinaryFileNotice(path, fileBytes, knownExtension: null, sliceInspection.Reason);
        }

        return ReadOutputFormatter.FormatCapped(selectedLines, startLine, lines.Length, _maxReadFileBytes);
    }

    private static BinaryContentInspectionResult InspectSelectedLinesForBinary(
        IReadOnlyList<string> selectedLines,
        int startLine,
        int maxBytes)
    {
        const int lineNumberPaddingWidth = 5;
        const int linePrefixSeparatorLength = 3; // " | "
        const int lineFeedByteCount = 1;

        if (selectedLines.Count == 0)
        {
            return BinaryContentDetector.InspectText(string.Empty);
        }

        var sb = new StringBuilder();
        var formattedByteBudget = 0;

        for (int i = 0; i < selectedLines.Count; i++)
        {
            var line = selectedLines[i];
            var lineNum = startLine + i;
            var lineNumDigits = lineNum.ToString(CultureInfo.InvariantCulture).Length;
            var linePrefixBytes = Math.Max(lineNumberPaddingWidth, lineNumDigits) + linePrefixSeparatorLength;
            var lineFormattedBytes = linePrefixBytes + Encoding.UTF8.GetByteCount(line) + lineFeedByteCount;

            if (formattedByteBudget + lineFormattedBytes > maxBytes)
            {
                if (i == 0)
                {
                    sb.Append(ReadOutputFormatter.TruncateStringToUtf8ByteCount(line, maxBytes));
                }

                break;
            }

            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(line);
            formattedByteBudget += lineFormattedBytes;
        }

        return BinaryContentDetector.InspectTextWindow(sb.ToString(), maxBytes);
    }

    private static long GetEffectiveFileLength(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget != null &&
            info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo targetInfo &&
            targetInfo.Exists)
        {
            return targetInfo.Length;
        }

        return info.Length;
    }

    internal async Task<string?> TryResolveReadableImageHostPathAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var fullPath = SandboxPathResolver.ResolveHostPath(path, forWrite: false);
            var resolved = await ValidateAndResolveAttachmentReadPathAsync(path, fullPath, cancellationToken);
            return !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? resolved : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or AttachmentTargetNotFoundException or IOException)
        {
            _logger.LogWarning(ex, "Could not resolve visual attachment path '{Path}' on host filesystem.", path);
            return null;
        }
    }

    private async Task<string> ReadImageAsync(string requestedPath, string hostPath, CancellationToken cancellationToken)
    {
        if (!_supportsVision)
        {
            throw new ModelVisionNotSupportedException(_activeModelId, requestedPath);
        }

        if (!File.Exists(hostPath))
        {
            _logger.LogWarning("CanonicalTools.read: Image file not found '{Path}' (resolved: '{FullPath}')", requestedPath, hostPath);
            return $"Error: File not found: '{requestedPath}'";
        }

        NormalizedVisionImage normalized;
        try
        {
            normalized = await ImageNormalizer.LoadAndNormalizeAsync(hostPath, requestedPath, cancellationToken);
        }
        catch (VisionImageException ex)
        {
            throw new AttachmentConversionException(ex.SourcePath, ex.Message, ex);
        }

        if (_multimodalAttachmentQueue == null)
        {
            throw new InvalidOperationException(
                $"Vision is enabled for '{requestedPath}' but no {nameof(IMultimodalAttachmentQueue)} is configured for this session.");
        }

        var callId = FunctionInvokingChatClient.CurrentContext?.CallContent?.CallId;
        _multimodalAttachmentQueue.Stage(normalized.ToStagedVisualContent(requestedPath, callId));

        return VisionConstants.FormatReadImageToolResult(
            requestedPath,
            normalized.WidthPx,
            normalized.HeightPx,
            normalized.MediaType,
            normalized.EstimatedTokens);
    }

    private async Task<string> ValidateAndResolveAttachmentReadPathAsync(
        string requestedPath,
        string resolvedFullPath,
        CancellationToken cancellationToken)
    {
        if (!TryResolveAttachmentsRoot(requestedPath, resolvedFullPath, out var attachmentsRoot, out var relativeAttachmentPath))
        {
            return resolvedFullPath;
        }

        var manifestEntry = await TryFindManifestEntryAsync(attachmentsRoot, relativeAttachmentPath, cancellationToken);
        var dbAttachment = manifestEntry == null
            ? await TryFindDatabaseAttachmentAsync(relativeAttachmentPath, cancellationToken)
            : null;

        var primaryRelativePath = manifestEntry?.RelativePath ?? dbAttachment?.RelativePath;
        var primaryAttachmentPath = !string.IsNullOrWhiteSpace(primaryRelativePath)
            ? Path.Combine(attachmentsRoot, primaryRelativePath.Replace('/', Path.DirectorySeparatorChar))
            : resolvedFullPath;

        var fileInfo = new FileInfo(resolvedFullPath);
        var primaryFileInfo = string.Equals(
            NormalizePathForComparison(primaryAttachmentPath),
            NormalizePathForComparison(resolvedFullPath),
            StringComparison.OrdinalIgnoreCase)
            ? fileInfo
            : new FileInfo(primaryAttachmentPath);
        var linkTarget = !string.IsNullOrWhiteSpace(fileInfo.LinkTarget)
            ? fileInfo.LinkTarget
            : primaryFileInfo.LinkTarget;

        var isRegisteredSymlink = manifestEntry?.IsSymlink ?? dbAttachment?.IsSymlink;
        var registeredSourceRef = manifestEntry?.SourceRef ?? dbAttachment?.SourceRef;
        var registeredAttachmentId = manifestEntry?.Id ?? dbAttachment?.Id;
        var isPrimaryRelativeMatch = manifestEntry != null
            ? string.Equals(NormalizeSlash(manifestEntry.RelativePath), NormalizeSlash(relativeAttachmentPath), StringComparison.OrdinalIgnoreCase)
            : (dbAttachment != null && string.Equals(NormalizeSlash(dbAttachment.RelativePath), NormalizeSlash(relativeAttachmentPath), StringComparison.OrdinalIgnoreCase));

        bool mustValidateSymlink =
            !string.IsNullOrWhiteSpace(linkTarget) ||
            isRegisteredSymlink == true;

        if (!mustValidateSymlink)
        {
            return resolvedFullPath;
        }

        if (!IsPathInsideDirectory(resolvedFullPath, attachmentsRoot) ||
            !IsPathInsideDirectory(primaryAttachmentPath, attachmentsRoot))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Symlinked attachment '{requestedPath}' resolves outside '{attachmentsRoot}'.");
        }

        var linkDirectory = !string.IsNullOrWhiteSpace(fileInfo.LinkTarget)
            ? Path.GetDirectoryName(resolvedFullPath)
            : Path.GetDirectoryName(primaryAttachmentPath);
        var linkReferencePath = !string.IsNullOrWhiteSpace(fileInfo.LinkTarget)
            ? resolvedFullPath
            : primaryAttachmentPath;

        var rawTargetRef = !string.IsNullOrWhiteSpace(registeredSourceRef)
            ? registeredSourceRef
            : linkTarget!;

        var hostTargetPath = ResolveHostReadableSymlinkTarget(
            rawTargetRef,
            linkTarget,
            linkDirectory,
            linkReferencePath);

        if (!string.IsNullOrWhiteSpace(linkTarget))
        {
            // Validate host target readability first so dangling symlinks always report AttachmentTargetNotFoundException.
            VerifyHostTargetReadable(hostTargetPath, rawTargetRef, registeredAttachmentId);

            if ((manifestEntry == null && dbAttachment == null) ||
                isRegisteredSymlink == false ||
                string.IsNullOrWhiteSpace(registeredSourceRef))
            {
                throw new AttachmentTargetNotFoundException(
                    linkTarget,
                    $"Attachment '{requestedPath}' is an unregistered or unexpected symbolic link pointing to '{linkTarget}'.");
            }

            if (!AreEquivalentTargetPaths(linkTarget, registeredSourceRef, linkDirectory))
            {
                throw new AttachmentTargetNotFoundException(
                    registeredSourceRef,
                    $"Symbolic link target '{linkTarget}' for '{requestedPath}' does not match registered SourceRef '{registeredSourceRef}'.");
            }
        }
        else
        {
            VerifyHostTargetReadable(hostTargetPath, rawTargetRef, registeredAttachmentId);
        }

        if ((isPrimaryRelativeMatch || (manifestEntry == null && dbAttachment == null)) &&
            !string.IsNullOrWhiteSpace(hostTargetPath) &&
            File.Exists(hostTargetPath))
        {
            return hostTargetPath;
        }

        return resolvedFullPath;
    }

    private bool TryResolveAttachmentsRoot(
        string requestedPath,
        string resolvedFullPath,
        out string attachmentsRoot,
        out string relativeAttachmentPath)
    {
        attachmentsRoot = string.Empty;
        relativeAttachmentPath = string.Empty;

        var normResolved = NormalizePathForComparison(resolvedFullPath);
        var attachEntry = SandboxPathResolver?.MountTable?.Entries.FirstOrDefault(e =>
            string.Equals(e.VirtualMountPath, AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase));

        if (attachEntry != null && !string.IsNullOrWhiteSpace(attachEntry.HostDirectoryPath))
        {
            var normAttachHost = NormalizePathForComparison(attachEntry.HostDirectoryPath);
            if (!string.IsNullOrEmpty(normAttachHost) &&
                normResolved.StartsWith(normAttachHost + "/", StringComparison.OrdinalIgnoreCase))
            {
                attachmentsRoot = attachEntry.HostDirectoryPath;
                relativeAttachmentPath = normResolved[(normAttachHost.Length + 1)..];
                return true;
            }
        }

        var reqNorm = NormalizeSlash(requestedPath).Trim();
        while (reqNorm.StartsWith("./", StringComparison.Ordinal))
        {
            reqNorm = reqNorm[2..].TrimStart('/');
        }
        if (reqNorm.StartsWith("workspace/attachments/", StringComparison.OrdinalIgnoreCase))
        {
            reqNorm = "/" + reqNorm;
        }

        if (reqNorm.StartsWith(AttachmentConstants.VirtualAttachmentsMountPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            var rel = reqNorm[(AttachmentConstants.VirtualAttachmentsMountPath.Length + 1)..];
            var suffix = "/" + rel;
            if (normResolved.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && normResolved.Length > suffix.Length)
            {
                attachmentsRoot = normResolved[..^suffix.Length];
                relativeAttachmentPath = rel;
                return true;
            }
        }

        const string wksMarker = ".nightcodeforge/wks/";
        var wksIdx = normResolved.IndexOf(wksMarker, StringComparison.OrdinalIgnoreCase);
        if (wksIdx >= 0)
        {
            var afterWks = normResolved[(wksIdx + wksMarker.Length)..];
            var slashIdx = afterWks.IndexOf('/');
            if (slashIdx > 0)
            {
                var afterId = afterWks[(slashIdx + 1)..];
                var attachPrefix = AttachmentConstants.AttachmentsDirectoryName + "/";
                if (afterId.StartsWith(attachPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var rel = afterId[attachPrefix.Length..];
                    var suffix = "/" + rel;
                    if (normResolved.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && normResolved.Length > suffix.Length)
                    {
                        attachmentsRoot = normResolved[..^suffix.Length];
                        relativeAttachmentPath = rel;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static async Task<AttachmentManifestEntry?> TryFindManifestEntryAsync(
        string attachmentsRoot,
        string relativeAttachmentPath,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(attachmentsRoot, AttachmentConstants.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(manifestPath, cancellationToken);
            var manifest = JsonSerializer.Deserialize<AttachmentManifest>(json);
            if (manifest?.Attachments == null)
            {
                return null;
            }

            var normRel = NormalizeSlash(relativeAttachmentPath);
            return manifest.Attachments.FirstOrDefault(a =>
                string.Equals(NormalizeSlash(a.RelativePath), normRel, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(a.MarkdownPath) &&
                 string.Equals(NormalizeSlash(a.MarkdownPath), normRel, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<TaskAttachment?> TryFindDatabaseAttachmentAsync(
        string relativeAttachmentPath,
        CancellationToken cancellationToken)
    {
        if (ScopeFactory == null || !_workspaceId.HasValue)
        {
            return null;
        }

        await using var scope = ScopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetService<ITaskAttachmentRepository>();
        if (repo == null)
        {
            return null;
        }

        var attachments = await repo.GetByWorkspaceIdAsync(_workspaceId.Value, cancellationToken);
        var normRel = NormalizeSlash(relativeAttachmentPath);
        return attachments.FirstOrDefault(a =>
            string.Equals(NormalizeSlash(a.RelativePath), normRel, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(a.MarkdownPath) &&
             string.Equals(NormalizeSlash(a.MarkdownPath), normRel, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? ResolveHostReadableSymlinkTarget(
        string rawTargetRef,
        string? linkTarget,
        string? linkDirectory,
        string resolvedFullPath)
    {
        var candidate = !string.IsNullOrWhiteSpace(linkTarget) ? linkTarget : rawTargetRef;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (!Path.IsPathRooted(candidate) && !string.IsNullOrWhiteSpace(linkDirectory) && !candidate.StartsWith('/'))
        {
            return Path.GetFullPath(Path.Combine(linkDirectory, candidate));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            TryConvertMntDriveToWindowsPath(candidate, out var windowsDrivePath))
        {
            return windowsDrivePath;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            TryConvertMntDriveToWindowsPath(rawTargetRef, out var refWindowsPath))
        {
            return refWindowsPath;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            resolvedFullPath.StartsWith(@"\\", StringComparison.Ordinal) &&
            TryMapPosixPathToUncRoot(resolvedFullPath, candidate, out var uncTargetPath))
        {
            return uncTargetPath;
        }

        if (File.Exists(candidate))
        {
            return candidate;
        }

        if (!string.IsNullOrWhiteSpace(rawTargetRef) &&
            !string.Equals(rawTargetRef, candidate, StringComparison.OrdinalIgnoreCase))
        {
            if (!Path.IsPathRooted(rawTargetRef) && !string.IsNullOrWhiteSpace(linkDirectory) && !rawTargetRef.StartsWith('/'))
            {
                return Path.GetFullPath(Path.Combine(linkDirectory, rawTargetRef));
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                resolvedFullPath.StartsWith(@"\\", StringComparison.Ordinal) &&
                TryMapPosixPathToUncRoot(resolvedFullPath, rawTargetRef, out var rawUncTargetPath))
            {
                return rawUncTargetPath;
            }

            return rawTargetRef;
        }

        return candidate;
    }

    private static bool TryMapPosixPathToUncRoot(string uncReferencePath, string posixPath, out string uncTargetPath)
    {
        uncTargetPath = string.Empty;
        if (!posixPath.StartsWith('/') || !uncReferencePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        // Extract \\server\share prefix (e.g., \\wsl.localhost\Ubuntu)
        var afterLeading = uncReferencePath.AsSpan(2);
        var serverSep = afterLeading.IndexOfAny('\\', '/');
        if (serverSep <= 0)
        {
            return false;
        }

        var afterServer = afterLeading[(serverSep + 1)..];
        var shareSep = afterServer.IndexOfAny('\\', '/');
        var prefixLen = shareSep >= 0 ? 2 + serverSep + 1 + shareSep : uncReferencePath.Length;
        var uncRoot = uncReferencePath[..prefixLen];
        var relativeWin = posixPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        uncTargetPath = string.IsNullOrEmpty(relativeWin) ? uncRoot : Path.Combine(uncRoot, relativeWin);
        return true;
    }

    private static void VerifyHostTargetReadable(
        string? hostTargetPath,
        string rawTargetRef,
        int? attachmentId)
    {
        if (string.IsNullOrWhiteSpace(hostTargetPath) || !File.Exists(hostTargetPath))
        {
            throw CreateTargetNotFoundException(attachmentId, rawTargetRef);
        }

        try
        {
            using var stream = new FileStream(
                hostTargetPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            throw new AttachmentTargetNotFoundException(
                rawTargetRef,
                $"Attachment host target '{rawTargetRef}' does not exist or is unreadable.",
                ex);
        }
    }

    private static AttachmentTargetNotFoundException CreateTargetNotFoundException(int? attachmentId, string targetRef) =>
        attachmentId.HasValue
            ? new AttachmentTargetNotFoundException(
                attachmentId.Value,
                targetRef,
                $"Attachment #{attachmentId.Value} target '{targetRef}' does not exist or is unreadable.")
            : new AttachmentTargetNotFoundException(targetRef);

    private static bool AreEquivalentTargetPaths(string linkTarget, string sourceRef, string? linkDirectory)
    {
        var effectiveLink = linkTarget;
        if (!Path.IsPathRooted(effectiveLink) && !effectiveLink.StartsWith('/') && !string.IsNullOrWhiteSpace(linkDirectory))
        {
            effectiveLink = Path.GetFullPath(Path.Combine(linkDirectory, effectiveLink));
        }

        var normLink = NormalizeSlash(effectiveLink).TrimEnd('/');
        var normSource = NormalizeSlash(sourceRef).TrimEnd('/');
        if (string.Equals(normLink, normSource, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var wslLink = VirtualMountEntry.ToDefaultWslPath(effectiveLink).TrimEnd('/');
        var wslSource = VirtualMountEntry.ToDefaultWslPath(sourceRef).TrimEnd('/');
        return string.Equals(wslLink, wslSource, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryConvertMntDriveToWindowsPath(string path, out string windowsPath) =>
        AttachmentHostPathResolver.TryConvertMntDriveToWindowsPath(path, out windowsPath);

    private static bool IsPathInsideDirectory(string filePath, string directoryPath)
    {
        var normFile = NormalizePathForComparison(filePath);
        var normDir = NormalizePathForComparison(directoryPath);
        return !string.IsNullOrEmpty(normDir) &&
               (normFile.Equals(normDir, StringComparison.OrdinalIgnoreCase) ||
                normFile.StartsWith(normDir + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizePathForComparison(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var norm = NormalizeSlash(path).TrimEnd('/');
        if (!norm.StartsWith("//", StringComparison.Ordinal) &&
            !norm.StartsWith('/') &&
            !norm.StartsWith('~') &&
            Path.IsPathRooted(path))
        {
            try
            {
                norm = NormalizeSlash(Path.GetFullPath(path)).TrimEnd('/');
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Retain slash-normalized form for non-local path syntax.
            }
        }

        return norm;
    }

    private static string NormalizeSlash(string path) =>
        (path ?? string.Empty).Replace('\\', '/');

    public async Task<string> WriteAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        if (IsEffectiveReadOnly && !HasSelectiveWritableMount())
        {
            throw new InvalidOperationException("Write operations are not permitted in read-only mode.");
        }

        string fullPath;
        try
        {
            fullPath = SandboxPathResolver.ResolveHostPath(path, forWrite: true);
        }
        catch (UnauthorizedAccessException ex) when (!Core.Interfaces.SandboxPathResolver.IsAttachmentsPathOrReference(
            path,
            SandboxPathResolver?.MountTable,
            SandboxPathResolver?.Scope?.DefaultWorkingDirectory))
        {
            return $"Error: {ex.Message}";
        }

        var readOnlyRejection = ValidateReadOnlyModeWriteTarget(fullPath);
        if (readOnlyRejection != null)
        {
            return readOnlyRejection;
        }

        var rejection = await ValidateTaskSpecificationAsync(path, content, cancellationToken);
        if (rejection != null)
        {
            return rejection;
        }

        var memoryScope = ClassifyMemoryTarget(path, fullPath);
        if (memoryScope != AgentMemoryScope.None)
        {
            using var memoryLock = await AgentMemoryFileWriter.AcquireLockAsync(_workspaceId ?? 0, cancellationToken);
            if (AgentMemoryReparseGuard.IsReparsePoint(fullPath))
            {
                return $"Error: Access denied: Path '{path}' traverses a symbolic link or reparse point inside agent memory.";
            }

            var memoryEditorConfig = await _editorConfigService.GetSettingsForPathAsync(fullPath, cancellationToken);
            string? memoryExisting = null;
            bool memoryHasBom = false;
            if (File.Exists(fullPath))
            {
                var memoryRawBytes = await AgentMemoryFileSystem.ReadAllBytesSharedAsync(fullPath, cancellationToken);
                (memoryExisting, memoryHasBom) = EditorConfigFileApplier.DecodeUtf8AndDetectBom(memoryRawBytes);
            }
            var memoryBytes = _editorConfigFileApplier.ApplyFormattingAndEncode(content, memoryEditorConfig, memoryExisting, fullPath, memoryHasBom);
            var created = await AgentMemoryFileWriter.WriteAtomicAsync(fullPath, memoryBytes, cancellationToken);
            var contentSha256 = Convert.ToHexStringLower(SHA256.HashData(memoryBytes));
            await NotifyMemoryWrittenAsync(path, fullPath, memoryScope, created, contentSha256, cancellationToken);
            return $"Successfully wrote {memoryBytes.Length} bytes to '{path}'.";
        }

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var editorConfig = await _editorConfigService.GetSettingsForPathAsync(fullPath, cancellationToken);
        string? existing = null;
        bool existingHasBom = false;
        if (File.Exists(fullPath))
        {
            var existingRawBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
            (existing, existingHasBom) = EditorConfigFileApplier.DecodeUtf8AndDetectBom(existingRawBytes);
        }
        var bytes = _editorConfigFileApplier.ApplyFormattingAndEncode(content, editorConfig, existing, fullPath, existingHasBom);

        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);
        return $"Successfully wrote {bytes.Length} bytes to '{path}'.";
    }

    public async Task<string> EditAsync(string path, IReadOnlyList<EditChunk> edits, CancellationToken cancellationToken = default)
    {
        if (IsEffectiveReadOnly && !HasSelectiveWritableMount())
        {
            throw new InvalidOperationException("Edit operations are not permitted in read-only mode.");
        }

        if (edits == null || edits.Count == 0)
        {
            return "Error: At least one edit chunk must be provided.";
        }

        string fullPath;
        try
        {
            fullPath = SandboxPathResolver.ResolveHostPath(path, forWrite: true);
        }
        catch (UnauthorizedAccessException ex) when (!Core.Interfaces.SandboxPathResolver.IsAttachmentsPathOrReference(
            path,
            SandboxPathResolver?.MountTable,
            SandboxPathResolver?.Scope?.DefaultWorkingDirectory))
        {
            return $"Error: {ex.Message}";
        }

        var readOnlyRejection = ValidateReadOnlyModeWriteTarget(fullPath);
        if (readOnlyRejection != null)
        {
            return readOnlyRejection;
        }

        var memoryScope = ClassifyMemoryTarget(path, fullPath);
        if (memoryScope != AgentMemoryScope.None)
        {
            // Read-modify-write must be serialized per workspace so concurrent agents / the UI never lose edits.
            using var memoryLock = await AgentMemoryFileWriter.AcquireLockAsync(_workspaceId ?? 0, cancellationToken);
            return await ApplyEditAsync(path, fullPath, edits, memoryScope, cancellationToken);
        }

        return await ApplyEditAsync(path, fullPath, edits, AgentMemoryScope.None, cancellationToken);
    }

    private async Task<string> ApplyEditAsync(
        string path,
        string fullPath,
        IReadOnlyList<EditChunk> edits,
        AgentMemoryScope memoryScope,
        CancellationToken cancellationToken)
    {
        if (memoryScope != AgentMemoryScope.None && AgentMemoryReparseGuard.IsReparsePoint(fullPath))
        {
            return $"Error: Access denied: Path '{path}' traverses a symbolic link or reparse point inside agent memory.";
        }

        if (!File.Exists(fullPath))
        {
            _logger.LogWarning("CanonicalTools.edit: File not found '{Path}' (resolved: '{FullPath}')", path, fullPath);
            return $"Error: File not found for edit: '{path}'";
        }

        var originalRawBytes = memoryScope != AgentMemoryScope.None
            ? await AgentMemoryFileSystem.ReadAllBytesSharedAsync(fullPath, cancellationToken)
            : await File.ReadAllBytesAsync(fullPath, cancellationToken);
        var (originalContent, originalHasBom) = EditorConfigFileApplier.DecodeUtf8AndDetectBom(originalRawBytes);
        var currentContent = originalContent;
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        bool isStrictWhitespace = IsIndentationSignificant(ext);
        int totalOccurrencesReplaced = 0;

        try
        {
            for (int i = 0; i < edits.Count; i++)
            {
                var edit = edits[i];
                var (updatedContent, occurrences) = ApplySingleEdit(currentContent, edit.OldText, edit.NewText, edit.ReplaceAll, isStrictWhitespace, path, i + 1);
                currentContent = updatedContent;
                totalOccurrencesReplaced += occurrences;
            }
        }
        catch (InvalidOperationException ex)
        {
            return $"Error: {ex.Message}";
        }

        var rejection = await ValidateTaskSpecificationAsync(path, currentContent, cancellationToken);
        if (rejection != null)
        {
            return rejection;
        }

        var editorConfig = await _editorConfigService.GetSettingsForPathAsync(fullPath, cancellationToken);
        var formattedBytes = _editorConfigFileApplier.ApplyFormattingAndEncode(currentContent, editorConfig, originalContent, fullPath, originalHasBom);

        if (memoryScope != AgentMemoryScope.None)
        {
            await AgentMemoryFileWriter.WriteAtomicAsync(fullPath, formattedBytes, cancellationToken);
            var contentSha256 = Convert.ToHexStringLower(SHA256.HashData(formattedBytes));
            await NotifyMemoryWrittenAsync(path, fullPath, memoryScope, created: false, contentSha256, cancellationToken);
        }
        else
        {
            await File.WriteAllBytesAsync(fullPath, formattedBytes, cancellationToken);
        }

        return $"Successfully applied {edits.Count} edit(s) ({totalOccurrencesReplaced} occurrence(s) replaced) to '{path}'.";
    }

    public Task<string> EditAsync(string path, string oldText, string newText, bool replaceAll = false, CancellationToken cancellationToken = default) =>
        EditAsync(path, [new EditChunk(oldText, newText, replaceAll)], cancellationToken);

    private bool HasSelectiveWritableMount() =>
        SandboxPathResolver.MountTable.Entries.Any(e => !e.IsReadOnly && e.AllowWriteInReadOnlyScope);

    /// <summary>
    /// In read-only mode (Ideation) the only writable target is a flat, non-hidden Markdown file directly inside
    /// a selective writable mount (<c>/workspace/memory</c>). Returns a tool error when the target violates this.
    /// </summary>
    private string? ValidateReadOnlyModeWriteTarget(string fullPath)
    {
        if (!IsEffectiveReadOnly)
        {
            return null;
        }

        var fileName = Path.GetFileName(fullPath);
        var parent = NormalizePathForComparison(Path.GetDirectoryName(fullPath) ?? string.Empty);
        var isFlatMarkdownInWritableMount =
            !fileName.StartsWith('.') &&
            fileName.EndsWith(AgentMemoryConstants.MarkdownExtension, StringComparison.OrdinalIgnoreCase) &&
            SandboxPathResolver.MountTable.Entries.Any(e =>
                !e.IsReadOnly &&
                e.AllowWriteInReadOnlyScope &&
                string.Equals(NormalizePathForComparison(e.HostDirectoryPath), parent, StringComparison.OrdinalIgnoreCase));

        return isFlatMarkdownInWritableMount
            ? null
            : $"Error: Access denied: In read-only mode, only non-hidden Markdown files ('{AgentMemoryConstants.VirtualLocalMemoryPath}/*{AgentMemoryConstants.MarkdownExtension}') are writable.";
    }

    private AgentMemoryScope ClassifyMemoryTarget(string requestedPath, string hostFullPath)
    {
        var repositoryRoot = !string.IsNullOrWhiteSpace(SandboxPathResolver?.Scope?.RepositoryPath)
            ? SandboxPathResolver.Scope.RepositoryPath
            : _workspaceRoot;
        var scope = AgentMemoryPathClassifier.Classify(requestedPath, repositoryRoot);
        return scope != AgentMemoryScope.None ? scope : AgentMemoryPathClassifier.Classify(hostFullPath, repositoryRoot);
    }

    /// <summary>Single seam after a successful memory write; delegates to <see cref="MemoryWriteObserver"/> when configured.</summary>
    private Task NotifyMemoryWrittenAsync(
        string requestedPath,
        string hostFullPath,
        AgentMemoryScope scope,
        bool created,
        string contentSha256,
        CancellationToken cancellationToken)
    {
        var observer = MemoryWriteObserver;
        if (observer == null)
        {
            return Task.CompletedTask;
        }

        return observer(
            new AgentMemoryWriteEvent(
                requestedPath,
                hostFullPath,
                scope,
                created ? AgentMemoryChangeKind.Created : AgentMemoryChangeKind.Updated,
                contentSha256),
            cancellationToken);
    }
    private async Task<string?> ValidateTaskSpecificationAsync(string path, string prospectiveContent, CancellationToken cancellationToken)
    {
        if (!_workspaceId.HasValue)
        {
            return null;
        }

        if (_hasExplicitTaskMarkdownValidator)
        {
            return await RunValidatorIfApplicableAsync(_explicitTaskMarkdownValidator, _workspaceId.Value, _taskId, path, prospectiveContent, cancellationToken);
        }

        if (ScopeFactory != null)
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var scopedValidator = scope.ServiceProvider.GetRequiredService<ITaskMarkdownValidator>();
            return await RunValidatorIfApplicableAsync(scopedValidator, _workspaceId.Value, _taskId, path, prospectiveContent, cancellationToken);
        }

        return await RunValidatorIfApplicableAsync(_defaultTaskMarkdownValidator, _workspaceId.Value, _taskId, path, prospectiveContent, cancellationToken);
    }

    private static async Task<string?> RunValidatorIfApplicableAsync(
        ITaskMarkdownValidator? validator,
        int workspaceId,
        int? taskId,
        string path,
        string prospectiveContent,
        CancellationToken cancellationToken)
    {
        if (validator == null || !validator.IsTaskSpecificationPath(path))
        {
            return null;
        }

        var result = await validator.ValidateAsync(workspaceId, taskId, path, prospectiveContent, cancellationToken);
        return result.IsValid ? null : result.ErrorMessage;
    }

    private const int TabColumnWidth = 4;

    private (string Content, int Occurrences) ApplySingleEdit(string source, string oldText, string newText, bool replaceAll, bool isStrictWhitespace, string path, int editIndex)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            throw new InvalidOperationException($"Edit #{editIndex} failed: oldText cannot be empty.");
        }

        var (effectiveOldText, effectiveNewText) = NormalizeLineEndingsToTarget(source, oldText, newText);

        if (replaceAll)
        {
            int count = 0;
            int searchIdx = 0;
            while ((searchIdx = source.IndexOf(effectiveOldText, searchIdx, StringComparison.Ordinal)) != -1)
            {
                count++;
                searchIdx += effectiveOldText.Length;
            }

            if (count == 0)
            {
                throw new InvalidOperationException($"Edit #{editIndex} failed: could not locate target chunk in '{path}'.");
            }

            var replaced = source.Replace(effectiveOldText, effectiveNewText, StringComparison.Ordinal);
            return (replaced, count);
        }

        int matchIndex = source.IndexOf(effectiveOldText, StringComparison.Ordinal);
        if (matchIndex >= 0)
        {
            int nextMatch = source.IndexOf(effectiveOldText, matchIndex + effectiveOldText.Length, StringComparison.Ordinal);
            if (nextMatch >= 0)
            {
                throw new InvalidOperationException($"Edit #{editIndex} failed: oldText matches multiple locations in '{path}'. Please provide more surrounding context to disambiguate or use replaceAll: true.");
            }

            return (source.Substring(0, matchIndex) + effectiveNewText + source.Substring(matchIndex + effectiveOldText.Length), 1);
        }

        if (isStrictWhitespace)
        {
            throw new InvalidOperationException($"Edit #{editIndex} failed: exact oldText not found in whitespace-sensitive file '{path}'. Exact indentation is required.");
        }

        return (ApplyIndentationTolerantEdit(source, effectiveOldText, effectiveNewText, path, editIndex), 1);
    }

    private static (string EffectiveOldText, string EffectiveNewText) NormalizeLineEndingsToTarget(
        string source,
        string oldText,
        string newText)
    {
        string effectiveOldText = oldText;
        string effectiveNewText = newText ?? string.Empty;

        bool sourceHasCrLf = source.Contains("\r\n", StringComparison.Ordinal);
        bool sourceHasLf = !sourceHasCrLf && source.Contains('\n');

        if (sourceHasCrLf)
        {
            if (!source.Contains(effectiveOldText, StringComparison.Ordinal) &&
                (effectiveOldText.Contains('\n') || effectiveOldText.Contains('\r')))
            {
                effectiveOldText = CanonicalizeToCrLf(effectiveOldText);
            }

            if (effectiveNewText.Contains('\n') || effectiveNewText.Contains('\r'))
            {
                effectiveNewText = CanonicalizeToCrLf(effectiveNewText);
            }
        }
        else if (sourceHasLf)
        {
            if (!source.Contains(effectiveOldText, StringComparison.Ordinal) &&
                effectiveOldText.Contains('\r'))
            {
                effectiveOldText = NewlineRegex().Replace(effectiveOldText, "\n");
            }

            if (effectiveNewText.Contains('\r'))
            {
                effectiveNewText = NewlineRegex().Replace(effectiveNewText, "\n");
            }
        }

        return (effectiveOldText, effectiveNewText);
    }

    private static string CanonicalizeToCrLf(string text) =>
        NewlineRegex().Replace(text, "\n").Replace("\n", "\r\n", StringComparison.Ordinal);

    private static string ApplyIndentationTolerantEdit(string source, string oldText, string newText, string path, int editIndex)
    {
        var sourceLines = NewlineRegex().Split(source);
        var oldLines = NewlineRegex().Split(oldText);
        var trimmedOldLines = oldLines.Select(l => l.Trim()).ToArray();

        int patternStart = 0;
        while (patternStart < trimmedOldLines.Length && string.IsNullOrWhiteSpace(trimmedOldLines[patternStart]))
            patternStart++;

        int patternEnd = trimmedOldLines.Length - 1;
        while (patternEnd >= patternStart && string.IsNullOrWhiteSpace(trimmedOldLines[patternEnd]))
            patternEnd--;

        if (patternStart > patternEnd)
        {
            throw new InvalidOperationException($"Edit #{editIndex} failed: oldText is empty or whitespace-only.");
        }

        var activePattern = trimmedOldLines[patternStart..(patternEnd + 1)];
        int matchLineStart = -1;
        int matchesFound = 0;

        for (int i = 0; i <= sourceLines.Length - activePattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < activePattern.Length; j++)
            {
                if (sourceLines[i + j].Trim() != activePattern[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                matchLineStart = i;
                matchesFound++;
            }
        }

        if (matchesFound == 0)
        {
            throw new InvalidOperationException($"Edit #{editIndex} failed: could not locate target chunk in '{path}'. Neither exact nor fuzzy indentation match succeeded.");
        }

        if (matchesFound > 1)
        {
            throw new InvalidOperationException($"Edit #{editIndex} failed: fuzzy indentation match found {matchesFound} matching blocks in '{path}'. Please include more unique surrounding lines.");
        }

        string fileBaseIndent = GetLeadingWhitespace(sourceLines[matchLineStart]);
        string oldBaseIndent = GetLeadingWhitespace(oldLines[patternStart]);

        int oldLeadingBlanks = patternStart;
        int oldTrailingBlanks = oldLines.Length - 1 - patternEnd;

        var reindentedNewLines = ReindentNewLinesWithBlankLineParity(
            newText,
            fileBaseIndent,
            oldBaseIndent,
            oldLeadingBlanks,
            oldTrailingBlanks,
            out int leadingBlanksToConsumeFromSource,
            out int trailingBlanksToConsumeFromSource);

        int sliceStart = matchLineStart;
        while (leadingBlanksToConsumeFromSource > 0 &&
               sliceStart > 0 &&
               string.IsNullOrWhiteSpace(sourceLines[sliceStart - 1]))
        {
            sliceStart--;
            leadingBlanksToConsumeFromSource--;
        }

        int sliceEnd = matchLineStart + activePattern.Length;
        int maxSliceEnd = sourceLines.Length > 0 && sourceLines[^1].Length == 0
            ? sourceLines.Length - 1
            : sourceLines.Length;
        while (trailingBlanksToConsumeFromSource > 0 &&
               sliceEnd < maxSliceEnd &&
               string.IsNullOrWhiteSpace(sourceLines[sliceEnd]))
        {
            sliceEnd++;
            trailingBlanksToConsumeFromSource--;
        }

        string eol = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var finalLines = new List<string>(sliceStart + reindentedNewLines.Count + (sourceLines.Length - sliceEnd));
        for (int i = 0; i < sliceStart; i++) finalLines.Add(sourceLines[i]);
        finalLines.AddRange(reindentedNewLines);
        for (int i = sliceEnd; i < sourceLines.Length; i++) finalLines.Add(sourceLines[i]);

        return string.Join(eol, finalLines);
    }

    private static List<string> ReindentNewLinesWithBlankLineParity(
        string newText,
        string fileBaseIndent,
        string oldBaseIndent,
        int oldLeadingBlanks,
        int oldTrailingBlanks,
        out int leadingBlanksToConsumeFromSource,
        out int trailingBlanksToConsumeFromSource)
    {
        if (string.IsNullOrEmpty(newText))
        {
            leadingBlanksToConsumeFromSource = oldLeadingBlanks;
            trailingBlanksToConsumeFromSource = oldTrailingBlanks;
            return [];
        }

        var newLines = NewlineRegex().Split(newText);
        int newLeadingBlanks = 0;
        while (newLeadingBlanks < newLines.Length && string.IsNullOrWhiteSpace(newLines[newLeadingBlanks]))
        {
            newLeadingBlanks++;
        }

        if (newLeadingBlanks == newLines.Length)
        {
            int sharedLeading = Math.Min(oldLeadingBlanks, newLeadingBlanks);
            leadingBlanksToConsumeFromSource = Math.Max(0, oldLeadingBlanks - newLeadingBlanks);
            trailingBlanksToConsumeFromSource = oldTrailingBlanks;
            int remainingBlanks = newLeadingBlanks - sharedLeading;
            return Enumerable.Repeat(string.Empty, remainingBlanks).ToList();
        }

        int newEnd = newLines.Length - 1;
        while (newEnd >= newLeadingBlanks && string.IsNullOrWhiteSpace(newLines[newEnd]))
        {
            newEnd--;
        }

        int newTrailingBlanks = newLines.Length - 1 - newEnd;
        int sharedLead = Math.Min(oldLeadingBlanks, newLeadingBlanks);
        int sharedTrail = Math.Min(oldTrailingBlanks, newTrailingBlanks);

        leadingBlanksToConsumeFromSource = Math.Max(0, oldLeadingBlanks - newLeadingBlanks);
        trailingBlanksToConsumeFromSource = Math.Max(0, oldTrailingBlanks - newTrailingBlanks);

        int effectiveStart = sharedLead;
        int effectiveEnd = newLines.Length - 1 - sharedTrail;

        var result = new List<string>(effectiveEnd - effectiveStart + 1);
        for (int i = effectiveStart; i <= effectiveEnd; i++)
        {
            var nl = newLines[i];
            if (string.IsNullOrWhiteSpace(nl))
            {
                result.Add(string.Empty);
                continue;
            }

            string nlIndent = GetLeadingWhitespace(nl);
            string trimmedContent = nl.Substring(nlIndent.Length);
            string adjustedIndent = ComputeAdjustedIndent(fileBaseIndent, oldBaseIndent, nlIndent);
            result.Add(adjustedIndent + trimmedContent);
        }

        return result;
    }

    private static string ComputeAdjustedIndent(string fileBaseIndent, string oldBaseIndent, string nlIndent)
    {
        bool anyTabs = fileBaseIndent.Contains('\t') || oldBaseIndent.Contains('\t') || nlIndent.Contains('\t');
        bool anySpaces = fileBaseIndent.Contains(' ') || oldBaseIndent.Contains(' ') || nlIndent.Contains(' ');

        if (anyTabs && !anySpaces)
        {
            int targetTabs = Math.Max(0, fileBaseIndent.Length + (nlIndent.Length - oldBaseIndent.Length));
            return new string('\t', targetTabs);
        }

        if (!anyTabs)
        {
            int targetSpaces = Math.Max(0, fileBaseIndent.Length + (nlIndent.Length - oldBaseIndent.Length));
            return new string(' ', targetSpaces);
        }

        int fileCols = MeasureIndentColumns(fileBaseIndent);
        int oldCols = MeasureIndentColumns(oldBaseIndent);
        int nlCols = MeasureIndentColumns(nlIndent);
        int targetCols = Math.Max(0, fileCols + (nlCols - oldCols));

        bool preferTabs = fileBaseIndent.Contains('\t') ||
                          (fileBaseIndent.Length == 0 && nlIndent.Contains('\t'));
        if (preferTabs)
        {
            int tabs = targetCols / TabColumnWidth;
            int spaces = targetCols % TabColumnWidth;
            return new string('\t', tabs) + new string(' ', spaces);
        }

        return new string(' ', targetCols);
    }

    private static int MeasureIndentColumns(string indent)
    {
        int cols = 0;
        foreach (char ch in indent)
        {
            if (ch == '\t')
            {
                cols += TabColumnWidth - (cols % TabColumnWidth);
            }
            else
            {
                cols++;
            }
        }
        return cols;
    }

    private static string GetLeadingWhitespace(string line)
    {
        int count = 0;
        while (count < line.Length && (line[count] == ' ' || line[count] == '\t'))
        {
            count++;
        }
        return line.Substring(0, count);
    }

    private static bool IsIndentationSignificant(string extension) =>
        IndentationSignificantExtensions.Contains(extension);
}
