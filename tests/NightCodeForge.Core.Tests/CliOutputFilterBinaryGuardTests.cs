using Moq;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Filtering;

namespace NightCodeForge.Core.Tests;

public sealed class CliOutputFilterBinaryGuardTests
{
    [Fact]
    public void FormatCommandOutput_ShortBinaryPayload_SkipsFilter_SetsTruncated_AndOmitsTextFooter()
    {
        var strictRegistry = new Mock<ICliOutputFilterRegistry>(MockBehavior.Strict);
        var shortBinary = "DOTNET\0\x01\x02\x03\uFFFD\uFFFD\uFFFD";
        Assert.True(shortBinary.Length <= WorkflowDefaults.MaxToolInlineChars);

        var (output, wasSmartFiltered, wasTruncated) = CliOutputFilterHelpers.FormatCommandOutput(
            strictRegistry.Object,
            originalCommand: "dotnet test",
            translatedCommand: null,
            isSuccess: true,
            prefix: "Exit Code: 0\n",
            rawBody: shortBinary,
            footer: "\n[Full output : /tmp/bash-1.txt (14 chars), use grep/rg/sed to extract additional informations]",
            workspaceRoot: "/workspace",
            enableSmartFilter: true,
            maxInlineChars: WorkflowDefaults.MaxToolInlineChars);

        Assert.False(wasSmartFiltered);
        Assert.True(wasTruncated);
        Assert.StartsWith("Exit Code: 0\n", output);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, output);
        Assert.Contains(BinaryContentDetector.BinaryOutputActionableHint, output);
        Assert.DoesNotContain("use grep/rg/sed", output);
        Assert.DoesNotContain("DOTNET", output);
        strictRegistry.VerifyNoOtherCalls();
    }

    [Fact]
    public void FormatCommandOutput_WhenSmartFilterDisabled_StillBlocksBinaryOutput()
    {
        var binaryBody = new string('\uFFFD', 60) + "coverage-header";
        var (output, wasSmartFiltered, wasTruncated) = CliOutputFilterHelpers.FormatCommandOutput(
            CliOutputFilterRegistry.Default,
            originalCommand: "cat output.coverage",
            translatedCommand: null,
            isSuccess: false,
            prefix: "Exit Code: 1\n",
            rawBody: binaryBody,
            footer: string.Empty,
            workspaceRoot: "/workspace",
            enableSmartFilter: false,
            maxInlineChars: WorkflowDefaults.MaxToolInlineChars);

        Assert.False(wasSmartFiltered);
        Assert.True(wasTruncated);
        Assert.StartsWith("Exit Code: 1\n", output);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, output);
        Assert.DoesNotContain("coverage-header", output);
    }

    [Fact]
    public void FormatCommandOutput_RespectsSmallMaxInlineCharsCap()
    {
        var binaryBody = new string('\uFFFD', 80);
        const int tightLimit = 64;

        var (output, wasSmartFiltered, wasTruncated) = CliOutputFilterHelpers.FormatCommandOutput(
            CliOutputFilterRegistry.Default,
            originalCommand: "cat dump.bin",
            translatedCommand: null,
            isSuccess: true,
            prefix: "Exit Code: 0\n",
            rawBody: binaryBody,
            footer: string.Empty,
            workspaceRoot: "/workspace",
            enableSmartFilter: true,
            maxInlineChars: tightLimit);

        Assert.False(wasSmartFiltered);
        Assert.True(wasTruncated);
        Assert.True(output.Length <= tightLimit);
        Assert.StartsWith("Exit Code: 0\n", output);
    }

    [Fact]
    public void FilterPrimingOutput_ShortAndLongBinaryPayloads_SubstituteBinaryNoticeAndPreserveExitPrefix()
    {
        var strictRegistry = new Mock<ICliOutputFilterRegistry>(MockBehavior.Strict);
        var shortBinaryPriming = "Exit Code: 0\n\x01\x02\x03\x04\x05\uFFFD\uFFFD\uFFFD";

        var shortResult = CliOutputFilterHelpers.FilterPrimingOutput(
            strictRegistry.Object,
            "dotnet test",
            shortBinaryPriming,
            isSuccess: true,
            workspaceRoot: "/workspace",
            smartFilteringEnabled: true);

        Assert.StartsWith("Exit Code: 0\n", shortResult);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, shortResult);
        Assert.DoesNotContain("\x01", shortResult, StringComparison.Ordinal);

        var longBinaryPriming = "Exit Code: 2\n" + new string('A', 20_000) + new string('\uFFFD', 200);
        var longResult = CliOutputFilterHelpers.FilterPrimingOutput(
            strictRegistry.Object,
            "dotnet build",
            longBinaryPriming,
            isSuccess: false,
            workspaceRoot: "/workspace",
            smartFilteringEnabled: false);

        Assert.StartsWith("Exit Code: 2\n", longResult);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, longResult);
        Assert.DoesNotContain("AAAA", longResult);
        strictRegistry.VerifyNoOtherCalls();
    }

    [Fact]
    public void FormatCommandOutput_PostFilterBinaryContentLiftedFromBeyondInlineWindow_IsBlocked()
    {
        var tailBinary = new string('\uFFFD', 80) + "TAIL_BINARY_MARKER";
        var mockFilter = new Mock<ICliOutputFilter>(MockBehavior.Strict);
        mockFilter
            .Setup(f => f.FilterOutput(It.IsAny<string>(), "/workspace", It.IsAny<CommandFilterOptions>()))
            .Returns(tailBinary);

        var mockRegistry = new Mock<ICliOutputFilterRegistry>(MockBehavior.Strict);
        mockRegistry
            .Setup(r => r.GetFilter("dotnet test"))
            .Returns(mockFilter.Object);

        var rawBody = new string('A', WorkflowDefaults.MaxToolInlineChars + 100) + tailBinary;
        var (output, wasSmartFiltered, wasTruncated) = CliOutputFilterHelpers.FormatCommandOutput(
            mockRegistry.Object,
            originalCommand: "dotnet test",
            translatedCommand: null,
            isSuccess: true,
            prefix: "Exit Code: 0\n",
            rawBody: rawBody,
            footer: "\n[Full output : /tmp/bash-1.txt, use grep/rg/sed]",
            workspaceRoot: "/workspace",
            enableSmartFilter: true,
            maxInlineChars: WorkflowDefaults.MaxToolInlineChars);

        Assert.False(wasSmartFiltered);
        Assert.True(wasTruncated);
        Assert.StartsWith("Exit Code: 0\n", output);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, output);
        Assert.DoesNotContain("TAIL_BINARY_MARKER", output);
        Assert.DoesNotContain("use grep/rg/sed", output);
    }

    [Fact]
    public void FilterPrimingOutput_VerticalTabAndFormFeedControlPayloads_AreBlockedWhileNormalWhitespacePassesThrough()
    {
        var strictRegistry = new Mock<ICliOutputFilterRegistry>(MockBehavior.Strict);

        var normalWhitespace = "   \r\n\t  ";
        Assert.Equal(normalWhitespace, CliOutputFilterHelpers.FilterPrimingOutput(
            strictRegistry.Object,
            "echo",
            normalWhitespace,
            isSuccess: true,
            workspaceRoot: "/workspace",
            smartFilteringEnabled: true));

        var controlWhitespace = "\v\f\v\f\v\f";
        var blocked = CliOutputFilterHelpers.FilterPrimingOutput(
            strictRegistry.Object,
            "cat dump.bin",
            controlWhitespace,
            isSuccess: true,
            workspaceRoot: "/workspace",
            smartFilteringEnabled: true);

        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, blocked);
        Assert.DoesNotContain('\v', blocked);
        Assert.DoesNotContain('\f', blocked);
        strictRegistry.VerifyNoOtherCalls();
    }
}
