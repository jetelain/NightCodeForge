using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Diagnostics;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Agents.Tools.EditorConfig;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using Xunit;

namespace NightCodeForge.Agents.Tests;

public sealed class Step1191EditorConfigAndDoctorTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    private string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ncf-step1191-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [Fact]
    public void EditorConfigFileApplier_ResolveTargetEol_AppliesPriorityOrderOverWslUncPaths()
    {
        var applier = new EditorConfigFileApplier();
        const string wslBatPath = @"\\wsl.localhost\Ubuntu\home\user\repo\build.bat";
        const string wslCsPath = @"\\wsl.localhost\Ubuntu\home\user\repo\Program.cs";

        // 1. Explicit end_of_line wins even on WSL UNC paths or .bat files
        var explicitCrLf = applier.ApplyFormatting("echo hi\necho bye\n", new EditorConfigSettings(EndOfLine: EndOfLine.CrLf), targetPath: wslBatPath);
        Assert.Contains("\r\n", explicitCrLf, StringComparison.Ordinal);

        var explicitLfOnBat = applier.ApplyFormatting("echo hi\r\necho bye\r\n", new EditorConfigSettings(EndOfLine: EndOfLine.Lf), targetPath: wslBatPath);
        Assert.DoesNotContain("\r\n", explicitLfOnBat, StringComparison.Ordinal);

        // 2. Unconfigured .bat / .cmd defaults to CRLF even under WSL UNC
        var unconfiguredBat = applier.ApplyFormatting("echo a\necho b\n", new EditorConfigSettings(), targetPath: wslBatPath);
        Assert.Equal("echo a\r\necho b\r\n", unconfiguredBat);

        // 3. Unconfigured existing CRLF sample preserves CRLF even on WSL UNC path
        var existingCrLfSample = "var a = 1;\r\nvar b = 2;\r\n";
        var preservedCrLf = applier.ApplyFormatting("var a = 1;\nvar b = 3;\n", new EditorConfigSettings(), existingContent: existingCrLfSample, targetPath: wslCsPath);
        Assert.Equal("var a = 1;\r\nvar b = 3;\r\n", preservedCrLf);

        // 4. Unconfigured new file defaults to LF
        var newFile = applier.ApplyFormatting("var a = 1;\n", new EditorConfigSettings(), existingContent: null, targetPath: @"C:\repo\Program.cs");
        Assert.DoesNotContain("\r\n", newFile, StringComparison.Ordinal);
    }

    [Fact]
    public void EditorConfigFileApplier_PreservesTabsInsideMultilineCSharpRawAndVerbatimLiterals()
    {
        var applier = new EditorConfigFileApplier();
        var input = string.Join(
            "\n",
            "class Demo",
            "{",
            "\tvoid M()",
            "\t{",
            "\t\tvar verbatim = @\"line1",
            "\t\tindented-verbatim\";",
            "\t\tvar raw = \"\"\"",
            "\t\traw-tabbed",
            "\t\t\"\"\";",
            "\t\tvar interp = $$\"\"\"",
            "\t\t{{x}}\tkept",
            "\t\t\"\"\";",
            "\t}",
            "}");

        var formatted = applier.ApplyFormatting(
            input,
            new EditorConfigSettings(IndentStyle: IndentStyle.Space, IndentSize: 4),
            targetPath: "Demo.cs");

        var lines = formatted.Split('\n');
        Assert.Contains(lines, l => l.StartsWith("        var verbatim", StringComparison.Ordinal));
        Assert.Contains("\t\tindented-verbatim\";", lines);
        Assert.Contains("\t\traw-tabbed", lines);
        Assert.Contains("\t\t{{x}}\tkept", lines);
    }

    [Fact]
    public void EditorConfigFileApplier_PreservesTabsInsideInterpolatedVerbatimStringsWithQuotedExpressions()
    {
        var applier = new EditorConfigFileApplier();
        var input = string.Join(
            "\n",
            "class Demo",
            "{",
            "\tvoid M()",
            "\t{",
            "\t\tvar first = $@\"line1 {Format(\"quoted\")}",
            "\t\t{{escaped}}",
            "\t\tafter-quoted-expr\";",
            "\t\tvar second = @$\"start",
            "\t\t{Format(\"two\")}",
            "\t\tafter-second-expr\";",
            "\t\tvar outside = 1;",
            "\t}",
            "}");

        var formatted = applier.ApplyFormatting(
            input,
            new EditorConfigSettings(IndentStyle: IndentStyle.Space, IndentSize: 4),
            targetPath: "Demo.cs");

        var lines = formatted.Split('\n');
        Assert.Contains(lines, l => l.StartsWith("        var first", StringComparison.Ordinal));
        Assert.Contains("\t\t{{escaped}}", lines);
        Assert.Contains("\t\tafter-quoted-expr\";", lines);
        Assert.Contains(lines, l => l.StartsWith("        var second", StringComparison.Ordinal));
        Assert.Contains("\t\t{Format(\"two\")}", lines);
        Assert.Contains("\t\tafter-second-expr\";", lines);
        Assert.Contains("        var outside = 1;", lines);
    }

    [Fact]
    public void EditorConfigFileApplier_EncodeBomBehavior_PreservesOrStripsAccordingToCharset()
    {
        var applier = new EditorConfigFileApplier();

        // preserveUtf8Bom=true and unset Charset -> keeps EF BB BF preamble
        var preservedBytes = applier.ApplyFormattingAndEncode(
            "var x = 1;\n",
            new EditorConfigSettings(Charset: null),
            preserveUtf8Bom: true);
        Assert.True(preservedBytes.Length >= 3);
        Assert.Equal(0xEF, preservedBytes[0]);
        Assert.Equal(0xBB, preservedBytes[1]);
        Assert.Equal(0xBF, preservedBytes[2]);

        // explicit utf-8 (without BOM) overrides preserveUtf8Bom and strips EF BB BF
        var strippedBytes = applier.ApplyFormattingAndEncode(
            "var x = 1;\n",
            new EditorConfigSettings(Charset: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)),
            preserveUtf8Bom: true);
        Assert.False(strippedBytes.Length >= 3 && strippedBytes[0] == 0xEF && strippedBytes[1] == 0xBB && strippedBytes[2] == 0xBF);
    }

    [Fact]
    public async Task WorkspaceFileToolModule_WriteAndEdit_PreserveExistingUtf8BomUnlessCharsetConfigured()
    {
        var tempDir = CreateTempDir();
        var subNoCharset = Path.Combine(tempDir, "no-charset");
        var subUtf8Charset = Path.Combine(tempDir, "utf8-charset");
        Directory.CreateDirectory(subNoCharset);
        Directory.CreateDirectory(subUtf8Charset);

        await File.WriteAllTextAsync(Path.Combine(subNoCharset, ".editorconfig"), "root = true\n[*]\nindent_style = space\nindent_size = 4\n");
        await File.WriteAllTextAsync(Path.Combine(subUtf8Charset, ".editorconfig"), "root = true\n[*]\ncharset = utf-8\nindent_style = space\n");

        var bomPrefix = new byte[] { 0xEF, 0xBB, 0xBF };
        var bomFile1 = Path.Combine(subNoCharset, "KeepBom.cs");
        await File.WriteAllBytesAsync(bomFile1, [.. bomPrefix, .. Encoding.UTF8.GetBytes("int a = 1;\n")]);

        var bomFile2 = Path.Combine(subUtf8Charset, "StripBom.cs");
        await File.WriteAllBytesAsync(bomFile2, [.. bomPrefix, .. Encoding.UTF8.GetBytes("int b = 1;\n")]);

        var fileMountTable = new SandboxMountTable(
            "/workspace",
            [new VirtualMountEntry("workspace", "/workspace", tempDir, tempDir, isReadOnly: false)]);
        var scopeDescriptor = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.BareHost,
            SandboxSecurityTier.Standard,
            fileMountTable,
            workspaceId: 1);
        var scope = new CanonicalToolScope(tempDir, SandboxScope: scopeDescriptor);
        var module = new WorkspaceFileToolModule(
            scope,
            new SandboxPathResolver(scopeDescriptor),
            new EditorConfigService(Microsoft.Extensions.Logging.Abstractions.NullLogger<NightCodeForge.Agents.Tools.EditorConfig.EditorConfigService>.Instance),
            new EditorConfigFileApplier(),
            NullLogger.Instance);

        await module.EditAsync(bomFile1, "int a = 1;", "int a = 2;");
        var afterEditKeep = await File.ReadAllBytesAsync(bomFile1);
        Assert.Equal(0xEF, afterEditKeep[0]);
        Assert.Equal(0xBB, afterEditKeep[1]);
        Assert.Equal(0xBF, afterEditKeep[2]);

        await module.WriteAsync(bomFile1, "int a = 3;\n");
        var afterWriteKeep = await File.ReadAllBytesAsync(bomFile1);
        Assert.Equal(0xEF, afterWriteKeep[0]);
        Assert.Equal(0xBB, afterWriteKeep[1]);
        Assert.Equal(0xBF, afterWriteKeep[2]);

        await module.EditAsync(bomFile2, "int b = 1;", "int b = 2;");
        var afterEditStrip = await File.ReadAllBytesAsync(bomFile2);
        Assert.NotEqual(0xEF, afterEditStrip[0]);
    }

    [Fact]
    public void EnvironmentDoctorProbe_GatesMountsToContainer_RemovesTruncation_AndRequiresDotnetInfo()
    {
        var table = new SandboxMountTable(
            "/workspace",
            [
                new VirtualMountEntry("workspace", "/workspace", "/repo", "/repo", isReadOnly: false)
            ]);

        var containerScope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            table,
            workspaceId: 1);

        var wslScope = containerScope with { ExecutionMode = ExecutionMode.WslDirect };
        var bareScope = containerScope with { ExecutionMode = ExecutionMode.BareHost };
        var expectedMounts = new List<EnvironmentMountInfo>
        {
            new("/repo", "/workspace", IsReadOnly: false)
        };

        var containerScript = EnvironmentDoctorProbe.BuildScript(containerScope, expectedMounts, ExecutionTier.ContainerSandbox, isWindowsOverride: false);
        Assert.Contains("/cache/nuget", containerScript, StringComparison.Ordinal);
        Assert.Contains("/cache/cargo", containerScript, StringComparison.Ordinal);
        Assert.Contains("dotnet --list-sdks", containerScript, StringComparison.Ordinal);
        Assert.Contains("dotnet nuget list source", containerScript, StringComparison.Ordinal);
        Assert.Contains("dotnet --info", containerScript, StringComparison.Ordinal);
        Assert.DoesNotContain("head -n 20", containerScript, StringComparison.Ordinal);
        Assert.DoesNotContain("Select-Object -First 20", containerScript, StringComparison.Ordinal);

        var wslScript = EnvironmentDoctorProbe.BuildScript(wslScope, expectedMounts, ExecutionTier.WslDirect, isWindowsOverride: false);
        Assert.DoesNotContain("/cache/nuget", wslScript, StringComparison.Ordinal);
        Assert.Contains("MOUNTS_SKIPPED=WslDirect", wslScript, StringComparison.Ordinal);

        var bareWinScript = EnvironmentDoctorProbe.BuildScript(bareScope, expectedMounts, ExecutionTier.BareHost, isWindowsOverride: true);
        Assert.Contains("MOUNTS_SKIPPED=BareHost", bareWinScript, StringComparison.Ordinal);
        Assert.DoesNotContain("Select-Object -First 20", bareWinScript, StringComparison.Ordinal);

        var missingDotnetOutput = string.Join(
            "\n",
            EnvironmentDoctorProbe.IcuMarker,
            "INVARIANT=unset",
            "LANG=C.UTF-8",
            "LC_ALL=unset",
            "ICU_LIB=libicui18n.so.74;/usr/lib/libicui18n.so.74",
            "bash: dotnet: command not found");

        var missingItems = EnvironmentDoctorProbe.ParseOutput(missingDotnetOutput, string.Empty, 0, containerScope, ExecutionTier.ContainerSandbox);
        var missingIcuCheck = Assert.Single(missingItems);
        Assert.Equal(DoctorCheckStatus.Failed, missingIcuCheck.Status);

        var validDotnetOutput = string.Join(
            "\n",
            EnvironmentDoctorProbe.IcuMarker,
            "INVARIANT=unset",
            "LANG=C.UTF-8",
            "LC_ALL=unset",
            "ICU_LIB=libicui18n.so.74;/usr/lib/libicui18n.so.74",
            "10.0.100 [/usr/share/dotnet/sdk]");

        var okItems = EnvironmentDoctorProbe.ParseOutput(validDotnetOutput, string.Empty, 0, containerScope, ExecutionTier.ContainerSandbox);
        var okIcuCheck = Assert.Single(okItems);
        Assert.Equal(DoctorCheckStatus.Passed, okIcuCheck.Status);
    }
}
