using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AngleSharp;
using AngleSharp.Dom;
using Xunit;

namespace Glacier.Forge.Tests;

public class UiChromeAndMojibakeAuditTests
{
    private static readonly string[] HtmlPages =
    [
        "index.html",
        "ecosystem.html",
        "architecture.html",
        "training.html",
        "about.html"
    ];

    private static string GetCallerFilePath([CallerFilePath] string path = "") => path;

    private static string FindWwwRoot()
    {
        foreach (string? start in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory(),
                     Path.GetDirectoryName(GetCallerFilePath())
                 })
        {
            if (string.IsNullOrWhiteSpace(start) || !Directory.Exists(start))
            {
                continue;
            }

            for (var dir = new DirectoryInfo(Path.GetFullPath(start)); dir != null; dir = dir.Parent)
            {
                string direct = Path.Combine(dir.FullName, "src", "Backend", "wwwroot");
                if (File.Exists(Path.Combine(dir.FullName, "Glacier.Forge.slnx")) && Directory.Exists(direct))
                {
                    return direct;
                }

                string nested = Path.Combine(dir.FullName, "Glacier.Forge", "src", "Backend", "wwwroot");
                if (File.Exists(Path.Combine(dir.FullName, "Glacier.Forge", "Glacier.Forge.slnx")) && Directory.Exists(nested))
                {
                    return nested;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate Glacier.Forge/src/Backend/wwwroot directory.");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void WwwRootSources_ContainZeroPlaceholdersMojibakeUnsafeEvalOrTailwindBlue()
    {
        string wwwRoot = FindWwwRoot();
        string[] targetFiles =
        [
            "index.html",
            "ecosystem.html",
            "architecture.html",
            "training.html",
            "about.html",
            "script.js",
            "js/catalog-data.js",
            "style.css",
            "favicon.svg"
        ];

        var placeholderRegex = new Regex(@"\b(TODO|TBD|Placeholder|PLACEHOLDER)\b|\?\?\?", RegexOptions.Compiled);
        var unsafeEvalRegex = new Regex(@"\beval\s*\(|\bnew\s+Function\s*\(", RegexOptions.Compiled);
        var unsafeInnerHtmlRegex = new Regex(@"\.innerHTML\s*=", RegexOptions.Compiled);
        var mojibakeRegex = new Regex(@"\u00e2\u20ac|\u00c3[\u0080-\u00bf]|\u00c2[\u00a0-\u00bf]|\u00ef\u00bf\u00bd|\uFFFD", RegexOptions.Compiled);
        var tailwindBlueRegex = new Regex(@"#3b82f6\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var violations = new List<string>();

        foreach (string fileName in targetFiles)
        {
            string fullPath = Path.Combine(wwwRoot, fileName.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Expected {fullPath} to exist.");

            string content = File.ReadAllText(fullPath, Encoding.UTF8);

            foreach (Match m in placeholderRegex.Matches(content))
            {
                violations.Add($"{fileName}: placeholder/TODO marker '{m.Value}' at index {m.Index}");
            }

            foreach (Match m in unsafeEvalRegex.Matches(content))
            {
                violations.Add($"{fileName}: unsafe dynamic code pattern '{m.Value}' at index {m.Index}");
            }

            foreach (Match m in unsafeInnerHtmlRegex.Matches(content))
            {
                violations.Add($"{fileName}: unsafe DOM sink '.innerHTML =' at index {m.Index}");
            }

            foreach (Match m in mojibakeRegex.Matches(content))
            {
                violations.Add($"{fileName}: UTF-8 mojibake sequence '{m.Value}' at index {m.Index}");
            }

            foreach (Match m in tailwindBlueRegex.Matches(content))
            {
                violations.Add($"{fileName}: disallowed Tailwind default blue '{m.Value}' at index {m.Index}");
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RenderedPages_EnforceAriaLandmarksLabelsAndAccessibleControls()
    {
        string wwwRoot = FindWwwRoot();
        IBrowsingContext context = BrowsingContext.New(Configuration.Default);

        foreach (string pageFile in HtmlPages)
        {
            string html = await File.ReadAllTextAsync(Path.Combine(wwwRoot, pageFile), Encoding.UTF8);
            IDocument doc = await context.OpenAsync(req => req.Content(html));

            // 1. Semantic landmarks
            IElement? nav = doc.QuerySelector("nav");
            Assert.NotNull(nav);
            Assert.False(string.IsNullOrWhiteSpace(nav!.GetAttribute("aria-label")), $"{pageFile}: <nav> must have aria-label.");

            Assert.NotNull(doc.QuerySelector("main"));
            Assert.NotNull(doc.QuerySelector("footer"));
            Assert.NotNull(doc.QuerySelector("#hub-toast"));

            // 2. Mobile menu toggle accessibility
            IElement? toggler = doc.QuerySelector("button.nav-toggle");
            Assert.NotNull(toggler);
            Assert.False(string.IsNullOrWhiteSpace(toggler!.GetAttribute("aria-label")));
            Assert.False(string.IsNullOrWhiteSpace(toggler.GetAttribute("aria-controls")));

            // 3. Sponsor icon link accessible name
            IElement? sponsorLink = doc.QuerySelector(".nav-icon-btn");
            Assert.NotNull(sponsorLink);
            Assert.False(string.IsNullOrWhiteSpace(sponsorLink!.GetAttribute("aria-label")));

            // 4. All buttons must have an accessible name
            var unnamedButtons = doc.QuerySelectorAll("button")
                .Where(b => string.IsNullOrWhiteSpace(b.TextContent) &&
                            string.IsNullOrWhiteSpace(b.GetAttribute("aria-label")) &&
                            string.IsNullOrWhiteSpace(b.GetAttribute("title")))
                .Select(b => b.OuterHtml)
                .ToList();
            Assert.Empty(unnamedButtons);

            // 5. No private/archived/deleted repo links
            var forbiddenRepos = new[]
            {
                "Glacier.Predict",
                "Glacier.Inference.Distributed",
                "Glacier.StatsViz",
                "Glacier.Windowing",
                "tinypdf-csharp",
                "AgentDevKit",
                "Glacier.SpanCoder"
            };
            foreach (string forbidden in forbiddenRepos)
            {
                Assert.DoesNotContain(forbidden, html, StringComparison.OrdinalIgnoreCase);
            }

            // 6. Rendered text must not contain replacement characters or ???
            string renderedText = doc.Body?.TextContent ?? string.Empty;
            Assert.DoesNotContain("\uFFFD", renderedText);
            Assert.DoesNotContain("???", renderedText);
        }

        // Ecosystem page specific accessibility checks
        string ecoHtml = await File.ReadAllTextAsync(Path.Combine(wwwRoot, "ecosystem.html"), Encoding.UTF8);
        IDocument ecoDoc = await context.OpenAsync(req => req.Content(ecoHtml));
        IElement? searchInput = ecoDoc.QuerySelector("#repo-search-input");
        Assert.NotNull(searchInput);
        Assert.False(string.IsNullOrWhiteSpace(searchInput!.GetAttribute("aria-label")));
        Assert.Equal(7, ecoDoc.QuerySelectorAll("button.filter-pill[data-filter]").Length);
    }
}
