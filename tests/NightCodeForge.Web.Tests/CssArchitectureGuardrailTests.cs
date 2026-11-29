using System.Text;
using System.Text.RegularExpressions;

namespace NightCodeForge.Web.Tests;

public sealed partial class CssArchitectureGuardrailTests
{
    private const int MaxGlobalCssLines = 1000;
    private const int MaxInlineStyleAttributes = 782;

    private static readonly string[] ExpectedCascadeOrder =
    [
        "css/fonts.css",
        "css/theme.css",
        "css/base.css",
        "css/layout.css",
        "css/components.css",
        "NightCodeForge.Web.styles.css"
    ];

    private static readonly HashSet<string> AllowedRuntimeCustomProperties = new(StringComparer.Ordinal)
    {
        "--ws-accent"
    };

    [GeneratedRegex(@"<link\b[^>]*rel\s*=\s*[""']stylesheet[""'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StylesheetLinkRegex();

    [GeneratedRegex(@"href\s*=\s*(?:""(@Assets\[""[^""]+""\]|[^""]+)""|'(@Assets\['[^']+'\]|[^']+)')", RegexOptions.IgnoreCase)]
    private static partial Regex HrefAttributeRegex();

    [GeneratedRegex(@"<style(?:\s|>)", RegexOptions.IgnoreCase)]
    private static partial Regex InlineStyleTagRegex();

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.None)]
    private static partial Regex CssCommentRegex();

    [GeneratedRegex(@"(--[a-zA-Z0-9_-]+)\s*:", RegexOptions.None)]
    private static partial Regex CssCustomPropertyDefinitionRegex();

    [GeneratedRegex(@"var\(\s*(--[a-zA-Z0-9_-]+)", RegexOptions.None)]
    private static partial Regex CssCustomPropertyUsageRegex();

    [GeneratedRegex(@"\bstyle\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineStyleAttributeRegex();

    [GeneratedRegex(@"(?:#[0-9a-fA-F]{3,8}\b|rgba?\s*\([^)]+\))", RegexOptions.IgnoreCase)]
    private static partial Regex HardcodedColorLiteralRegex();

    [GeneratedRegex(@"@\*[\s\S]*?\*@|<!--[\s\S]*?-->", RegexOptions.None)]
    private static partial Regex RazorCommentRegex();

    [GeneratedRegex(@"<([A-Za-z][A-Za-z0-9_]*)\b((?:[^<>""']|""[^""]*""|'[^']*')*)>", RegexOptions.Singleline)]
    private static partial Regex RazorTagRegex();

    [GeneratedRegex(@"\bclass\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlClassAttributeRegex();

    [GeneratedRegex(@"@\((?:[^()""']|""[^""]*""|'[^']*')*\)", RegexOptions.Singleline)]
    private static partial Regex RazorExplicitExpressionRegex();

    [GeneratedRegex(@"^[a-zA-Z_-][a-zA-Z0-9_-]*$", RegexOptions.None)]
    private static partial Regex CssClassIdentifierRegex();

    [GeneratedRegex(@"\.([a-zA-Z_-][a-zA-Z0-9_-]*)", RegexOptions.None)]
    private static partial Regex CssClassSelectorTokenRegex();

    [Fact]
    public void AppRazor_LoadsLayeredStylesheetsInStrictOrder_WithoutAppCssOrBootstrap()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var appRazorPath = Path.Combine(webRoot, "Components", "App.razor");
        Assert.True(File.Exists(appRazorPath), $"Missing App.razor at {appRazorPath}");

        var content = File.ReadAllText(appRazorPath, Encoding.UTF8);

        Assert.DoesNotContain("app.css", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bootstrap", content, StringComparison.OrdinalIgnoreCase);

        var stylesheetHrefs = StylesheetLinkRegex()
            .Matches(content)
            .Select(m => HrefAttributeRegex().Match(m.Value))
            .Where(m => m.Success)
            .Select(m => !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value)
            .ToList();

        var previousIndex = -1;
        foreach (var expectedSheet in ExpectedCascadeOrder)
        {
            var matchedIndex = stylesheetHrefs.FindIndex(href =>
                href.Contains(expectedSheet, StringComparison.Ordinal));

            Assert.True(
                matchedIndex >= 0,
                $"Expected stylesheet '{expectedSheet}' to be linked in App.razor. Found: [{string.Join(", ", stylesheetHrefs)}]");

            Assert.True(
                matchedIndex > previousIndex,
                $"Stylesheet '{expectedSheet}' must appear after previous layer in App.razor cascade order. Found order: [{string.Join(", ", stylesheetHrefs)}]");

            previousIndex = matchedIndex;
        }
    }

    [Fact]
    public void RazorComponents_ContainZeroInlineStyleTags()
    {
        var componentsDir = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "Components");
        var razorFiles = Directory.GetFiles(componentsDir, "*.razor", SearchOption.AllDirectories);
        Assert.NotEmpty(razorFiles);

        var offendingFiles = new List<string>();
        foreach (var file in razorFiles)
        {
            var content = File.ReadAllText(file, Encoding.UTF8);
            if (InlineStyleTagRegex().IsMatch(content))
            {
                offendingFiles.Add(Path.GetRelativePath(componentsDir, file));
            }
        }

        Assert.True(
            offendingFiles.Count == 0,
            $"Found forbidden <style> blocks in Razor components: {string.Join(", ", offendingFiles)}");
    }

    [Fact]
    public void VendorBootstrapDirectory_IsRemoved()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var bootstrapDir = Path.Combine(webRoot, "wwwroot", "lib", "bootstrap");
        var libDir = Path.Combine(webRoot, "wwwroot", "lib");

        Assert.False(Directory.Exists(bootstrapDir), $"Vendor Bootstrap directory must not exist: {bootstrapDir}");
        Assert.False(Directory.Exists(libDir), $"Empty wwwroot/lib directory must not exist: {libDir}");
    }

    [Fact]
    public void GlobalCssFiles_RemainUnderLineCeiling_AndAppCssDoesNotExist()
    {
        var cssDir = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "wwwroot", "css");
        Assert.False(File.Exists(Path.Combine(cssDir, "app.css")), "Monolithic wwwroot/css/app.css must be removed.");

        var globalCssFiles = Directory.GetFiles(cssDir, "*.css", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(globalCssFiles);

        foreach (var file in globalCssFiles)
        {
            var lineCount = File.ReadAllLines(file, Encoding.UTF8).Length;
            Assert.True(
                lineCount <= MaxGlobalCssLines,
                $"Global stylesheet '{Path.GetFileName(file)}' has {lineCount} lines, exceeding ceiling of {MaxGlobalCssLines}.");
        }
    }

    [Fact]
    public void GlobalCssFiles_HaveZeroDuplicateTopLevelSelectors()
    {
        var cssDir = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "wwwroot", "css");
        var globalCssFiles = Directory.GetFiles(cssDir, "*.css", SearchOption.TopDirectoryOnly);

        var occurrencesBySelector = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in globalCssFiles)
        {
            var fileName = Path.GetFileName(file);
            var css = StripComments(File.ReadAllText(file, Encoding.UTF8));
            foreach (var header in ExtractTopLevelBlockHeaders(css))
            {
                if (header.StartsWith('@') || string.Equals(header, ":root", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!occurrencesBySelector.TryGetValue(header, out var locations))
                {
                    locations = [];
                    occurrencesBySelector[header] = locations;
                }

                locations.Add(fileName);
            }
        }

        var duplicates = occurrencesBySelector
            .Where(kvp => kvp.Value.Count > 1)
            .Select(kvp => $"'{kvp.Key}' ({string.Join(", ", kvp.Value)})")
            .ToList();

        Assert.True(
            duplicates.Count == 0,
            $"Found duplicate top-level selectors across global CSS sheets: {string.Join("; ", duplicates)}");
    }

    [Fact]
    public void ThemeCss_ContainsStrictlyRootTokensAndKeyframes()
    {
        var themePath = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "wwwroot", "css", "theme.css");
        Assert.True(File.Exists(themePath), $"Missing theme.css at {themePath}");

        var css = StripComments(File.ReadAllText(themePath, Encoding.UTF8));
        var headers = ExtractTopLevelBlockHeaders(css);
        Assert.NotEmpty(headers);

        var disallowedHeaders = headers
            .Where(h => !string.Equals(h, ":root", StringComparison.Ordinal) &&
                        !h.StartsWith("@keyframes ", StringComparison.Ordinal))
            .ToList();

        Assert.True(
            disallowedHeaders.Count == 0,
            $"theme.css must contain only :root and @keyframes blocks. Found: {string.Join(", ", disallowedHeaders)}");
    }

    [Fact]
    public void AllStylesheets_ReferenceOnlyDefinedCustomProperties()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var themePath = Path.Combine(webRoot, "wwwroot", "css", "theme.css");
        var themeCss = StripComments(File.ReadAllText(themePath, Encoding.UTF8));

        var themeDefinedVars = ExtractDefinedCustomProperties(themeCss);
        Assert.NotEmpty(themeDefinedVars);

        var allCssFiles = Directory.GetFiles(Path.Combine(webRoot, "wwwroot", "css"), "*.css", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(Path.Combine(webRoot, "Components"), "*.razor.css", SearchOption.AllDirectories))
            .ToList();

        var undefinedUsages = new List<string>();
        foreach (var file in allCssFiles)
        {
            var css = StripComments(File.ReadAllText(file, Encoding.UTF8));
            var fileLocalDefinedVars = ExtractDefinedCustomProperties(css);

            foreach (Match match in CssCustomPropertyUsageRegex().Matches(css))
            {
                var variableName = match.Groups[1].Value;
                if (!themeDefinedVars.Contains(variableName) &&
                    !fileLocalDefinedVars.Contains(variableName) &&
                    !AllowedRuntimeCustomProperties.Contains(variableName))
                {
                    undefinedUsages.Add($"{Path.GetRelativePath(webRoot, file)}: {variableName}");
                }
            }
        }

        Assert.True(
            undefinedUsages.Count == 0,
            $"Found undefined CSS custom properties: {string.Join(", ", undefinedUsages.Distinct())}");
    }

    [Fact]
    public void RazorComponents_RespectInlineStyleAttributeBudget()
    {
        var componentsDir = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "Components");
        var razorFiles = Directory.GetFiles(componentsDir, "*.razor", SearchOption.AllDirectories);

        var totalInlineStyles = razorFiles.Sum(file =>
            InlineStyleAttributeRegex().Matches(File.ReadAllText(file, Encoding.UTF8)).Count);

        Assert.True(
            totalInlineStyles <= MaxInlineStyleAttributes,
            $"Total inline style= attributes ({totalInlineStyles}) exceeds 70%-reduction ceiling of {MaxInlineStyleAttributes}.");
    }

    [Fact]
    public void NonThemeStylesheets_ContainZeroHardcodedColorLiterals()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var cssFiles = Directory.GetFiles(Path.Combine(webRoot, "wwwroot", "css"), "*.css", SearchOption.TopDirectoryOnly)
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return !string.Equals(name, "theme.css", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(name, "fonts.css", StringComparison.OrdinalIgnoreCase);
            })
            .Concat(Directory.GetFiles(Path.Combine(webRoot, "Components"), "*.razor.css", SearchOption.AllDirectories))
            .ToList();

        Assert.NotEmpty(cssFiles);

        var violations = new List<string>();
        foreach (var file in cssFiles)
        {
            var css = StripComments(File.ReadAllText(file, Encoding.UTF8));
            foreach (Match match in HardcodedColorLiteralRegex().Matches(css))
            {
                violations.Add($"{Path.GetRelativePath(webRoot, file)}: {match.Value}");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Found hardcoded color literals outside theme.css: {string.Join("; ", violations)}");
    }

    [Fact]
    public void RazorComponents_ReferenceOnlyDefinedCustomProperties()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var themePath = Path.Combine(webRoot, "wwwroot", "css", "theme.css");
        var themeDefinedVars = ExtractDefinedCustomProperties(
            StripComments(File.ReadAllText(themePath, Encoding.UTF8)));

        var razorFiles = Directory.GetFiles(Path.Combine(webRoot, "Components"), "*.razor", SearchOption.AllDirectories);
        Assert.NotEmpty(razorFiles);

        var undefinedUsages = new List<string>();
        foreach (var file in razorFiles)
        {
            var content = File.ReadAllText(file, Encoding.UTF8);
            var localDefinedVars = ExtractDefinedCustomProperties(content);

            foreach (Match match in CssCustomPropertyUsageRegex().Matches(content))
            {
                var variableName = match.Groups[1].Value;
                if (!themeDefinedVars.Contains(variableName) &&
                    !localDefinedVars.Contains(variableName) &&
                    !AllowedRuntimeCustomProperties.Contains(variableName))
                {
                    undefinedUsages.Add($"{Path.GetRelativePath(webRoot, file)}: {variableName}");
                }
            }
        }

        Assert.True(
            undefinedUsages.Count == 0,
            $"Found undefined CSS custom properties in Razor files: {string.Join(", ", undefinedUsages.Distinct())}");
    }

    [Fact]
    public void SharedCrossComponentPrimitives_AreDefinedInComponentsCss()
    {
        var componentsCssPath = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "wwwroot", "css", "components.css");
        Assert.True(File.Exists(componentsCssPath), $"Missing components.css at {componentsCssPath}");

        var componentsCss = File.ReadAllText(componentsCssPath, Encoding.UTF8);
        string[] requiredPrimitives =
        [
            ".form-group",
            ".form-label",
            ".form-hint",
            ".step-badge",
            ".badge-upstream-warning",
            ".pulse-dot-amber",
            ".chat-messages-container",
            ".think-trace",
            ".cursor-blink",
            ".task-metadata-grid",
            ".meta-item",
            ".btn-chip-remove"
        ];

        foreach (var selector in requiredPrimitives)
        {
            Assert.True(
                WebProjectTestHelper.ContainsCssSelector(componentsCss, selector),
                $"Expected shared primitive selector '{selector}' to be defined in components.css");
        }
    }

    [Fact]
    public void ScopedRazorComponents_DoNotUseManualOpenElement()
    {
        var componentsDir = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "Components");
        var scopedCssFiles = Directory.GetFiles(componentsDir, "*.razor.css", SearchOption.AllDirectories);
        Assert.NotEmpty(scopedCssFiles);

        var offendingFiles = new List<string>();
        foreach (var cssFile in scopedCssFiles)
        {
            var razorFile = cssFile[..^4];
            if (!File.Exists(razorFile))
            {
                continue;
            }

            var content = File.ReadAllText(razorFile, Encoding.UTF8);
            if (content.Contains(".OpenElement(", StringComparison.Ordinal))
            {
                offendingFiles.Add(Path.GetRelativePath(componentsDir, razorFile));
            }
        }

        Assert.True(
            offendingFiles.Count == 0,
            $"Razor components with colocated .razor.css must use Razor markup instead of manual RenderTreeBuilder.OpenElement so CSS isolation scope attributes are emitted: {string.Join(", ", offendingFiles)}");
    }

    [Fact]
    public void ScopedCss_TargetingChildComponentClasses_UsesDeepCombinator()
    {
        var componentsDir = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "Components");
        var scopedCssFiles = Directory.GetFiles(componentsDir, "*.razor.css", SearchOption.AllDirectories);
        Assert.NotEmpty(scopedCssFiles);

        var violations = new List<string>();
        foreach (var cssFile in scopedCssFiles)
        {
            var razorFile = cssFile[..^4];
            if (!File.Exists(razorFile))
            {
                continue;
            }

            var razorContent = File.ReadAllText(razorFile, Encoding.UTF8);
            var (childComponentClasses, nativeElementClasses) = ExtractRazorTagClassSets(razorContent);
            childComponentClasses.ExceptWith(nativeElementClasses);

            if (childComponentClasses.Count == 0)
            {
                continue;
            }

            var cssContent = StripComments(File.ReadAllText(cssFile, Encoding.UTF8));
            var relativeCssPath = Path.GetRelativePath(componentsDir, cssFile);

            foreach (var selectorList in ExtractRuleSelectorLists(cssContent))
            {
                foreach (var branch in SplitTopLevelComma(selectorList))
                {
                    foreach (Match match in CssClassSelectorTokenRegex().Matches(branch))
                    {
                        var className = match.Groups[1].Value;
                        if (!childComponentClasses.Contains(className))
                        {
                            continue;
                        }

                        var deepIndex = branch.IndexOf("::deep", StringComparison.Ordinal);
                        if (deepIndex < 0 || deepIndex > match.Index)
                        {
                            violations.Add($"{relativeCssPath}: selector '{branch.Trim()}' targets child component class '.{className}' without a preceding '::deep' combinator");
                        }
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Scoped CSS targeting child Blazor component classes must use '::deep' so Blazor CSS isolation matches the child component's rendered DOM: {string.Join("; ", violations)}");
    }

    private static (HashSet<string> ChildComponentClasses, HashSet<string> NativeElementClasses) ExtractRazorTagClassSets(string razorContent)
    {
        var childClasses = new HashSet<string>(StringComparer.Ordinal);
        var nativeClasses = new HashSet<string>(StringComparer.Ordinal);
        var sanitized = RazorCommentRegex().Replace(razorContent, string.Empty);

        foreach (Match tagMatch in RazorTagRegex().Matches(sanitized))
        {
            var tagName = tagMatch.Groups[1].Value;
            var attributes = tagMatch.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(attributes))
            {
                continue;
            }

            var targetSet = char.IsUpper(tagName[0]) ? childClasses : nativeClasses;
            foreach (Match classAttr in HtmlClassAttributeRegex().Matches(attributes))
            {
                var rawClassValue = !string.IsNullOrEmpty(classAttr.Groups[1].Value)
                    ? classAttr.Groups[1].Value
                    : classAttr.Groups[2].Value;

                var withoutExpressions = RazorExplicitExpressionRegex().Replace(rawClassValue, " ");
                foreach (var token in withoutExpressions.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!token.StartsWith('@') && CssClassIdentifierRegex().IsMatch(token))
                    {
                        targetSet.Add(token);
                    }
                }
            }
        }

        return (childClasses, nativeClasses);
    }

    private static List<string> ExtractRuleSelectorLists(string css)
    {
        var selectors = new List<string>();
        var currentHeader = new StringBuilder();
        var atRuleScopeStack = new Stack<bool>();

        foreach (var ch in css)
        {
            if (ch == '{')
            {
                var header = Regex.Replace(currentHeader.ToString().Trim(), @"\s+", " ");
                currentHeader.Clear();

                var insideNonSelectorAtRule = atRuleScopeStack.Contains(true);
                var isAtRule = header.StartsWith('@');
                var isNonSelectorAtRule = isAtRule &&
                    !header.StartsWith("@media", StringComparison.OrdinalIgnoreCase) &&
                    !header.StartsWith("@supports", StringComparison.OrdinalIgnoreCase) &&
                    !header.StartsWith("@layer", StringComparison.OrdinalIgnoreCase) &&
                    !header.StartsWith("@container", StringComparison.OrdinalIgnoreCase);

                atRuleScopeStack.Push(insideNonSelectorAtRule || isNonSelectorAtRule);

                if (!string.IsNullOrEmpty(header) && !isAtRule && !insideNonSelectorAtRule)
                {
                    selectors.Add(header);
                }
            }
            else if (ch == '}')
            {
                if (atRuleScopeStack.Count > 0)
                {
                    atRuleScopeStack.Pop();
                }

                currentHeader.Clear();
            }
            else if (ch == ';')
            {
                currentHeader.Clear();
            }
            else
            {
                currentHeader.Append(ch);
            }
        }

        return selectors;
    }

    private static List<string> SplitTopLevelComma(string selectorList)
    {
        var branches = new List<string>();
        var start = 0;
        var parenDepth = 0;

        for (var i = 0; i < selectorList.Length; i++)
        {
            var ch = selectorList[i];
            if (ch == '(')
            {
                parenDepth++;
            }
            else if (ch == ')')
            {
                parenDepth = Math.Max(0, parenDepth - 1);
            }
            else if (ch == ',' && parenDepth == 0)
            {
                branches.Add(selectorList[start..i]);
                start = i + 1;
            }
        }

        branches.Add(selectorList[start..]);
        return branches;
    }

    private static string StripComments(string css) =>
        CssCommentRegex().Replace(css, string.Empty);

    private static HashSet<string> ExtractDefinedCustomProperties(string css) =>
        CssCustomPropertyDefinitionRegex()
            .Matches(css)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    private static List<string> ExtractTopLevelBlockHeaders(string css)
    {
        var headers = new List<string>();
        var currentHeader = new StringBuilder();
        var braceDepth = 0;

        foreach (var ch in css)
        {
            if (ch == '{')
            {
                if (braceDepth == 0)
                {
                    var normalized = Regex.Replace(currentHeader.ToString().Trim(), @"\s+", " ");
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        headers.Add(normalized);
                    }
                    currentHeader.Clear();
                }

                braceDepth++;
            }
            else if (ch == '}')
            {
                braceDepth = Math.Max(0, braceDepth - 1);
                if (braceDepth == 0)
                {
                    currentHeader.Clear();
                }
            }
            else if (braceDepth == 0)
            {
                currentHeader.Append(ch);
            }
        }

        return headers;
    }
}
