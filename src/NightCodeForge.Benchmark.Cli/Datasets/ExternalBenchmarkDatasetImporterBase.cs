using System.Text.Json;
using System.Text.RegularExpressions;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Datasets;

/// <summary>
/// Shared base implementation for normalizing external benchmark JSON/JSONL exports into
/// <see cref="BenchmarkInstance"/> records guided by a pinned <see cref="BenchmarkDatasetManifest"/>.
/// </summary>
public abstract partial class ExternalBenchmarkDatasetImporterBase : IBenchmarkDatasetImporter
{
    private const int MinFenceBackticksOrTildes = 3;
    private const int MinPrefixDuplicateBlockChars = 30;
    private const int MinPrefixDuplicateNonEmptyLines = 2;
    private const string HtmlCommentStart = "<!--";
    private const string HtmlCommentEnd = "-->";
    private const string HtmlImgTagPrefix = "<img";
    private const string SrcAttributeName = "src";
    private const string HttpSchemePrefix = "http://";
    private const string HttpsSchemePrefix = "https://";
    private const string CodePlaceholderBasePrefix = "NCFCODEBLOCK";
    private const string CodePlaceholderSuffix = "TOKEN";

    [GeneratedRegex(@"!\[[^\]]*\]\(https?://[^\s)]+(?:\s+[^)]*)?\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalMarkdownImageRegex();

    [GeneratedRegex(@"<img\b(?:[^>""']|""[^""]*""|'[^']*')*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlImgTagRegex();

    [GeneratedRegex(@"(?:^|\n+)[ \t]*(?:\*\*(?:[^*\n]*\b)?Screenshots?\b[^*\n]*\*\*|#{1,6}[ \t]*(?:[^\n]*\b)?Screenshots?\b[^\n]*)[ \t]*(?=\n[ \t]*$|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyScreenshotsAtEofRegex();

    [GeneratedRegex(@"(?:^|\n+)[ \t]*(?:\*\*(?:[^*\n]*\b)?Screenshots?\b[^*\n]*\*\*|#{1,6}[ \t]*(?:[^\n]*\b)?Screenshots?\b[^\n]*)[ \t]*\n+(?=[ \t]*(?:#{1,6}[ \t]+\S|\*\*[^*\n]+\*\*[ \t]*(?:\n|$)))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyScreenshotsBeforeHeadingRegex();

    [GeneratedRegex(@"(?<=^|\n)[ \t]+(?=\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceOnlyLineRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExcessiveBlankLinesRegex();

    public abstract BenchmarkDatasetSource Source { get; }
    public abstract string SourceKey { get; }
    protected virtual string? DefaultLanguage => null;
    protected virtual TestResultFormat? DefaultTestResultFormat => null;
    protected virtual string? DefaultTestCommand => null;

    public async Task<IReadOnlyList<BenchmarkInstance>> ImportAsync(
        string inputPath,
        BenchmarkDatasetManifest manifest,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new BenchmarkDatasetException("External dataset input path cannot be empty.", inputPath);
        }

        if (!File.Exists(inputPath))
        {
            throw new BenchmarkDatasetException($"External dataset file '{inputPath}' does not exist.", inputPath);
        }

        ArgumentNullException.ThrowIfNull(manifest);

        var selectedEntries = SelectManifestEntries(manifest);
        var selectedIds = selectedEntries
            .Select(e => e.InstanceId.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rawRecords = await LoadRawRecordsAsync(inputPath, selectedIds, cancellationToken).ConfigureAwait(false);

        var missingIds = selectedEntries
            .Select(e => e.InstanceId.Trim())
            .Where(id => !rawRecords.ContainsKey(id))
            .ToList();

        if (missingIds.Count > 0)
        {
            throw new BenchmarkDatasetException(
                $"Manifest '{manifest.SuiteName}' references {missingIds.Count} instance_id(s) not found in '{inputPath}': {string.Join(", ", missingIds)}.",
                inputPath,
                missingIds[0]);
        }

        var normalized = new List<BenchmarkInstance>(selectedEntries.Count);
        foreach (var entry in selectedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawRecord = rawRecords[entry.InstanceId.Trim()];
            normalized.Add(NormalizeRecord(rawRecord, entry, inputPath));
        }

        return normalized;
    }

    protected virtual IReadOnlyList<BenchmarkManifestEntry> SelectManifestEntries(BenchmarkDatasetManifest manifest)
    {
        if (manifest.Entries.Count == 0)
        {
            throw new BenchmarkDatasetException($"Manifest '{manifest.SuiteName}' contains zero entries.");
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.InstanceId))
            {
                throw new BenchmarkDatasetException($"Manifest '{manifest.SuiteName}' contains an entry with an empty instance_id.");
            }

            var trimmedId = entry.InstanceId.Trim();
            if (!seenIds.Add(trimmedId))
            {
                throw new BenchmarkDatasetException(
                    $"Duplicate instance_id '{trimmedId}' found in manifest '{manifest.SuiteName}'.",
                    instanceId: trimmedId);
            }

            if (entry.TestResultFormat.HasValue && !Enum.IsDefined(entry.TestResultFormat.Value))
            {
                throw new BenchmarkDatasetException(
                    $"Unsupported test_result_format '{entry.TestResultFormat.Value}' for manifest entry '{trimmedId}'.",
                    instanceId: trimmedId);
            }
        }

        var implementationEntries = manifest.Entries
            .Where(e => e.Category is null or BenchmarkProblemCategory.Implementation)
            .ToList();

        bool hasExplicitSources = implementationEntries.Any(e => !string.IsNullOrWhiteSpace(e.Source));
        bool hasMissingSources = implementationEntries.Any(e => string.IsNullOrWhiteSpace(e.Source));
        if (hasExplicitSources && hasMissingSources)
        {
            throw new BenchmarkDatasetException(
                $"Manifest '{manifest.SuiteName}' mixes explicit and omitted '{BenchmarkDatasetConstants.ManifestSource}' values among Implementation entries.");
        }

        var normalizedSourceKey = BenchmarkDatasetLoader.NormalizeToken(SourceKey);
        var selected = implementationEntries
            .Where(e =>
                !hasExplicitSources ||
                string.Equals(BenchmarkDatasetLoader.NormalizeToken(e.Source!), normalizedSourceKey, StringComparison.Ordinal))
            .ToList();

        if (selected.Count == 0)
        {
            throw new BenchmarkDatasetException(
                $"Manifest '{manifest.SuiteName}' contains zero Implementation entries matching source '{SourceKey}'.");
        }

        return selected;
    }

    protected virtual BenchmarkInstance NormalizeRecord(
        JsonElement raw,
        BenchmarkManifestEntry manifestEntry,
        string inputPath)
    {
        var instanceId = manifestEntry.InstanceId.Trim();
        var language = ResolveLanguage(raw, manifestEntry, inputPath);
        var repo = ExtractRepo(raw, manifestEntry, inputPath);
        var baseCommit = ExtractBaseCommit(raw, inputPath, instanceId);
        var problemStatement = ApplyManifestProblemStatementOverrides(
            CollapseVerbatimDuplicateProblemStatement(
                StripHtmlCommentsOutsideCode(
                    ExtractProblemStatement(raw, inputPath, instanceId))),
            manifestEntry);

        var hintsText = NullIfWhiteSpace(BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldHintsText, inputPath, instanceId));
        var goldPatch = ExtractGoldPatch(raw, inputPath, instanceId);
        var testPatch = NullIfWhiteSpacePreserve(BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldTestPatch, inputPath, instanceId));

        var failToPass = manifestEntry.FailToPass
            ?? ExtractTestList(raw, inputPath, instanceId, BenchmarkDatasetConstants.FieldFailToPass, BenchmarkDatasetConstants.FieldF2pTests);
        var passToPass = manifestEntry.PassToPass
            ?? ExtractTestList(raw, inputPath, instanceId, BenchmarkDatasetConstants.FieldPassToPass, BenchmarkDatasetConstants.FieldP2pTests);

        var rawFormatStr = BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldTestResultFormat, inputPath, instanceId);
        var rawFormat = BenchmarkDatasetLoader.ParseOptionalTestResultFormat(rawFormatStr, inputPath, instanceId);
        var effectiveFormat = manifestEntry.TestResultFormat
            ?? rawFormat
            ?? DefaultTestResultFormat
            ?? BenchmarkLanguages.GetDefaultTestResultFormat(language);

        var customImage = NullIfWhiteSpace(manifestEntry.CustomContainerImage)
            ?? NullIfWhiteSpace(BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldCustomContainerImage, inputPath, instanceId));

        var customTestCmd = NullIfWhiteSpace(manifestEntry.CustomTestCommand)
            ?? NullIfWhiteSpace(BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldCustomTestCommand, inputPath, instanceId))
            ?? DefaultTestCommand;

        var pipConstraints = manifestEntry.PipConstraints
            ?? BenchmarkDatasetLoader.ParseStringArrayOrJsonString(raw, BenchmarkDatasetConstants.FieldPipConstraints, inputPath, instanceId);

        return new BenchmarkInstance
        {
            InstanceId = instanceId,
            Category = BenchmarkProblemCategory.Implementation,
            Language = language,
            Repo = repo,
            BaseCommit = baseCommit,
            ProblemStatement = problemStatement,
            HintsText = hintsText,
            CustomContainerImage = customImage,
            CustomTestCommand = customTestCmd,
            TestResultFormat = effectiveFormat,
            PipConstraints = pipConstraints,
            GoldPatch = goldPatch,
            TestPatch = testPatch,
            FailToPass = failToPass,
            PassToPass = passToPass
        };
    }

    protected virtual string ResolveLanguage(JsonElement raw, BenchmarkManifestEntry manifestEntry, string inputPath)
    {
        var rawLanguage = !string.IsNullOrWhiteSpace(manifestEntry.Language)
            ? manifestEntry.Language
            : BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldLanguage, inputPath, manifestEntry.InstanceId)
              ?? DefaultLanguage;

        if (string.IsNullOrWhiteSpace(rawLanguage))
        {
            throw new BenchmarkDatasetException(
                $"Missing language metadata for instance '{manifestEntry.InstanceId}' during '{SourceKey}' import.",
                inputPath,
                manifestEntry.InstanceId);
        }

        var normalized = BenchmarkLanguages.Normalize(rawLanguage);
        if (!BenchmarkLanguages.Supported.Contains(normalized))
        {
            throw new BenchmarkDatasetException(
                $"Unsupported language '{rawLanguage}' for instance '{manifestEntry.InstanceId}' during '{SourceKey}' import. Supported: {string.Join(", ", BenchmarkLanguages.Supported)}.",
                inputPath,
                manifestEntry.InstanceId);
        }

        return normalized;
    }

    protected virtual string ExtractRepo(JsonElement raw, BenchmarkManifestEntry manifestEntry, string inputPath)
    {
        var repo = BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldRepo, inputPath, manifestEntry.InstanceId)?.Trim();
        if (string.IsNullOrWhiteSpace(repo))
        {
            throw new BenchmarkDatasetException(
                $"Missing required '{BenchmarkDatasetConstants.FieldRepo}' for instance '{manifestEntry.InstanceId}' in '{inputPath}'.",
                inputPath,
                manifestEntry.InstanceId);
        }

        return repo;
    }

    protected virtual string ExtractBaseCommit(JsonElement raw, string inputPath, string instanceId)
    {
        var baseCommit = BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldBaseCommit, inputPath, instanceId)?.Trim();
        if (string.IsNullOrWhiteSpace(baseCommit))
        {
            throw new BenchmarkDatasetException(
                $"Empty or missing '{BenchmarkDatasetConstants.FieldBaseCommit}' for instance '{instanceId}' in '{inputPath}'.",
                inputPath,
                instanceId);
        }

        return baseCommit;
    }

    protected virtual string ExtractProblemStatement(JsonElement raw, string inputPath, string instanceId)
    {
        var problemStatement = BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldProblemStatement, inputPath, instanceId);
        if (string.IsNullOrWhiteSpace(problemStatement))
        {
            throw new BenchmarkDatasetException(
                $"Empty or missing '{BenchmarkDatasetConstants.FieldProblemStatement}' for instance '{instanceId}' in '{inputPath}'.",
                inputPath,
                instanceId);
        }

        return problemStatement;
    }

    protected virtual string? ExtractGoldPatch(JsonElement raw, string inputPath, string instanceId) =>
        NullIfWhiteSpacePreserve(BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldPatch, inputPath, instanceId))
        ?? NullIfWhiteSpacePreserve(BenchmarkDatasetLoader.GetOptionalString(raw, BenchmarkDatasetConstants.FieldGoldPatch, inputPath, instanceId));

    protected static IReadOnlyList<string> ExtractTestList(
        JsonElement raw,
        string inputPath,
        string instanceId,
        params string[] candidatePropertyNames)
    {
        foreach (var propName in candidatePropertyNames)
        {
            if (!BenchmarkDatasetLoader.TryGetPropertyIgnoreCase(raw, propName, out var prop) ||
                prop.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            IReadOnlyList<string> extracted;
            if (prop.ValueKind == JsonValueKind.Object)
            {
                extracted = prop.EnumerateObject()
                    .Select(p => p.Name)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToList();
            }
            else
            {
                extracted = BenchmarkDatasetLoader.ParseStringArrayOrJsonString(raw, propName, inputPath, instanceId);
            }

            if (extracted.Count > 0)
            {
                return extracted;
            }
        }

        return Array.Empty<string>();
    }

    protected virtual string ExtractRawInstanceId(JsonElement obj, string inputPath, string location)
    {
        var id = BenchmarkDatasetLoader.GetOptionalString(obj, BenchmarkDatasetConstants.FieldInstanceId, inputPath);
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new BenchmarkDatasetException(
                $"Missing required '{BenchmarkDatasetConstants.FieldInstanceId}' at {location} in '{inputPath}'.",
                inputPath);
        }

        return id.Trim();
    }

    private async Task<Dictionary<string, JsonElement>> LoadRawRecordsAsync(
        string inputPath,
        IReadOnlySet<string> selectedIds,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(inputPath);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var records = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        if (string.Equals(extension, BenchmarkDatasetConstants.JsonlExtension, StringComparison.OrdinalIgnoreCase))
        {
            using var reader = new StreamReader(inputPath);
            int lineNumber = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line, BenchmarkDatasetLoader.DocumentOptions);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        throw new BenchmarkDatasetException(
                            $"JSONL line {lineNumber} in '{inputPath}' must be a JSON object.",
                            inputPath);
                    }

                    AddRawRecord(seenIds, records, selectedIds, doc.RootElement, inputPath, $"line {lineNumber}");
                }
                catch (JsonException ex)
                {
                    throw new BenchmarkDatasetException(
                        $"Malformed JSON on line {lineNumber} of '{inputPath}': {ex.Message}",
                        ex,
                        inputPath);
                }
            }
        }
        else if (string.Equals(extension, BenchmarkDatasetConstants.JsonExtension, StringComparison.OrdinalIgnoreCase))
        {
            var content = await File.ReadAllTextAsync(inputPath, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
            {
                throw new BenchmarkDatasetException($"External dataset file '{inputPath}' is empty.", inputPath);
            }

            try
            {
                using var doc = JsonDocument.Parse(content, BenchmarkDatasetLoader.DocumentOptions);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    int index = 0;
                    foreach (var elem in doc.RootElement.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (elem.ValueKind != JsonValueKind.Object)
                        {
                            throw new BenchmarkDatasetException(
                                $"External dataset element at index {index} in '{inputPath}' must be a JSON object.",
                                inputPath);
                        }

                        AddRawRecord(seenIds, records, selectedIds, elem, inputPath, $"index {index}");
                        index++;
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    AddRawRecord(seenIds, records, selectedIds, doc.RootElement, inputPath, "root");
                }
                else
                {
                    throw new BenchmarkDatasetException(
                        $"JSON dataset '{inputPath}' must be a JSON array or object.",
                        inputPath);
                }
            }
            catch (JsonException ex)
            {
                throw new BenchmarkDatasetException(
                    $"Malformed JSON in '{inputPath}': {ex.Message}",
                    ex,
                    inputPath);
            }
        }
        else
        {
            throw new BenchmarkDatasetException(
                $"Unsupported external dataset extension '{extension}' for '{inputPath}'. Expected '.jsonl' or '.json'.",
                inputPath);
        }

        if (seenIds.Count == 0)
        {
            throw new BenchmarkDatasetException($"External dataset '{inputPath}' contains zero records.", inputPath);
        }

        return records;
    }

    private void AddRawRecord(
        HashSet<string> seenIds,
        Dictionary<string, JsonElement> records,
        IReadOnlySet<string> selectedIds,
        JsonElement obj,
        string inputPath,
        string location)
    {
        var id = ExtractRawInstanceId(obj, inputPath, location);
        if (!seenIds.Add(id))
        {
            throw new BenchmarkDatasetException(
                $"Duplicate instance_id '{id}' found in external dataset '{inputPath}'.",
                inputPath,
                id);
        }

        if (selectedIds.Contains(id))
        {
            records.Add(id, obj.Clone());
        }
    }

    protected static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    protected static string? NullIfWhiteSpacePreserve(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    internal static string CollapseVerbatimDuplicateProblemStatement(string problemStatement) =>
        TryCollapseVerbatimDuplicateProblemStatement(problemStatement, out var collapsed)
            ? collapsed
            : problemStatement;

    internal static bool HasVerbatimDuplicateProblemStatement(string? problemStatement) =>
        TryCollapseVerbatimDuplicateProblemStatement(problemStatement, out _);

    internal static bool TryCollapseVerbatimDuplicateProblemStatement(string? problemStatement, out string collapsed)
    {
        collapsed = string.Empty;
        if (string.IsNullOrWhiteSpace(problemStatement))
        {
            return false;
        }

        var normalized = problemStatement.Replace("\r\n", "\n", StringComparison.Ordinal);
        var trimmed = normalized.Trim();
        if (trimmed.Length < 3)
        {
            return false;
        }

        return TryCollapseExactHalvesProblemStatement(trimmed, out collapsed) ||
               TryCollapsePrefixedDuplicateProblemStatement(trimmed, out collapsed);
    }

    private static bool TryCollapseExactHalvesProblemStatement(string trimmed, out string collapsed)
    {
        collapsed = string.Empty;
        int mid = trimmed.Length / 2;
        if (trimmed.Length % 2 == 1)
        {
            if (!char.IsWhiteSpace(trimmed[mid]))
            {
                return false;
            }
        }
        else if (!char.IsWhiteSpace(trimmed[mid - 1]) || !char.IsWhiteSpace(trimmed[mid]))
        {
            return false;
        }

        int leftEnd = trimmed.Length % 2 == 0 ? mid - 1 : mid;
        while (leftEnd >= 0 && char.IsWhiteSpace(trimmed[leftEnd]))
        {
            leftEnd--;
        }

        int rightStart = mid;
        while (rightStart < trimmed.Length && char.IsWhiteSpace(trimmed[rightStart]))
        {
            rightStart++;
        }

        int leftLen = leftEnd + 1;
        int rightLen = trimmed.Length - rightStart;
        if (leftLen > 0 &&
            leftLen == rightLen &&
            trimmed.AsSpan(0, leftLen).SequenceEqual(trimmed.AsSpan(rightStart, rightLen)))
        {
            collapsed = trimmed[..leftLen];
            return true;
        }

        return false;
    }

    private static bool TryCollapsePrefixedDuplicateProblemStatement(string trimmed, out string collapsed)
    {
        collapsed = string.Empty;
        int firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0)
        {
            return false;
        }

        var firstLine = trimmed[..firstNewline];
        var marker = $"\n{firstLine}\n";
        int searchFrom = firstNewline;

        while (searchFrom < trimmed.Length)
        {
            int markerIndex = trimmed.IndexOf(marker, searchFrom, StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                break;
            }

            int secondStart = markerIndex + 1;
            int leftEnd = secondStart - 1;
            while (leftEnd >= 0 && char.IsWhiteSpace(trimmed[leftEnd]))
            {
                leftEnd--;
            }

            int leftLen = leftEnd + 1;
            if (leftLen >= MinPrefixDuplicateBlockChars &&
                secondStart + leftLen <= trimmed.Length &&
                CountNonEmptyLines(trimmed.AsSpan(0, leftLen)) >= MinPrefixDuplicateNonEmptyLines &&
                trimmed.AsSpan(0, leftLen).SequenceEqual(trimmed.AsSpan(secondStart, leftLen)))
            {
                int secondEnd = AdvancePastHorizontalWhitespace(trimmed, secondStart + leftLen);
                if (secondEnd == trimmed.Length || trimmed[secondEnd] == '\n')
                {
                    var firstCopy = trimmed[..leftLen];
                    int nextStart = secondEnd;
                    while (nextStart < trimmed.Length)
                    {
                        int candidateStart = nextStart;
                        while (candidateStart < trimmed.Length && char.IsWhiteSpace(trimmed[candidateStart]))
                        {
                            candidateStart++;
                        }

                        if (candidateStart + leftLen <= trimmed.Length &&
                            trimmed.AsSpan(0, leftLen).SequenceEqual(trimmed.AsSpan(candidateStart, leftLen)))
                        {
                            int candidateEnd = AdvancePastHorizontalWhitespace(trimmed, candidateStart + leftLen);
                            if (candidateEnd == trimmed.Length || trimmed[candidateEnd] == '\n')
                            {
                                nextStart = candidateEnd;
                                continue;
                            }
                        }

                        break;
                    }

                    var tail = trimmed[nextStart..].Trim();
                    collapsed = string.IsNullOrEmpty(tail) ? firstCopy : $"{firstCopy}\n\n{tail}";
                    return true;
                }
            }

            searchFrom = secondStart + 1;
        }

        return false;
    }

    private static int AdvancePastHorizontalWhitespace(string text, int index)
    {
        int i = index;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
        {
            i++;
        }

        return i;
    }

    private static int CountNonEmptyLines(ReadOnlySpan<char> span)
    {
        int count = 0;
        int lineStart = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '\n')
            {
                if (!span[lineStart..i].IsWhiteSpace())
                {
                    count++;
                }

                lineStart = i + 1;
            }
        }

        return count;
    }

    internal static int CountExternalMarkdownImages(string? problemStatement)
    {
        if (string.IsNullOrWhiteSpace(problemStatement))
        {
            return 0;
        }

        var normalized = problemStatement.Replace("\r\n", "\n", StringComparison.Ordinal);
        return CountOutsideMarkdownCode(normalized, CountExternalImagesInSegment);
    }

    internal static string StripExternalMarkdownImages(string problemStatement)
    {
        if (CountExternalMarkdownImages(problemStatement) == 0)
        {
            return problemStatement;
        }

        var normalized = problemStatement.Replace("\r\n", "\n", StringComparison.Ordinal);
        var placeholderPrefix = CreateUniqueCodePlaceholderPrefix(normalized);
        var codeSegments = new List<string>();
        var masked = new System.Text.StringBuilder(normalized.Length);

        foreach (var (text, isCode) in EnumerateMarkdownCodeSegments(normalized))
        {
            if (isCode)
            {
                masked.Append(placeholderPrefix)
                    .Append(codeSegments.Count)
                    .Append(CodePlaceholderSuffix);
                codeSegments.Add(text);
            }
            else
            {
                masked.Append(StripExternalImagesInSegment(text));
            }
        }

        var withoutWhitespaceLines = WhitespaceOnlyLineRegex().Replace(masked.ToString(), string.Empty);
        var collapsed = ExcessiveBlankLinesRegex().Replace(withoutWhitespaceLines, "\n\n").TrimEnd();
        var withoutMidOrphan = EmptyScreenshotsBeforeHeadingRegex().Replace(
            collapsed,
            m => m.Value.StartsWith('\n') ? "\n\n" : string.Empty);
        var withoutEofOrphan = EmptyScreenshotsAtEofRegex().Replace(withoutMidOrphan, string.Empty);
        var cleaned = ExcessiveBlankLinesRegex().Replace(withoutEofOrphan, "\n\n").TrimStart('\n').TrimEnd();
        return RestoreCodePlaceholders(cleaned, placeholderPrefix, codeSegments);
    }

    internal static string StripHtmlCommentsOutsideCode(string problemStatement)
    {
        if (string.IsNullOrWhiteSpace(problemStatement) ||
            !problemStatement.Contains(HtmlCommentStart, StringComparison.Ordinal))
        {
            return problemStatement;
        }

        var normalized = problemStatement.Replace("\r\n", "\n", StringComparison.Ordinal);
        var placeholderPrefix = CreateUniqueCodePlaceholderPrefix(normalized);
        var codeSegments = new List<string>();
        var sb = new System.Text.StringBuilder(normalized.Length);
        bool changed = false;
        int i = 0;

        while (i < normalized.Length)
        {
            if ((i == 0 || normalized[i - 1] == '\n') &&
                TryMatchFencedCodeBlock(normalized, i, out int fenceEnd))
            {
                sb.Append(placeholderPrefix)
                    .Append(codeSegments.Count)
                    .Append(CodePlaceholderSuffix);
                codeSegments.Add(normalized[i..fenceEnd]);
                i = fenceEnd;
                continue;
            }

            if (normalized[i] == '`')
            {
                int tickLen = CountRepeatedChar(normalized, i, '`');
                int inlineEnd = FindClosingInlineCodeSpan(normalized, i + tickLen, tickLen);
                int copyEnd = inlineEnd >= 0 ? inlineEnd : i + tickLen;
                if (inlineEnd >= 0)
                {
                    sb.Append(placeholderPrefix)
                        .Append(codeSegments.Count)
                        .Append(CodePlaceholderSuffix);
                    codeSegments.Add(normalized[i..copyEnd]);
                }
                else
                {
                    sb.Append(normalized, i, copyEnd - i);
                }

                i = copyEnd;
                continue;
            }

            if (normalized.AsSpan(i).StartsWith(HtmlCommentStart, StringComparison.Ordinal))
            {
                int closeIdx = normalized.IndexOf(HtmlCommentEnd, i + HtmlCommentStart.Length, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    changed = true;
                    i = closeIdx + HtmlCommentEnd.Length;
                    continue;
                }
            }

            sb.Append(normalized[i]);
            i++;
        }

        if (!changed)
        {
            return problemStatement;
        }

        var withoutWhitespaceLines = WhitespaceOnlyLineRegex().Replace(sb.ToString(), string.Empty);
        var collapsed = ExcessiveBlankLinesRegex().Replace(withoutWhitespaceLines, "\n\n").Trim();
        return RestoreCodePlaceholders(collapsed, placeholderPrefix, codeSegments);
    }

    private static int CountExternalImagesInSegment(string segment)
    {
        int count = ExternalMarkdownImageRegex().Count(segment);
        if (segment.Contains("<img", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match match in HtmlImgTagRegex().Matches(segment))
            {
                if (IsExternalHtmlImageTag(match.Value))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static string StripExternalImagesInSegment(string segment)
    {
        var result = ExternalMarkdownImageRegex().Replace(segment, string.Empty);
        if (result.Contains("<img", StringComparison.OrdinalIgnoreCase))
        {
            result = HtmlImgTagRegex().Replace(
                result,
                match => IsExternalHtmlImageTag(match.Value) ? string.Empty : match.Value);
        }

        return result;
    }

    private static bool IsExternalHtmlImageTag(string tag)
    {
        if (!tag.StartsWith(HtmlImgTagPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int i = HtmlImgTagPrefix.Length;
        while (i < tag.Length)
        {
            while (i < tag.Length && char.IsWhiteSpace(tag[i]))
            {
                i++;
            }

            if (i >= tag.Length || tag[i] == '>')
            {
                break;
            }

            if (tag[i] == '/')
            {
                i++;
                continue;
            }

            int nameStart = i;
            while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] != '=' && tag[i] != '>' && tag[i] != '/')
            {
                i++;
            }

            var attrName = tag.AsSpan(nameStart, i - nameStart);
            if (attrName.IsEmpty)
            {
                i++;
                continue;
            }

            while (i < tag.Length && char.IsWhiteSpace(tag[i]))
            {
                i++;
            }

            if (i >= tag.Length || tag[i] != '=')
            {
                continue;
            }

            i++;
            while (i < tag.Length && char.IsWhiteSpace(tag[i]))
            {
                i++;
            }

            if (i >= tag.Length || tag[i] == '>')
            {
                break;
            }

            ReadOnlySpan<char> attrValue;
            if (tag[i] is '"' or '\'')
            {
                char quote = tag[i++];
                int valStart = i;
                while (i < tag.Length && tag[i] != quote)
                {
                    i++;
                }

                attrValue = tag.AsSpan(valStart, i - valStart);
                if (i < tag.Length && tag[i] == quote)
                {
                    i++;
                }
            }
            else
            {
                int valStart = i;
                while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] != '>')
                {
                    i++;
                }

                int valEnd = i;
                if (i < tag.Length && tag[i] == '>' && valEnd > valStart && tag[valEnd - 1] == '/')
                {
                    valEnd--;
                }

                attrValue = tag.AsSpan(valStart, valEnd - valStart);
            }

            if (attrName.Equals(SrcAttributeName, StringComparison.OrdinalIgnoreCase) &&
                IsExternalHttpUrl(attrValue))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExternalHttpUrl(ReadOnlySpan<char> value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith(HttpsSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Length > HttpsSchemePrefix.Length;
        }

        if (trimmed.StartsWith(HttpSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Length > HttpSchemePrefix.Length;
        }

        return false;
    }

    private static string CreateUniqueCodePlaceholderPrefix(string text)
    {
        var prefix = CodePlaceholderBasePrefix;
        while (text.Contains(prefix, StringComparison.Ordinal))
        {
            prefix += "X";
        }

        return prefix;
    }

    private static string RestoreCodePlaceholders(
        string text,
        string prefix,
        IReadOnlyList<string> codeSegments)
    {
        if (codeSegments.Count == 0)
        {
            return text;
        }

        var sb = new System.Text.StringBuilder(text.Length + codeSegments.Sum(s => s.Length));
        int pos = 0;

        while (pos < text.Length)
        {
            int idx = text.IndexOf(prefix, pos, StringComparison.Ordinal);
            if (idx < 0)
            {
                sb.Append(text, pos, text.Length - pos);
                break;
            }

            sb.Append(text, pos, idx - pos);
            int numStart = idx + prefix.Length;
            int numEnd = numStart;
            while (numEnd < text.Length && char.IsAsciiDigit(text[numEnd]))
            {
                numEnd++;
            }

            if (numEnd > numStart &&
                text.AsSpan(numEnd).StartsWith(CodePlaceholderSuffix, StringComparison.Ordinal) &&
                int.TryParse(text.AsSpan(numStart, numEnd - numStart), System.Globalization.CultureInfo.InvariantCulture, out int segIndex) &&
                segIndex >= 0 &&
                segIndex < codeSegments.Count)
            {
                sb.Append(codeSegments[segIndex]);
                pos = numEnd + CodePlaceholderSuffix.Length;
            }
            else
            {
                sb.Append(prefix);
                pos = numStart;
            }
        }

        return sb.ToString();
    }

    private static int CountOutsideMarkdownCode(string normalizedText, Func<string, int> counter)
    {
        int total = 0;
        foreach (var (text, isCode) in EnumerateMarkdownCodeSegments(normalizedText))
        {
            if (!isCode)
            {
                total += counter(text);
            }
        }

        return total;
    }

    private static IReadOnlyList<(string Text, bool IsCode)> EnumerateMarkdownCodeSegments(string text)
    {
        var segments = new List<(string Text, bool IsCode)>();
        int proseStart = 0;
        int i = 0;

        while (i < text.Length)
        {
            if ((i == 0 || text[i - 1] == '\n') &&
                TryMatchFencedCodeBlock(text, i, out int fenceEnd))
            {
                if (i > proseStart)
                {
                    segments.Add((text[proseStart..i], false));
                }

                segments.Add((text[i..fenceEnd], true));
                i = fenceEnd;
                proseStart = i;
                continue;
            }

            if (text[i] == '`')
            {
                int tickLen = CountRepeatedChar(text, i, '`');
                int inlineEnd = FindClosingInlineCodeSpan(text, i + tickLen, tickLen);
                if (inlineEnd >= 0)
                {
                    if (i > proseStart)
                    {
                        segments.Add((text[proseStart..i], false));
                    }

                    segments.Add((text[i..inlineEnd], true));
                    i = inlineEnd;
                    proseStart = i;
                    continue;
                }

                i += tickLen;
                continue;
            }

            i++;
        }

        if (proseStart < text.Length)
        {
            segments.Add((text[proseStart..], false));
        }

        return segments;
    }

    private static bool TryMatchFencedCodeBlock(string text, int lineStart, out int blockEnd)
    {
        blockEnd = -1;
        int pos = lineStart;
        while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t'))
        {
            pos++;
        }

        if (pos >= text.Length || (text[pos] != '`' && text[pos] != '~'))
        {
            return false;
        }

        char fenceChar = text[pos];
        int fenceLen = CountRepeatedChar(text, pos, fenceChar);
        if (fenceLen < MinFenceBackticksOrTildes)
        {
            return false;
        }

        int openLineEnd = text.IndexOf('\n', pos + fenceLen);
        if (openLineEnd < 0)
        {
            openLineEnd = text.Length;
        }

        if (fenceChar == '`' &&
            text.AsSpan(pos + fenceLen, openLineEnd - (pos + fenceLen)).IndexOf('`') >= 0)
        {
            return false;
        }

        if (openLineEnd == text.Length)
        {
            blockEnd = text.Length;
            return true;
        }

        int cursor = openLineEnd + 1;
        while (cursor < text.Length)
        {
            int nextNewline = text.IndexOf('\n', cursor);
            int curLineEnd = nextNewline < 0 ? text.Length : nextNewline;

            int closePos = cursor;
            while (closePos < curLineEnd && (text[closePos] == ' ' || text[closePos] == '\t'))
            {
                closePos++;
            }

            if (closePos < curLineEnd && text[closePos] == fenceChar)
            {
                int closeLen = CountRepeatedChar(text, closePos, fenceChar);
                if (closeLen >= fenceLen &&
                    text.AsSpan(closePos + closeLen, curLineEnd - (closePos + closeLen)).IsWhiteSpace())
                {
                    blockEnd = curLineEnd;
                    return true;
                }
            }

            if (nextNewline < 0)
            {
                break;
            }

            cursor = nextNewline + 1;
        }

        blockEnd = text.Length;
        return true;
    }

    private static int FindClosingInlineCodeSpan(string text, int startIndex, int tickLen)
    {
        int i = startIndex;
        while (i < text.Length)
        {
            if (text[i] == '\n' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                return -1;
            }

            if (text[i] == '`')
            {
                int runLen = CountRepeatedChar(text, i, '`');
                if (runLen == tickLen)
                {
                    return i + runLen;
                }

                i += runLen;
                continue;
            }

            i++;
        }

        return -1;
    }

    private static int CountRepeatedChar(string text, int startIndex, char ch)
    {
        int i = startIndex;
        while (i < text.Length && text[i] == ch)
        {
            i++;
        }

        return i - startIndex;
    }

    internal static string ApplyManifestProblemStatementOverrides(
        string problemStatement,
        BenchmarkManifestEntry manifestEntry)
    {
        ArgumentNullException.ThrowIfNull(manifestEntry);

        var result = problemStatement;
        if (manifestEntry.StripExternalImages)
        {
            result = StripExternalMarkdownImages(result);
        }

        if (!string.IsNullOrWhiteSpace(manifestEntry.ProblemStatementAddendum))
        {
            var normalizedAddendum = manifestEntry.ProblemStatementAddendum.Trim().Replace("\r\n", "\n", StringComparison.Ordinal);
            var normalizedCurrent = result.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (!normalizedCurrent.Contains(normalizedAddendum, StringComparison.Ordinal))
            {
                result = string.IsNullOrWhiteSpace(result)
                    ? normalizedAddendum
                    : $"{result.TrimEnd()}\n\n{normalizedAddendum}";
            }
        }

        return result;
    }
}
