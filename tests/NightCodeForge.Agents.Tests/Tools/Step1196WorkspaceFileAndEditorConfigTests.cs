using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Agents.Tools.EditorConfig;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using Xunit;

namespace NightCodeForge.Agents.Tests;

public sealed class Step1196WorkspaceFileAndEditorConfigTests : IDisposable
{
    private readonly string _workspaceRoot;
    private readonly ISandboxPathResolver _pathResolver;
    private readonly IEditorConfigService _editorConfigService;
    private readonly IEditorConfigFileApplier _editorConfigFileApplier = new EditorConfigFileApplier();

    public Step1196WorkspaceFileAndEditorConfigTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"ncf-step1196-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);

        var scope = new CanonicalToolScope(_workspaceRoot, WorkspaceId: 1, TaskId: 1196);
        _pathResolver = new WorkspacePathResolverSandboxAdapter(scope, TestPathResolver.Create(), NullLogger.Instance);
        _editorConfigService = new EditorConfigService(NullLogger<EditorConfigService>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

    private WorkspaceFileToolModule CreateModule() =>
        new(
            new CanonicalToolScope(_workspaceRoot, WorkspaceId: 1, TaskId: 1196),
            _pathResolver,
            _editorConfigService,
            _editorConfigFileApplier,
            NullLogger.Instance);

    [Theory]
    [InlineData("workflow.yml", "jobs:\r\n  build:\r\n    runs-on: ubuntu-latest\r\n", "jobs:\n  build:\n    runs-on: ubuntu-latest", "jobs:\n  build:\n    runs-on: windows-latest")]
    [InlineData("workflow.yaml", "steps:\r\n  - run: echo hi\r\n", "steps:\n  - run: echo hi", "steps:\n  - run: echo bye")]
    [InlineData("app.py", "def greet():\r\n    return 'hi'\r\n", "def greet():\n    return 'hi'", "def greet():\n    return 'hello'")]
    [InlineData("App.cs", "class App\r\n{\r\n    int X => 1;\r\n}\r\n", "class App\n{\n    int X => 1;\n}", "class App\n{\n    int X => 2;\n}")]
    [InlineData("Page.razor", "<div>\r\n    <span>Old</span>\r\n</div>\r\n", "<div>\n    <span>Old</span>\n</div>", "<div>\n    <span>New</span>\n</div>")]
    [InlineData("App.csproj", "<Project>\r\n  <PropertyGroup>\r\n    <TargetFramework>net9.0</TargetFramework>\r\n  </PropertyGroup>\r\n</Project>\r\n", "<Project>\n  <PropertyGroup>\n    <TargetFramework>net9.0</TargetFramework>\n  </PropertyGroup>\n</Project>", "<Project>\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>")]
    [InlineData("App.slnx", "<Solution>\r\n  <Project Path=\"App.csproj\" />\r\n</Solution>\r\n", "<Solution>\n  <Project Path=\"App.csproj\" />\n</Solution>", "<Solution>\n  <Project Path=\"Web.csproj\" />\n</Solution>")]
    public async Task EditAsync_ReplaceAllFalse_NormalizesLfAgainstCrlf_AndPreservesCrlfWithoutDoubleCr(
        string fileName,
        string initialContent,
        string oldText,
        string newText)
    {
        var filePath = Path.Combine(_workspaceRoot, fileName);
        await File.WriteAllTextAsync(filePath, initialContent);

        var module = CreateModule();
        var result = await module.EditAsync(fileName, oldText, newText, replaceAll: false);

        Assert.Contains("Successfully applied 1 edit(s)", result);
        var updated = await File.ReadAllTextAsync(filePath);
        Assert.Contains("\r\n", updated, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\r\n", updated, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", updated.Replace("\r\n", string.Empty, StringComparison.Ordinal));
        Assert.Equal(newText.Replace("\n", "\r\n", StringComparison.Ordinal), updated.TrimEnd('\r', '\n'));
    }

    [Fact]
    public async Task EditAsync_ReplaceAllFalse_NormalizesMultilineNewText_WhenOldTextIsSingleLine_AndCanonicalizesMixedEols()
    {
        var crlfFile = Path.Combine(_workspaceRoot, "SingleToMulti.cs");
        await File.WriteAllTextAsync(crlfFile, "class C\r\n{\r\n    int A = 1;\r\n}\r\n");

        var module = CreateModule();
        var res = await module.EditAsync(
            "SingleToMulti.cs",
            "    int A = 1;",
            "    int A = 1;\r\n    int B = 2;\n    int C = 3;",
            replaceAll: false);

        Assert.Contains("Successfully applied 1 edit(s)", res);
        var updated = await File.ReadAllTextAsync(crlfFile);
        Assert.DoesNotContain("\r\r\n", updated, StringComparison.Ordinal);
        Assert.Equal("class C\r\n{\r\n    int A = 1;\r\n    int B = 2;\r\n    int C = 3;\r\n}\r\n", updated);
    }

    [Fact]
    public async Task EditAsync_ReplaceAllFalse_RejectsEmptyOldTextConsistently()
    {
        var filePath = Path.Combine(_workspaceRoot, "EmptyOld.cs");
        await File.WriteAllTextAsync(filePath, "int x = 1;\n");

        var module = CreateModule();
        var res = await module.EditAsync("EmptyOld.cs", string.Empty, "int y = 2;", replaceAll: false);

        Assert.Contains("oldText cannot be empty", res);
    }

    [Fact]
    public async Task EditAsync_FuzzyIndentation_PreservesOutdentedClosingBracesAndElse_WithSpacesAndTabs()
    {
        var module = CreateModule();

        // Space-indented file: file base is 12 spaces, oldText starts at 4 spaces, closing '}' and 'else' are outdented to 0
        var spaceFile = Path.Combine(_workspaceRoot, "OutdentSpaces.cs");
        await File.WriteAllTextAsync(
            spaceFile,
            "class C\n{\n    void M(bool b)\n    {\n        if (b)\n        {\n            DoA();\n        }\n        else\n        {\n            DoB();\n        }\n    }\n}\n");

        var spaceRes = await module.EditAsync(
            "OutdentSpaces.cs",
            "    DoA();\n}\nelse\n{\n    DoB();",
            "    DoA2();\n}\nelse\n{\n    DoB2();");

        Assert.Contains("Successfully applied 1 edit(s)", spaceRes);
        var updatedSpaces = await File.ReadAllTextAsync(spaceFile);
        Assert.Equal(
            "class C\n{\n    void M(bool b)\n    {\n        if (b)\n        {\n            DoA2();\n        }\n        else\n        {\n            DoB2();\n        }\n    }\n}\n",
            updatedSpaces);

        // Tab-indented file: file base is 3 tabs, oldText starts at 2 tabs, closing '}' outdented to 1 tab
        var tabFile = Path.Combine(_workspaceRoot, "OutdentTabs.cs");
        await File.WriteAllTextAsync(tabFile, "class C\n{\n\tvoid M()\n\t{\n\t\tif (true)\n\t\t{\n\t\t\tDoA();\n\t\t}\n\t}\n}\n");

        var tabRes = await module.EditAsync(
            "OutdentTabs.cs",
            "\t\tDoA();\n\t}",
            "\t\tDoA2();\n\t\tDoA3();\n\t}");

        Assert.Contains("Successfully applied 1 edit(s)", tabRes);
        var updatedTabs = await File.ReadAllTextAsync(tabFile);
        Assert.Equal("class C\n{\n\tvoid M()\n\t{\n\t\tif (true)\n\t\t{\n\t\t\tDoA2();\n\t\t\tDoA3();\n\t\t}\n\t}\n}\n", updatedTabs);

        // Outdent exceeding file base indent clamps resulting column at 0
        var clampFile = Path.Combine(_workspaceRoot, "ClampZero.cs");
        await File.WriteAllTextAsync(clampFile, "  Line1();\nLine2();\n");

        var clampRes = await module.EditAsync(
            "ClampZero.cs",
            "        Line1();\n    Line2();",
            "        Line1Updated();\nLine2Updated();");

        Assert.Contains("Successfully applied 1 edit(s)", clampRes);
        var updatedClamp = await File.ReadAllTextAsync(clampFile);
        Assert.Equal("  Line1Updated();\nLine2Updated();\n", updatedClamp);
    }

    [Fact]
    public async Task EditAsync_FuzzyIndentation_MaintainsBlankLineParity_AndHandlesEmptyNewTextDeletion()
    {
        var module = CreateModule();

        // 1. Symmetric blank lines in oldText and newText must NOT duplicate existing blank lines
        var symFile = Path.Combine(_workspaceRoot, "SymmetricBlanks.cs");
        await File.WriteAllTextAsync(symFile, "class C\n{\n\n    void M() {}\n\n}\n");
        var symRes = await module.EditAsync(
            "SymmetricBlanks.cs",
            "\n  void M() {}\n",
            "\n  void M() { return; }\n");
        Assert.Contains("Successfully applied 1 edit(s)", symRes);
        Assert.Equal("class C\n{\n\n    void M() { return; }\n\n}\n", await File.ReadAllTextAsync(symFile));

        // 2. Intentional blank-line addition in newText is preserved
        var addFile = Path.Combine(_workspaceRoot, "AddBlanks.cs");
        await File.WriteAllTextAsync(addFile, "class C\n{\n    void M() {}\n}\n");
        var addRes = await module.EditAsync(
            "AddBlanks.cs",
            "\tvoid M() {}",
            "\n\tvoid M() { return; }\n");
        Assert.Contains("Successfully applied 1 edit(s)", addRes);
        Assert.Equal("class C\n{\n\n    void M() { return; }\n\n}\n", await File.ReadAllTextAsync(addFile));

        // 3. Intentional blank-line deletion in newText removes matching source blank lines
        var delBlankFile = Path.Combine(_workspaceRoot, "DelBlanks.cs");
        await File.WriteAllTextAsync(delBlankFile, "class C\n{\n\n    void M() {}\n\n}\n");
        var delBlankRes = await module.EditAsync(
            "DelBlanks.cs",
            "\n  void M() {}\n",
            "  void M() { return; }");
        Assert.Contains("Successfully applied 1 edit(s)", delBlankRes);
        Assert.Equal("class C\n{\n    void M() { return; }\n}\n", await File.ReadAllTextAsync(delBlankFile));

        // 4. Empty newText deletes matched lines without inserting a stray blank line
        var delLineFile = Path.Combine(_workspaceRoot, "DelLine.cs");
        await File.WriteAllTextAsync(delLineFile, "class C\n{\n    void Dead() {}\n}\n");
        var delLineRes = await module.EditAsync(
            "DelLine.cs",
            "\tvoid Dead() {}",
            string.Empty);
        Assert.Contains("Successfully applied 1 edit(s)", delLineRes);
        Assert.Equal("class C\n{\n}\n", await File.ReadAllTextAsync(delLineFile));
    }

    [Fact]
    public void EditorConfigService_RequiresLogger_AndThrowsOnNull()
    {
        Assert.Throws<ArgumentNullException>(() => new EditorConfigService(null!));
    }

    [Fact]
    public async Task EditorConfigService_LogsParseErrors_AndInvalidatesOnAncestorEditAndCloserFileAddition()
    {
        var logger = new RecordingTypedLogger<EditorConfigService>();
        var service = new EditorConfigService(logger);

        // 1. Parse error logs warning cleanly instead of silent catch
        var badResult = await service.GetSettingsForPathAsync("invalid\0path.cs");
        Assert.Null(badResult.IndentSize);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Failed to parse .editorconfig", StringComparison.Ordinal));

        // 2. Cache invalidates on edit to existing ancestor .editorconfig
        var rootConfig = Path.Combine(_workspaceRoot, ".editorconfig");
        var subDir = Path.Combine(_workspaceRoot, "src", "Feature");
        Directory.CreateDirectory(subDir);
        var targetFile = Path.Combine(subDir, "Demo.cs");

        await File.WriteAllTextAsync(rootConfig, "root = true\n[*.cs]\nindent_size = 2\n");
        var initial = await service.GetSettingsForPathAsync(targetFile);
        Assert.Equal(2, initial.IndentSize);

        await File.WriteAllTextAsync(rootConfig, "root = true\n[*.cs]\nindent_size = 4\n");
        var afterEdit = await service.GetSettingsForPathAsync(targetFile);
        Assert.Equal(4, afterEdit.IndentSize);

        // 3. Cache invalidates when a closer .editorconfig is added
        var closerConfig = Path.Combine(subDir, ".editorconfig");
        await File.WriteAllTextAsync(closerConfig, "[*.cs]\nindent_size = 8\n");
        var afterCloserAdd = await service.GetSettingsForPathAsync(targetFile);
        Assert.Equal(8, afterCloserAdd.IndentSize);

        // 4. Bounded LRU cache evicts oldest entries cleanly beyond MaxCacheEntries (512) without failing
        for (int i = 0; i < 520; i++)
        {
            var nthFile = Path.Combine(subDir, $"File{i}.cs");
            var nthSettings = await service.GetSettingsForPathAsync(nthFile);
            Assert.Equal(8, nthSettings.IndentSize);
        }
    }

    private sealed class RecordingTypedLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
