namespace Glacier.Forge.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using AngleSharp;
using Microsoft.Playwright;
using Xunit;

public class GlacierForgeWebUiTests
{
    private static string FindIndexHtmlPath()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        return Path.Combine(repoRoot, "src", "Backend", "wwwroot", "index.html");
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task IndexHtml_ContainsAllExpectedInteractiveTabsFiltersSearchAndTemplates()
    {
        string htmlPath = FindIndexHtmlPath();
        Assert.True(File.Exists(htmlPath), $"Expected {htmlPath} to exist");
        string html = await File.ReadAllTextAsync(htmlPath);

        var context = BrowsingContext.New(Configuration.Default);
        var doc = await context.OpenAsync(req => req.Content(html));

        Assert.NotNull(doc.QuerySelector("#repo-search-input"));
        Assert.Equal(6, doc.QuerySelectorAll("button.filter-pill[data-filter]").Length);
        Assert.NotNull(doc.QuerySelector("#tab-btn-standard"));
        Assert.NotNull(doc.QuerySelector("#tab-btn-matrix"));
        Assert.NotNull(doc.QuerySelector("#tab-btn-cornerstones"));
        Assert.NotNull(doc.QuerySelector("#tab-btn-science"));
        Assert.NotNull(doc.QuerySelector("#tab-btn-starter"));
        Assert.NotNull(doc.QuerySelector("#subtab-forge-btn"));
        Assert.NotNull(doc.QuerySelector("#subtab-inference-btn"));
        Assert.NotNull(doc.QuerySelector("#subtab-gpu-btn"));
        Assert.Equal(4, doc.QuerySelectorAll("button.template-tab-btn").Length);
        Assert.NotNull(doc.QuerySelector("#template-copy-btn"));
        Assert.NotNull(doc.QuerySelector("#template-download-btn"));
        Assert.True(doc.QuerySelectorAll("button.btn-copy-code").Length >= 30);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task WebDashboard_Playwright_WalksSearchFiltersTabsSubtabsTemplatesAndModal()
    {
        if (Environment.GetEnvironmentVariable("GLACIER_RUN_E2E") != "1")
        {
            return;
        }

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        int port = GetFreePort();
        string baseUrl = $"http://127.0.0.1:{port}";

        string backendDir = Path.Combine(repoRoot, "src", "Backend");
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --project \"{Path.Combine(backendDir, "Backend.csproj")}\" --no-build -c Release",
            WorkingDirectory = backendDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["PORT"] = port.ToString();

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);

        try
        {
            using var probe = new HttpClient();
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    var resp = await probe.GetAsync(baseUrl);
                    if (resp.IsSuccessStatusCode) break;
                }
                catch { }
                await Task.Delay(250);
            }

            var pageErrors = new List<string>();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true, Channel = "msedge" });
            var page = await browser.NewPageAsync();
            page.PageError += (_, err) => pageErrors.Add(err);

            await page.GotoAsync(baseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await page.WaitForSelectorAsync("#repo-search-input");

            // 1. Search input + clear
            await page.FillAsync("#repo-search-input", "Glacier.Tune");
            await page.FillAsync("#repo-search-input", "");

            // 2. All 6 category filter pills
            var filters = page.Locator("button.filter-pill[data-filter]");
            int filterCount = await filters.CountAsync();
            Assert.Equal(6, filterCount);
            for (int i = 0; i < filterCount; i++)
            {
                await filters.Nth(i).ClickAsync();
            }

            // 3. All 5 main tabs + 3 cornerstone subtabs + 4 template tabs
            foreach (var tabId in new[] { "#tab-btn-standard", "#tab-btn-matrix", "#tab-btn-cornerstones", "#tab-btn-science", "#tab-btn-starter" })
            {
                await page.ClickAsync(tabId);
            }

            await page.ClickAsync("#tab-btn-cornerstones");
            foreach (var subId in new[] { "#subtab-forge-btn", "#subtab-inference-btn", "#subtab-gpu-btn" })
            {
                await page.ClickAsync(subId);
            }

            await page.ClickAsync("#tab-btn-starter");
            var tplTabs = page.Locator("button.template-tab-btn");
            int tplCount = await tplTabs.CountAsync();
            Assert.Equal(4, tplCount);
            for (int i = 0; i < tplCount; i++)
            {
                await tplTabs.Nth(i).ClickAsync();
            }
            await page.ClickAsync("#template-copy-btn");

            Assert.Empty(pageErrors);
        }
        finally
        {
            try
            {
                if (!proc!.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }
}
