using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Datasets;

/// <summary>
/// Detects double-encoded UTF-8-as-Windows-1252 mojibake sequences in loaded or merged benchmark instances
/// so corrupted local dataset materializations fail fast before container verification.
/// </summary>
public static class BenchmarkDatasetEncodingGuard
{
    public const string DoubleEncodedUtf8Bom = "\u00EF\u00BB\u00BF";
    public const string DoubleEncodedBoxDrawing = "\u00E2\u201D";
    public const string DoubleEncodedBoxDrawingExtended = "\u00E2\u2022";
    public const string DoubleEncodedPunctuation = "\u00E2\u20AC";
    public const string DoubleEncodedFullwidth = "\u00EF\u00BC";
    public const string DoubleEncodedFullwidthExtended = "\u00EF\u00BD";

    private static readonly (string Pattern, string Description)[] MojibakeSignatures =
    [
        (DoubleEncodedUtf8Bom, "double-encoded UTF-8 BOM (EF BB BF)"),
        (DoubleEncodedBoxDrawing, "double-encoded box-drawing character"),
        (DoubleEncodedBoxDrawingExtended, "double-encoded box-drawing character (E2 95)"),
        (DoubleEncodedPunctuation, "double-encoded UTF-8 punctuation"),
        (DoubleEncodedFullwidth, "double-encoded UTF-8 fullwidth character"),
        (DoubleEncodedFullwidthExtended, "double-encoded UTF-8 fullwidth character (EF BD)")
    ];

    public static bool TryDetectMojibake(
        BenchmarkInstance instance,
        out string? fieldName,
        out string? signatureDescription)
    {
        ArgumentNullException.ThrowIfNull(instance);

        (string FieldName, string? Value)[] scalarFields =
        [
            (BenchmarkDatasetConstants.FieldPatch, instance.GoldPatch),
            (BenchmarkDatasetConstants.FieldTestPatch, instance.TestPatch),
            (BenchmarkDatasetConstants.FieldCandidatePatch, instance.CandidatePatch),
            (BenchmarkDatasetConstants.FieldTaskSpecification, instance.TaskSpecification),
            (BenchmarkDatasetConstants.FieldProblemStatement, instance.ProblemStatement),
            (BenchmarkDatasetConstants.FieldHintsText, instance.HintsText),
            (BenchmarkDatasetConstants.FieldCustomTestCommand, instance.CustomTestCommand)
        ];

        foreach (var (name, value) in scalarFields)
        {
            if (TryMatchSignature(value, out signatureDescription))
            {
                fieldName = name;
                return true;
            }
        }

        foreach (var item in instance.FailToPass)
        {
            if (TryMatchSignature(item, out signatureDescription))
            {
                fieldName = BenchmarkDatasetConstants.FieldFailToPass;
                return true;
            }
        }

        foreach (var item in instance.PassToPass)
        {
            if (TryMatchSignature(item, out signatureDescription))
            {
                fieldName = BenchmarkDatasetConstants.FieldPassToPass;
                return true;
            }
        }

        foreach (var finding in instance.ExpectedFindings)
        {
            if (TryMatchSignature(finding.FilePath, out signatureDescription) ||
                TryMatchSignature(finding.SymbolOrLineHint, out signatureDescription) ||
                TryMatchSignature(finding.Summary, out signatureDescription))
            {
                fieldName = BenchmarkDatasetConstants.FieldExpectedFindings;
                return true;
            }

            foreach (var keyword in finding.Keywords)
            {
                if (TryMatchSignature(keyword, out signatureDescription))
                {
                    fieldName = BenchmarkDatasetConstants.FieldExpectedFindings;
                    return true;
                }
            }
        }

        fieldName = null;
        signatureDescription = null;
        return false;
    }

    public static void ValidateOrThrow(BenchmarkInstance instance, string datasetPath)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if (TryDetectMojibake(instance, out var fieldName, out var signatureDescription))
        {
            throw new BenchmarkDatasetException(
                $"Detected UTF-8 mojibake ({signatureDescription}) in field '{fieldName}' of instance '{instance.InstanceId}' in '{datasetPath}'. " +
                "Re-materialize the dataset cleanly in UTF-8 without BOM using 'ncf-bench dataset merge'.",
                datasetPath,
                instance.InstanceId);
        }
    }

    private static bool TryMatchSignature(string? value, out string? signatureDescription)
    {
        if (!string.IsNullOrEmpty(value))
        {
            foreach (var (pattern, description) in MojibakeSignatures)
            {
                if (value.Contains(pattern, StringComparison.Ordinal))
                {
                    signatureDescription = description;
                    return true;
                }
            }
        }

        signatureDescription = null;
        return false;
    }
}
