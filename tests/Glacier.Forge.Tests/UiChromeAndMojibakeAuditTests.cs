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
        string[] targetFiles = ["index.html", "script.js", "style.css", "favicon.svg"];

        var placeholderRegex = new Regex(@"\b(TODO|TBD|Placeholder|PLACEHOLDER)\b|\?\?\?", RegexOptions.Compiled);
        var unsafeEvalRegex = new Regex(@"\beval\s*\(|\bnew\s+Function\s*\(", RegexOptions.Compiled);
        var mojibakeRegex = new Regex(@"\u00e2\u20ac|\u00c3[\u0080-\u00bf]|\u00c2[\u00a0-\u00bf]|\u00ef\u00bf\u00bd|\uFFFD", RegexOptions.Compiled);
        var tailwindBlueRegex = new Regex(@"#3b82f6\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var violations = new List<string>();

        foreach (string fileName in targetFiles)
        {
            string fullPath = Path.Combine(wwwRoot, fileName);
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
    public async Task RenderedIndexHtml_EnforcesAriaLandmarksLabelsAndAccessibleControls()
    {
        string indexPath = Path.Combine(FindWwwRoot(), "index.html");
        string html = await File.ReadAllTextAsync(indexPath, Encoding.UTF8);

        IBrowsingContext context = BrowsingContext.New(Configuration.Default);
        IDocument doc = await context.OpenAsync(req => req.Content(html));

        // 1. Semantic landmarks
        IElement? nav = doc.QuerySelector("nav");
        Assert.NotNull(nav);
        Assert.False(string.IsNullOrWhiteSpace(nav!.GetAttribute("aria-label")), "<nav> must have a non-empty aria-label.");

        IElement? main = doc.QuerySelector("main");
        Assert.NotNull(main);

        IElement? footer = doc.QuerySelector("footer");
        Assert.NotNull(footer);

        // 2. Search input & navbar toggler accessibility
        IElement? searchInput = doc.QuerySelector("#repo-search-input");
        Assert.NotNull(searchInput);
        Assert.False(string.IsNullOrWhiteSpace(searchInput!.GetAttribute("aria-label")));

        IElement? toggler = doc.QuerySelector("button.navbar-toggler");
        Assert.NotNull(toggler);
        Assert.False(string.IsNullOrWhiteSpace(toggler!.GetAttribute("aria-label")));

        // 3. Modal dialog ARIA contract
        IElement? modal = doc.QuerySelector("#diagram-inspector-modal");
        Assert.NotNull(modal);
        Assert.Equal("dialog", modal!.GetAttribute("role"));
        Assert.Equal("true", modal.GetAttribute("aria-modal"));
        Assert.Equal("diagram-inspector-title", modal.GetAttribute("aria-labelledby"));

        IElement? closeModalBtn = modal.QuerySelector("button.btn-close-obsidian");
        Assert.NotNull(closeModalBtn);
        Assert.False(string.IsNullOrWhiteSpace(closeModalBtn!.GetAttribute("aria-label")));

        // 4. Tablists & tab ARIA completeness
        foreach (string tabSelector in new[]
                 {
                     "#hub-tabs button[role='tab']",
                     "#cornerstone-subtabs button[role='tab']"
                 })
        {
            var tabs = doc.QuerySelectorAll(tabSelector);
            Assert.NotEmpty(tabs);
            foreach (IElement tab in tabs)
            {
                Assert.False(string.IsNullOrWhiteSpace(tab.GetAttribute("aria-controls")), $"Tab {tab.Id} missing aria-controls.");
                Assert.Contains(tab.GetAttribute("aria-selected"), new[] { "true", "false" });
            }
        }

        // 5. All buttons & interactive diagram cards must have an accessible name
        var unnamedButtons = doc.QuerySelectorAll("button")
            .Where(b => string.IsNullOrWhiteSpace(b.TextContent) &&
                        string.IsNullOrWhiteSpace(b.GetAttribute("aria-label")) &&
                        string.IsNullOrWhiteSpace(b.GetAttribute("title")))
            .Select(b => b.OuterHtml)
            .ToList();
        Assert.Empty(unnamedButtons);

        var diagramButtons = doc.QuerySelectorAll(".card-diagram[role='button']");
        Assert.Equal(36, diagramButtons.Length);
        foreach (IElement cardDiagram in diagramButtons)
        {
            Assert.False(string.IsNullOrWhiteSpace(cardDiagram.GetAttribute("aria-label")));
            Assert.Equal("0", cardDiagram.GetAttribute("tabindex"));
        }

        // 6. All sponsor icon links must have aria-label
        foreach (IElement sponsorLink in doc.QuerySelectorAll(".header-sponsor-icon"))
        {
            Assert.False(string.IsNullOrWhiteSpace(sponsorLink.GetAttribute("aria-label")));
        }

        // 7. Rendered text must not contain raw placeholder markers or replacement characters
        string renderedText = doc.Body?.TextContent ?? string.Empty;
        Assert.DoesNotContain("\uFFFD", renderedText);
        Assert.DoesNotContain("???", renderedText);
    }
}
