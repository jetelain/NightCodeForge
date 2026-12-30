#:package Markdig@1.4.0
#:property PublishAot=false

using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;

const string GitHubRepoUrl = "https://github.com/jetelain/NightCodeForge";
const string GitHubBlobBaseUrl = "https://github.com/jetelain/NightCodeForge/blob/main/";

var repoRoot = FindRepoRoot(Directory.GetCurrentDirectory());
var guideSourceDir = args.Length >= 1 && !string.IsNullOrWhiteSpace(args[0])
    ? Path.GetFullPath(args[0])
    : Path.Combine(repoRoot, "docs", "guide");
var outputGuideDir = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
    ? Path.GetFullPath(args[1])
    : Path.Combine(repoRoot, "docs", "website", "guide");

if (!Directory.Exists(guideSourceDir))
{
    Console.Error.WriteLine($"[build-guide] Error: guide source directory not found: {guideSourceDir}");
    return 1;
}

Directory.CreateDirectory(outputGuideDir);

var markdownFiles = Directory.GetFiles(guideSourceDir, "*.md", SearchOption.TopDirectoryOnly)
    .OrderBy(path =>
    {
        var name = Path.GetFileName(path);
        return string.Equals(name, "README.md", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    })
    .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
    .ToArray();

if (markdownFiles.Length == 0)
{
    Console.Error.WriteLine($"[build-guide] Error: no markdown files found in {guideSourceDir}");
    return 1;
}

var chapters = markdownFiles.Select(path =>
{
    var fileName = Path.GetFileName(path);
    var htmlFileName = string.Equals(fileName, "README.md", StringComparison.OrdinalIgnoreCase)
        ? "index.html"
        : Path.GetFileNameWithoutExtension(fileName) + ".html";
    var markdown = File.ReadAllText(path, Encoding.UTF8);
    var title = ExtractTitle(markdown, Path.GetFileNameWithoutExtension(fileName));
    var shortTitle = string.Equals(fileName, "README.md", StringComparison.OrdinalIgnoreCase)
        ? "Overview"
        : title;

    return new GuideChapter(fileName, htmlFileName, title, shortTitle, markdown);
}).ToList();

var chapterFileMap = chapters.ToDictionary(
    c => c.SourceFileName,
    c => c.HtmlFileName,
    StringComparer.OrdinalIgnoreCase);

var pipeline = new MarkdownPipelineBuilder()
    .UseAdvancedExtensions()
    .Build();

var expectedHtmlFiles = new HashSet<string>(
    chapters.Select(c => c.HtmlFileName),
    StringComparer.OrdinalIgnoreCase);

foreach (var existingHtml in Directory.GetFiles(outputGuideDir, "*.html", SearchOption.TopDirectoryOnly))
{
    var existingName = Path.GetFileName(existingHtml);
    if (!expectedHtmlFiles.Contains(existingName))
    {
        File.Delete(existingHtml);
        Console.WriteLine($"[build-guide] Removed stale file: {existingName}");
    }
}

var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
var cssPath = Path.Combine(outputGuideDir, "guide.css");
File.WriteAllText(cssPath, BuildGuideCss(), utf8NoBom);
Console.WriteLine($"[build-guide] Wrote {cssPath}");

for (var i = 0; i < chapters.Count; i++)
{
    var chapter = chapters[i];
    var prev = i > 0 ? chapters[i - 1] : null;
    var next = i < chapters.Count - 1 ? chapters[i + 1] : null;

    var rawHtml = Markdown.ToHtml(chapter.Markdown, pipeline);
    var rewrittenHtml = RewriteRelativeLinks(rawHtml, guideSourceDir, repoRoot, outputGuideDir, chapterFileMap);
    var wrappedTablesHtml = WrapTables(rewrittenHtml);
    var tocItems = ExtractH2Toc(wrappedTablesHtml);
    var pageHtml = BuildPageHtml(chapter, chapters, prev, next, tocItems, wrappedTablesHtml);

    var outPath = Path.Combine(outputGuideDir, chapter.HtmlFileName);
    File.WriteAllText(outPath, pageHtml, utf8NoBom);
    Console.WriteLine($"[build-guide] Generated {chapter.SourceFileName} -> {chapter.HtmlFileName}");
}

Console.WriteLine($"[build-guide] Completed {chapters.Count} chapter(s).");
return 0;

static string FindRepoRoot(string startDir)
{
    var dir = new DirectoryInfo(startDir);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "NightCodeForge.slnx")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }

    return startDir;
}

static string ExtractTitle(string markdown, string fallback)
{
    var match = Regex.Match(markdown, @"^\s*#\s+(.+?)\s*$", RegexOptions.Multiline);
    if (!match.Success)
    {
        return fallback;
    }

    var raw = match.Groups[1].Value.Trim();
    return Regex.Replace(raw, @"`([^`]+)`", "$1");
}

static string RewriteRelativeLinks(
    string html,
    string guideSourceDir,
    string repoRoot,
    string outputGuideDir,
    Dictionary<string, string> chapterFileMap)
{
    var normalizedRepoRoot = Path.GetFullPath(repoRoot)
        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    var normalizedGuideDir = Path.GetFullPath(guideSourceDir)
        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    var normalizedWebsiteDir = Path.GetFullPath(Path.Combine(repoRoot, "docs", "website"))
        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    return Regex.Replace(
        html,
        @"href=""([^""]+)""",
        match =>
        {
            var href = WebUtility.HtmlDecode(match.Groups[1].Value);
            if (string.IsNullOrWhiteSpace(href) ||
                href.StartsWith('#') ||
                href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                href.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var hashIndex = href.IndexOf('#');
            var pathPart = hashIndex >= 0 ? href[..hashIndex] : href;
            var fragment = hashIndex >= 0 ? href[hashIndex..] : string.Empty;

            if (string.IsNullOrWhiteSpace(pathPart))
            {
                return match.Value;
            }

            var combined = Path.GetFullPath(Path.Combine(guideSourceDir, pathPart));

            // Sibling guide Markdown file
            if (combined.StartsWith(normalizedGuideDir, StringComparison.OrdinalIgnoreCase))
            {
                var fileName = Path.GetFileName(combined);
                if (chapterFileMap.TryGetValue(fileName, out var targetHtml))
                {
                    return $"href=\"{WebUtility.HtmlEncode(targetHtml + fragment)}\"";
                }
            }

            // Relative link targeting static website pages under docs/website/
            if (combined.StartsWith(normalizedWebsiteDir, StringComparison.OrdinalIgnoreCase) &&
                (File.Exists(combined) || Directory.Exists(combined)))
            {
                var relWebsitePath = Path.GetRelativePath(outputGuideDir, combined).Replace('\\', '/');
                return $"href=\"{WebUtility.HtmlEncode(relWebsitePath + fragment)}\"";
            }

            // Relative link pointing elsewhere in the repository
            if (combined.StartsWith(normalizedRepoRoot, StringComparison.OrdinalIgnoreCase) &&
                (File.Exists(combined) || Directory.Exists(combined)))
            {
                var relPath = Path.GetRelativePath(repoRoot, combined).Replace('\\', '/');
                var githubUrl = GitHubBlobBaseUrl + relPath + fragment;
                return $"href=\"{WebUtility.HtmlEncode(githubUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\"";
            }

            return match.Value;
        },
        RegexOptions.IgnoreCase);
}

static string WrapTables(string html)
{
    return Regex.Replace(
        html,
        @"<table(\s[^>]*)?>([\s\S]*?)</table>",
        match => $"<div class=\"table-wrap\">{match.Value}</div>",
        RegexOptions.IgnoreCase);
}

static List<TocEntry> ExtractH2Toc(string html)
{
    var items = new List<TocEntry>();
    var matches = Regex.Matches(html, @"<h2\s+id=""([^""]+)""[^>]*>([\s\S]*?)</h2>", RegexOptions.IgnoreCase);
    foreach (Match match in matches)
    {
        var id = match.Groups[1].Value;
        var text = WebUtility.HtmlDecode(Regex.Replace(match.Groups[2].Value, "<[^>]+>", string.Empty)).Trim();
        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(text))
        {
            items.Add(new TocEntry(id, text));
        }
    }

    return items;
}

static string BuildPageHtml(
    GuideChapter current,
    List<GuideChapter> allChapters,
    GuideChapter? prev,
    GuideChapter? next,
    List<TocEntry> tocItems,
    string articleHtml)
{
    var sidebarLinks = new StringBuilder();
    foreach (var ch in allChapters)
    {
        var isActive = string.Equals(ch.HtmlFileName, current.HtmlFileName, StringComparison.OrdinalIgnoreCase);
        var cls = isActive ? "sidebar-link active" : "sidebar-link";
        var ariaCurrent = isActive ? " aria-current=\"page\"" : string.Empty;
        sidebarLinks.AppendLine($"            <li><a href=\"{WebUtility.HtmlEncode(ch.HtmlFileName)}\" class=\"{cls}\"{ariaCurrent}>{WebUtility.HtmlEncode(ch.ShortTitle)}</a></li>");
    }

    var tocSection = new StringBuilder();
    if (tocItems.Count > 0)
    {
        tocSection.AppendLine("      <aside class=\"guide-toc\" aria-label=\"On this page\">");
        tocSection.AppendLine("        <div class=\"toc-title\">On this page</div>");
        tocSection.AppendLine("        <ul class=\"toc-list\">");
        foreach (var item in tocItems)
        {
            tocSection.AppendLine($"          <li><a href=\"#{WebUtility.HtmlEncode(item.Id)}\">{WebUtility.HtmlEncode(item.Title)}</a></li>");
        }
        tocSection.AppendLine("        </ul>");
        tocSection.AppendLine("      </aside>");
    }

    var pager = new StringBuilder();
    if (prev is not null || next is not null)
    {
        pager.AppendLine("        <nav class=\"guide-pager\" aria-label=\"Chapter navigation\">");
        if (prev is not null)
        {
            pager.AppendLine($"          <a href=\"{WebUtility.HtmlEncode(prev.HtmlFileName)}\" class=\"pager-card pager-prev\">");
            pager.AppendLine("            <span class=\"pager-label\">&larr; Previous</span>");
            pager.AppendLine($"            <span class=\"pager-title\">{WebUtility.HtmlEncode(prev.ShortTitle)}</span>");
            pager.AppendLine("          </a>");
        }
        else
        {
            pager.AppendLine("          <div></div>");
        }

        if (next is not null)
        {
            pager.AppendLine($"          <a href=\"{WebUtility.HtmlEncode(next.HtmlFileName)}\" class=\"pager-card pager-next\">");
            pager.AppendLine("            <span class=\"pager-label\">Next &rarr;</span>");
            pager.AppendLine($"            <span class=\"pager-title\">{WebUtility.HtmlEncode(next.ShortTitle)}</span>");
            pager.AppendLine("          </a>");
        }
        pager.AppendLine("        </nav>");
    }

    var encodedTitle = WebUtility.HtmlEncode(current.Title);
    var pageTitle = string.Equals(current.HtmlFileName, "index.html", StringComparison.OrdinalIgnoreCase)
        ? "NightCodeForge — User Guide (v0.1)"
        : $"{encodedTitle} — NightCodeForge User Guide";
    var sourceUrl = $"{GitHubBlobBaseUrl}docs/guide/{current.SourceFileName}";

    return $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="UTF-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1.0" />
          <title>{{pageTitle}}</title>
          <meta name="description" content="Official NightCodeForge v0.1 user guide: installation, repository onboarding, end-to-end agent workflows, CLI reference, and security guardrails." />
          <meta property="og:type" content="article" />
          <meta property="og:title" content="{{pageTitle}}" />
          <meta property="og:url" content="{{GitHubRepoUrl}}" />
          <link rel="icon" type="image/svg+xml" href="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64' fill='none'%3E%3Crect width='64' height='64' rx='16' fill='%230f1117'/%3E%3Crect x='2' y='2' width='60' height='60' rx='14' stroke='%232d3345' stroke-width='2'/%3E%3Cpath d='M25.75 11.43 A 21 21 0 1 0 49.13 40.66 A 19 19 0 0 1 25.75 11.43 Z' fill='%23f59e0b'/%3E%3Cpath d='M49 20 L50.2 23.5 L53.7 24.5 L50.2 25.5 L49 29 L47.8 25.5 L44.3 24.5 L47.8 23.5 Z' fill='%2338bdf8'/%3E%3C/svg%3E" />
          <link rel="preconnect" href="https://fonts.googleapis.com" />
          <link rel="preconnect" href="https://fonts.gstatic.com" crossorigin />
          <link href="https://fonts.googleapis.com/css2?family=Inter:wght@300;400;500;600;700;800&family=JetBrains+Mono:wght@400;500;600;700&display=swap" rel="stylesheet" />
          <link rel="stylesheet" href="guide.css" />
        </head>
        <body>
          <div class="ambient-glow" aria-hidden="true"></div>

          <header class="navbar">
            <div class="container nav-container">
              <a href="../index.html" class="brand" id="nav-brand" aria-label="NightCodeForge Homepage">
                <div class="brand-logo-icon">
                  <svg width="22" height="22" viewBox="0 0 64 64" fill="none" xmlns="http://www.w3.org/2000/svg">
                    <path d="M25.75 11.43 A 21 21 0 1 0 49.13 40.66 A 19 19 0 0 1 25.75 11.43 Z" fill="url(#nav-moon)"/>
                    <path d="M49 20 L50.2 23.5 L53.7 24.5 L50.2 25.5 L49 29 L47.8 25.5 L44.3 24.5 L47.8 23.5 Z" fill="#38bdf8"/>
                    <defs>
                      <linearGradient id="nav-moon" x1="10" y1="10" x2="48" y2="54" gradientUnits="userSpaceOnUse">
                        <stop stop-color="#fef08a"/>
                        <stop offset="0.5" stop-color="#f59e0b"/>
                        <stop offset="1" stop-color="#d97706"/>
                      </linearGradient>
                    </defs>
                  </svg>
                </div>
                <div class="brand-title">
                  <span>NightCode</span><span class="forge">Forge</span>
                </div>
              </a>

              <nav aria-label="Main Navigation">
                <ul class="nav-links">
                  <li><a href="../index.html" class="nav-link" id="nav-home">Home</a></li>
                  <li><a href="index.html" class="nav-link active" id="nav-guide">User Guide</a></li>
                  <li><a href="../models.html" class="nav-link" id="nav-models">Models &amp; Benchmarks</a></li>
                </ul>
              </nav>

              <div class="nav-actions">
                <a href="{{GitHubRepoUrl}}" target="_blank" rel="noopener noreferrer" class="btn btn-primary btn-sm" id="btn-github-nav">
                  <svg class="icon" viewBox="0 0 16 16" width="16" height="16" aria-hidden="true"><path fill="currentColor" d="M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82.72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27.68 0 1.36.09 2 .27 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95.29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.013 8.013 0 0016 8c0-4.42-3.58-8-8-8z"/></svg>
                  <span>GitHub</span>
                </a>
              </div>
            </div>
          </header>

          <main class="container guide-shell">
            <aside class="guide-sidebar" aria-label="User Guide Chapters">
              <div class="sidebar-header">
                <span class="sidebar-badge">v0.1 User Guide</span>
              </div>
              <ul class="sidebar-list">
        {{sidebarLinks}}      </ul>
              <div class="sidebar-source">
                <a href="{{WebUtility.HtmlEncode(sourceUrl)}}" target="_blank" rel="noopener noreferrer">View Markdown source &nearr;</a>
              </div>
            </aside>

            <article class="guide-article">
              <div class="guide-prose">
        {{articleHtml}}
              </div>
        {{pager}}    </article>

        {{tocSection}}  </main>

          <footer class="footer">
            <div class="container">
              <div class="footer-grid">
                <div class="footer-brand">
                  <div class="brand-title footer-brand-title">
                    <span>🌙 NightCode</span><span class="forge">Forge</span>
                  </div>
                  <p>
                    An asynchronous developer queue and multi-agent orchestrator built specifically for local LLMs.
                    Zero idle GPU time with non-blocking Git context switching.
                  </p>
                </div>

                <div class="footer-col">
                  <h4>Project Links</h4>
                  <ul class="footer-links">
                    <li><a href="../index.html">NightCodeForge Overview</a></li>
                    <li><a href="index.html">User Guide</a></li>
                    <li><a href="../models.html">Model Benchmarks &amp; Recommendations</a></li>
                    <li><a href="{{GitHubRepoUrl}}" target="_blank" rel="noopener noreferrer">GitHub Repository</a></li>
                    <li><a href="{{GitHubBlobBaseUrl}}docs/ARCHITECTURE.md" target="_blank" rel="noopener noreferrer">System Architecture</a></li>
                    <li><a href="{{GitHubBlobBaseUrl}}docs/CRUCIBLE.md" target="_blank" rel="noopener noreferrer">Crucible Harness</a></li>
                    <li><a href="{{GitHubBlobBaseUrl}}docs/PLAN.md" target="_blank" rel="noopener noreferrer">Roadmap Specification</a></li>
                  </ul>
                </div>

                <div class="footer-col">
                  <h4>Ecosystem</h4>
                  <ul class="footer-links">
                    <li><a href="https://github.com/jetelain/OllamaRouter" target="_blank" rel="noopener noreferrer">OllamaRouter Gateway</a></li>
                    <li><a href="https://agentclientprotocol.com/" target="_blank" rel="noopener noreferrer">Agent Client Protocol (ACP)</a></li>
                    <li><a href="{{GitHubBlobBaseUrl}}LICENSE" target="_blank" rel="noopener noreferrer">MIT License</a></li>
                  </ul>
                </div>
              </div>

              <div class="footer-bottom">
                <div>&copy; <span id="current-year">2026</span> NightCodeForge. Open source under the MIT License.</div>
                <div>Generated from <code>docs/guide/{{WebUtility.HtmlEncode(current.SourceFileName)}}</code>.</div>
              </div>
            </div>
          </footer>

          <script>
            document.getElementById('current-year').textContent = new Date().getFullYear();

            document.querySelectorAll('.guide-prose pre').forEach(function (pre) {
              var code = pre.querySelector('code');
              if (!code) return;
              var btn = document.createElement('button');
              btn.type = 'button';
              btn.className = 'copy-code-btn';
              btn.textContent = 'Copy';
              btn.addEventListener('click', function () {
                navigator.clipboard.writeText(code.innerText).then(function () {
                  btn.textContent = 'Copied!';
                  setTimeout(function () { btn.textContent = 'Copy'; }, 1800);
                });
              });
              pre.appendChild(btn);
            });
          </script>
        </body>
        </html>
        """;
}

static string BuildGuideCss()
{
    return """
        /* ==========================================================================
           NightCodeForge User Guide — Obsidian Dark Design System
           Shared palette & typography with docs/website/index.html and models.html
           ========================================================================== */
        :root {
          --bg-canvas: #07090e;
          --bg-primary: #0b0d13;
          --bg-surface: #12151f;
          --bg-card: #181b26;
          --bg-card-hover: #1f2333;
          --bg-glass: rgba(18, 21, 31, 0.78);

          --border-subtle: #232838;
          --border-medium: #2f364c;
          --border-accent: rgba(99, 102, 241, 0.35);

          --text-primary: #f8fafc;
          --text-secondary: #94a3b8;
          --text-muted: #64748b;

          --accent-indigo: #6366f1;
          --accent-indigo-light: #818cf8;
          --accent-teal: #14b8a6;
          --accent-amber: #f59e0b;
          --accent-crimson: #ef4444;
          --accent-cyan: #06b6d4;

          --font-sans: 'Inter', -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif;
          --font-mono: 'JetBrains Mono', 'Fira Code', Menlo, Consolas, monospace;

          --radius-sm: 6px;
          --radius-md: 10px;
          --radius-lg: 14px;
          --radius-full: 9999px;

          --transition-fast: 150ms cubic-bezier(0.4, 0, 0.2, 1);
        }

        *, *::before, *::after {
          box-sizing: border-box;
          margin: 0;
          padding: 0;
        }

        html {
          scroll-behavior: smooth;
          background-color: var(--bg-canvas);
          color: var(--text-primary);
          font-family: var(--font-sans);
          line-height: 1.65;
          -webkit-font-smoothing: antialiased;
        }

        body {
          overflow-x: hidden;
          background: radial-gradient(circle at 50% 0%, #151928 0%, var(--bg-canvas) 55%);
          min-height: 100vh;
        }

        .ambient-glow {
          position: absolute;
          top: 0;
          left: 50%;
          transform: translateX(-50%);
          width: 960px;
          height: 460px;
          background: radial-gradient(ellipse at 50% 20%, rgba(99, 102, 241, 0.14), rgba(20, 184, 166, 0.06) 50%, transparent 75%);
          pointer-events: none;
          z-index: 0;
        }

        .container {
          max-width: 1360px;
          margin: 0 auto;
          padding: 0 1.5rem;
          position: relative;
          z-index: 1;
        }

        /* Navbar */
        .navbar {
          position: sticky;
          top: 0;
          z-index: 40;
          background: var(--bg-glass);
          backdrop-filter: blur(14px);
          border-bottom: 1px solid var(--border-subtle);
        }

        .nav-container {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 1.5rem;
          height: 68px;
        }

        .brand {
          display: inline-flex;
          align-items: center;
          gap: 0.7rem;
          text-decoration: none;
          color: var(--text-primary);
        }

        .brand-logo-icon {
          width: 36px;
          height: 36px;
          border-radius: var(--radius-md);
          background: #0f1117;
          border: 1px solid var(--border-medium);
          display: inline-flex;
          align-items: center;
          justify-content: center;
        }

        .brand-title {
          font-size: 1.05rem;
          font-weight: 700;
          letter-spacing: -0.02em;
        }

        .brand-title .forge {
          color: var(--accent-indigo-light);
          font-weight: 800;
        }

        .nav-links {
          display: flex;
          list-style: none;
          gap: 0.4rem;
          align-items: center;
        }

        .nav-link {
          text-decoration: none;
          color: var(--text-secondary);
          font-size: 0.92rem;
          font-weight: 500;
          padding: 0.45rem 0.85rem;
          border-radius: var(--radius-sm);
          transition: color var(--transition-fast), background var(--transition-fast);
        }

        .nav-link:hover,
        .nav-link.active {
          color: var(--text-primary);
          background: rgba(99, 102, 241, 0.14);
        }

        .btn {
          display: inline-flex;
          align-items: center;
          gap: 0.45rem;
          text-decoration: none;
          font-weight: 600;
          border-radius: var(--radius-sm);
          transition: background var(--transition-fast), border-color var(--transition-fast);
        }

        .btn-sm {
          font-size: 0.85rem;
          padding: 0.45rem 0.85rem;
        }

        .btn-primary {
          background: var(--accent-indigo);
          color: #fff;
          border: 1px solid rgba(129, 140, 248, 0.45);
        }

        .btn-primary:hover {
          background: #4f46e5;
        }

        /* Guide 3-Column Layout */
        .guide-shell {
          display: grid;
          grid-template-columns: 260px minmax(0, 1fr) 220px;
          gap: 2.25rem;
          padding-top: 2.5rem;
          padding-bottom: 4rem;
          align-items: start;
        }

        .guide-sidebar {
          position: sticky;
          top: 92px;
          background: rgba(18, 21, 31, 0.7);
          border: 1px solid var(--border-subtle);
          border-radius: var(--radius-lg);
          padding: 1.1rem;
        }

        .sidebar-header {
          margin-bottom: 0.9rem;
        }

        .sidebar-badge {
          display: inline-block;
          font-size: 0.72rem;
          font-weight: 700;
          text-transform: uppercase;
          letter-spacing: 0.08em;
          color: var(--accent-indigo-light);
          background: rgba(99, 102, 241, 0.14);
          border: 1px solid var(--border-accent);
          padding: 0.22rem 0.6rem;
          border-radius: var(--radius-full);
        }

        .sidebar-list {
          list-style: none;
          display: flex;
          flex-direction: column;
          gap: 0.25rem;
        }

        .sidebar-link {
          display: block;
          text-decoration: none;
          color: var(--text-secondary);
          font-size: 0.88rem;
          line-height: 1.4;
          padding: 0.5rem 0.7rem;
          border-radius: var(--radius-sm);
          border-left: 2px solid transparent;
          transition: color var(--transition-fast), background var(--transition-fast), border-color var(--transition-fast);
        }

        .sidebar-link:hover {
          color: var(--text-primary);
          background: rgba(255, 255, 255, 0.04);
        }

        .sidebar-link.active {
          color: var(--text-primary);
          background: rgba(99, 102, 241, 0.15);
          border-left-color: var(--accent-indigo-light);
          font-weight: 600;
        }

        .sidebar-source {
          margin-top: 1.1rem;
          padding-top: 0.9rem;
          border-top: 1px solid var(--border-subtle);
          font-size: 0.8rem;
        }

        .sidebar-source a {
          color: var(--text-muted);
          text-decoration: none;
        }

        .sidebar-source a:hover {
          color: var(--accent-indigo-light);
        }

        /* Article Prose */
        .guide-article {
          min-width: 0;
        }

        .guide-prose h1 {
          font-size: 2.1rem;
          line-height: 1.2;
          letter-spacing: -0.025em;
          margin-bottom: 1.15rem;
          color: var(--text-primary);
        }

        .guide-prose h2 {
          font-size: 1.42rem;
          line-height: 1.3;
          letter-spacing: -0.015em;
          margin-top: 2.25rem;
          margin-bottom: 0.85rem;
          padding-bottom: 0.45rem;
          border-bottom: 1px solid var(--border-subtle);
          scroll-margin-top: 86px;
        }

        .guide-prose h3 {
          font-size: 1.12rem;
          margin-top: 1.6rem;
          margin-bottom: 0.6rem;
          color: #e2e8f0;
          scroll-margin-top: 86px;
        }

        .guide-prose p {
          margin-bottom: 1rem;
          color: #cbd5e1;
        }

        .guide-prose ul,
        .guide-prose ol {
          margin: 0 0 1.15rem 1.4rem;
          color: #cbd5e1;
        }

        .guide-prose li {
          margin-bottom: 0.42rem;
        }

        .guide-prose strong {
          color: var(--text-primary);
        }

        .guide-prose a {
          color: var(--accent-indigo-light);
          text-decoration: none;
          border-bottom: 1px solid rgba(129, 140, 248, 0.3);
        }

        .guide-prose a:hover {
          color: #c7d2fe;
          border-bottom-color: #c7d2fe;
        }

        .guide-prose hr {
          border: none;
          border-top: 1px solid var(--border-subtle);
          margin: 2rem 0 1.25rem;
        }

        .guide-prose code {
          font-family: var(--font-mono);
          font-size: 0.86em;
          background: rgba(99, 102, 241, 0.13);
          border: 1px solid rgba(99, 102, 241, 0.22);
          padding: 0.12rem 0.38rem;
          border-radius: 5px;
          color: #c7d2fe;
        }

        .guide-prose pre {
          position: relative;
          background: #0d1018;
          border: 1px solid var(--border-medium);
          border-radius: var(--radius-md);
          padding: 1.1rem 1.25rem;
          overflow-x: auto;
          margin: 1rem 0 1.35rem;
          font-size: 0.86rem;
          line-height: 1.55;
        }

        .guide-prose pre code {
          background: transparent;
          border: none;
          padding: 0;
          color: #e2e8f0;
        }

        .copy-code-btn {
          position: absolute;
          top: 0.6rem;
          right: 0.6rem;
          background: var(--bg-card);
          color: var(--text-secondary);
          border: 1px solid var(--border-medium);
          border-radius: var(--radius-sm);
          padding: 0.24rem 0.6rem;
          font-size: 0.75rem;
          font-family: var(--font-sans);
          cursor: pointer;
          transition: color var(--transition-fast), border-color var(--transition-fast);
        }

        .copy-code-btn:hover {
          color: var(--text-primary);
          border-color: var(--accent-indigo-light);
        }

        /* Tables */
        .table-wrap {
          overflow-x: auto;
          margin: 1rem 0 1.5rem;
          border: 1px solid var(--border-subtle);
          border-radius: var(--radius-md);
          background: rgba(18, 21, 31, 0.65);
        }

        .guide-prose table {
          width: 100%;
          border-collapse: collapse;
          font-size: 0.9rem;
        }

        .guide-prose th,
        .guide-prose td {
          padding: 0.7rem 0.9rem;
          text-align: left;
          border-bottom: 1px solid var(--border-subtle);
          vertical-align: top;
        }

        .guide-prose th {
          background: rgba(24, 27, 38, 0.9);
          color: var(--text-primary);
          font-weight: 600;
          font-size: 0.82rem;
          text-transform: uppercase;
          letter-spacing: 0.04em;
        }

        .guide-prose tr:last-child td {
          border-bottom: none;
        }

        /* GitHub Alerts (rendered natively by Markdig) */
        .markdown-alert {
          margin: 1.25rem 0;
          padding: 0.95rem 1.15rem;
          border-radius: var(--radius-md);
          border: 1px solid var(--border-medium);
          border-left-width: 4px;
          background: rgba(24, 27, 38, 0.72);
        }

        .markdown-alert-title {
          display: flex;
          align-items: center;
          gap: 0.45rem;
          font-weight: 700;
          font-size: 0.88rem;
          margin-bottom: 0.35rem;
          color: var(--text-primary);
        }

        .markdown-alert-title svg {
          flex-shrink: 0;
          fill: currentColor;
        }

        .markdown-alert p:last-child {
          margin-bottom: 0;
        }

        .markdown-alert-note {
          border-left-color: var(--accent-cyan);
        }
        .markdown-alert-note .markdown-alert-title {
          color: var(--accent-cyan);
        }

        .markdown-alert-tip {
          border-left-color: var(--accent-teal);
        }
        .markdown-alert-tip .markdown-alert-title {
          color: var(--accent-teal);
        }

        .markdown-alert-important {
          border-left-color: var(--accent-indigo-light);
        }
        .markdown-alert-important .markdown-alert-title {
          color: var(--accent-indigo-light);
        }

        .markdown-alert-warning {
          border-left-color: var(--accent-amber);
        }
        .markdown-alert-warning .markdown-alert-title {
          color: var(--accent-amber);
        }

        .markdown-alert-caution {
          border-left-color: var(--accent-crimson);
        }
        .markdown-alert-caution .markdown-alert-title {
          color: var(--accent-crimson);
        }

        /* Prev / Next Pager */
        .guide-pager {
          display: grid;
          grid-template-columns: repeat(2, minmax(0, 1fr));
          gap: 1rem;
          margin-top: 2.5rem;
        }

        .pager-card {
          display: flex;
          flex-direction: column;
          gap: 0.25rem;
          text-decoration: none;
          padding: 0.95rem 1.15rem;
          background: var(--bg-surface);
          border: 1px solid var(--border-subtle);
          border-radius: var(--radius-md);
          transition: border-color var(--transition-fast), background var(--transition-fast);
        }

        .pager-card:hover {
          border-color: var(--border-accent);
          background: var(--bg-card);
        }

        .pager-next {
          text-align: right;
        }

        .pager-label {
          font-size: 0.78rem;
          color: var(--text-muted);
          text-transform: uppercase;
          letter-spacing: 0.05em;
        }

        .pager-title {
          font-size: 0.95rem;
          font-weight: 600;
          color: var(--accent-indigo-light);
        }

        /* Right TOC */
        .guide-toc {
          position: sticky;
          top: 92px;
          border-left: 1px solid var(--border-subtle);
          padding-left: 1rem;
        }

        .toc-title {
          font-size: 0.75rem;
          font-weight: 700;
          text-transform: uppercase;
          letter-spacing: 0.08em;
          color: var(--text-muted);
          margin-bottom: 0.65rem;
        }

        .toc-list {
          list-style: none;
          display: flex;
          flex-direction: column;
          gap: 0.4rem;
        }

        .toc-list a {
          font-size: 0.84rem;
          color: var(--text-secondary);
          text-decoration: none;
          line-height: 1.35;
          transition: color var(--transition-fast);
        }

        .toc-list a:hover {
          color: var(--accent-indigo-light);
        }

        /* Footer */
        .footer {
          border-top: 1px solid var(--border-subtle);
          background: rgba(11, 13, 19, 0.85);
          padding: 3rem 0 2rem;
          margin-top: 2rem;
        }

        .footer-grid {
          display: grid;
          grid-template-columns: 1.6fr 1fr 1fr;
          gap: 2.5rem;
          margin-bottom: 2rem;
        }

        .footer-brand-title {
          font-size: 1.15rem;
          font-weight: 700;
          margin-bottom: 0.65rem;
        }

        .footer-brand p {
          color: var(--text-secondary);
          font-size: 0.9rem;
          max-width: 360px;
        }

        .footer-col h4 {
          font-size: 0.85rem;
          text-transform: uppercase;
          letter-spacing: 0.06em;
          color: var(--text-primary);
          margin-bottom: 0.85rem;
        }

        .footer-links {
          list-style: none;
          display: flex;
          flex-direction: column;
          gap: 0.5rem;
        }

        .footer-links a {
          color: var(--text-secondary);
          text-decoration: none;
          font-size: 0.88rem;
        }

        .footer-links a:hover {
          color: var(--accent-indigo-light);
        }

        .footer-bottom {
          display: flex;
          justify-content: space-between;
          flex-wrap: wrap;
          gap: 1rem;
          padding-top: 1.5rem;
          border-top: 1px solid var(--border-subtle);
          font-size: 0.82rem;
          color: var(--text-muted);
        }

        /* Responsive */
        @media (max-width: 1120px) {
          .guide-shell {
            grid-template-columns: 230px minmax(0, 1fr);
          }
          .guide-toc {
            display: none;
          }
        }

        @media (max-width: 820px) {
          .nav-links {
            display: none;
          }
          .guide-shell {
            grid-template-columns: 1fr;
            gap: 1.5rem;
            padding-top: 1.5rem;
          }
          .guide-sidebar {
            position: static;
          }
          .guide-pager {
            grid-template-columns: 1fr;
          }
          .pager-next {
            text-align: left;
          }
          .footer-grid {
            grid-template-columns: 1fr;
            gap: 1.75rem;
          }
        }
        """;
}

internal sealed record GuideChapter(
    string SourceFileName,
    string HtmlFileName,
    string Title,
    string ShortTitle,
    string Markdown);

internal sealed record TocEntry(string Id, string Title);
