namespace Glacier.Forge.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp;
using Glacier.Forge.Backend;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Playwright;
using Xunit;

public class GlacierForgeWebUiTests
{
    private static string GetCallerFilePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static string FindForgeRepoRoot()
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
                if (File.Exists(Path.Combine(dir.FullName, "Glacier.Forge.slnx")) &&
                    File.Exists(Path.Combine(dir.FullName, "src", "Backend", "wwwroot", "index.html")))
                {
                    return dir.FullName;
                }

                string nestedForge = Path.Combine(dir.FullName, "Glacier.Forge");
                if (File.Exists(Path.Combine(nestedForge, "Glacier.Forge.slnx")) &&
                    File.Exists(Path.Combine(nestedForge, "src", "Backend", "wwwroot", "index.html")))
                {
                    return nestedForge;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate Glacier.Forge repository root containing Glacier.Forge.slnx and src/Backend/wwwroot/index.html.");
    }

    private static string FindIndexHtmlPath()
        => Path.Combine(FindForgeRepoRoot(), "src", "Backend", "wwwroot", "index.html");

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
        Assert.NotNull(doc.QuerySelector("button.btn-close-obsidian"));
        Assert.True(doc.QuerySelectorAll("button.btn-copy-code").Length >= 30);
    }

    private sealed class NoopLicenseDeliveryService : ILicenseDeliveryService
    {
        public Task DeliverAsync(string email, string product, string tier, string licenseKey, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("short", false)]
    [InlineData("YOUR_SECRET_HERE_123456", false)]
    [InlineData("CHANGE_ME_1234567890", false)]
    [InlineData("valid_production_webhook_secret_9876", true)]
    [Trait("Category", "Unit")]
    public void Backend_IsValidWebhookSecret_EnforcesLengthAndRejectsPlaceholders(string? secret, bool expected)
    {
        Assert.Equal(expected, Glacier.Forge.Backend.Program.IsValidWebhookSecret(secret));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Backend_HandleLemonSqueezyWebhookAsync_RejectsMissingSecretAndBadSignature()
    {
        var prevEnv = Environment.GetEnvironmentVariable("FORGE_WEBHOOK_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", null);
            var emptyConfig = new ConfigurationBuilder().Build();
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{}"));

            var resultMissingSecret = await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(
                httpContext.Request, emptyConfig, new NoopLicenseDeliveryService(), null);
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(resultMissingSecret);
            Assert.Equal(StatusCodes.Status500InternalServerError, ((IStatusCodeHttpResult)resultMissingSecret).StatusCode);

            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", "valid_production_webhook_secret_9876");
            httpContext = new DefaultHttpContext();
            httpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{}"));
            httpContext.Request.Headers["X-Signature"] = "bad_sig";

            var resultBadSig = await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(
                httpContext.Request, emptyConfig, new NoopLicenseDeliveryService(), null);
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(resultBadSig);
            Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)resultBadSig).StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", prevEnv);
        }
    }

    private static string ResolveBackendLaunchArguments(string backendDir, out string workingDir)
    {
        workingDir = backendDir;
        foreach (string config in new[] { "Release", "Debug" })
        {
            string dllPath = Path.Combine(backendDir, "bin", config, "net10.0", "Backend.dll");
            if (File.Exists(dllPath))
            {
                return $"exec \"{dllPath}\" --contentRoot \"{backendDir}\"";
            }
        }

        return $"run --project \"{Path.Combine(backendDir, "Backend.csproj")}\" --no-build -c Release";
    }

    private static async Task AssertNoOverflowOrClippedControlsAsync(IPage page, string stepName)
    {
        string[] issues = await page.EvaluateAsync<string[]>(@"() => {
            const problems = [];
            const docEl = document.documentElement;
            if (docEl.scrollWidth > docEl.clientWidth) {
                problems.push(`Horizontal overflow: scrollWidth=${docEl.scrollWidth} > clientWidth=${docEl.clientWidth}`);
            }

            const selectors = [
                '.navbar .nav-link',
                '.navbar .btn',
                '.header-sponsor-icon',
                '.filter-pill',
                '#hub-tabs .nav-link',
                '#cornerstone-subtabs .nav-link',
                '.template-tab-btn',
                '#template-copy-btn',
                '#template-download-btn'
            ];

            for (const sel of selectors) {
                for (const el of document.querySelectorAll(sel)) {
                    const style = window.getComputedStyle(el);
                    if (style.display === 'none' || style.visibility === 'hidden') continue;
                    const rect = el.getBoundingClientRect();
                    if (rect.width <= 0 || rect.height <= 0) continue;

                    if (rect.left < -1 || rect.right > window.innerWidth + 1) {
                        problems.push(`Clipped viewport [${sel}] '${el.textContent.trim()}': left=${rect.left.toFixed(1)}, right=${rect.right.toFixed(1)}, vw=${window.innerWidth}`);
                    }
                    if (el.scrollWidth > el.clientWidth + 2) {
                        problems.push(`Text clipped [${sel}] '${el.textContent.trim()}': scrollWidth=${el.scrollWidth} > clientWidth=${el.clientWidth}`);
                    }
                }
            }
            return problems;
        }");

        Assert.True(issues.Length == 0, $"[{stepName}] Layout/overflow issues:\n" + string.Join("\n", issues));
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task WebDashboard_Playwright_WalksSearchFiltersTabsSubtabsTemplatesAndModal()
    {
        if (Environment.GetEnvironmentVariable("GLACIER_RUN_E2E") != "1")
        {
            return;
        }

        string repoRoot = FindForgeRepoRoot();
        int port = GetFreePort();
        string baseUrl = $"http://127.0.0.1:{port}";

        string backendDir = Path.Combine(repoRoot, "src", "Backend");
        string launchArgs = ResolveBackendLaunchArguments(backendDir, out string workingDir);

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = launchArgs,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["PORT"] = port.ToString();
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        var stdOut = new List<string>();
        var stdErr = new List<string>();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (stdOut) stdOut.Add(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stdErr) stdErr.Add(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            bool ready = false;
            using var handler = new HttpClientHandler { UseProxy = false };
            using var probe = new HttpClient(handler);
            for (int i = 0; i < 60; i++)
            {
                if (proc.HasExited)
                {
                    throw new InvalidOperationException(
                        $"Backend process exited prematurely with code {proc.ExitCode}.\nOut: {string.Join("\n", stdOut)}\nErr: {string.Join("\n", stdErr)}");
                }

                try
                {
                    var resp = await probe.GetAsync($"{baseUrl}/health");
                    if (resp.IsSuccessStatusCode)
                    {
                        ready = true;
                        break;
                    }
                }
                catch { }
                await Task.Delay(250);
            }
            Assert.True(ready, "Backend process did not become ready within 15s.");

            var consoleErrors = new List<string>();
            var pageErrors = new List<string>();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Channel = OperatingSystem.IsWindows() ? "msedge" : null,
                Args = new[] { "--proxy-bypass-list=<-loopback>" }
            });

            await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                AcceptDownloads = true,
                ViewportSize = new ViewportSize { Width = 1280, Height = 800 }
            });
            await context.GrantPermissionsAsync(new[] { "clipboard-read", "clipboard-write" });

            var page = await context.NewPageAsync();
            page.Console += (_, msg) =>
            {
                if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                {
                    consoleErrors.Add(msg.Text);
                }
            };
            page.PageError += (_, err) => pageErrors.Add(err);

            foreach (var viewport in new[] { (Width: 1280, Height: 800), (Width: 1480, Height: 940) })
            {
                await page.SetViewportSizeAsync(viewport.Width, viewport.Height);
                await page.GotoAsync(baseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                await page.WaitForSelectorAsync("#repo-search-input");
                await AssertNoOverflowOrClippedControlsAsync(page, $"Initial {viewport.Width}x{viewport.Height}");

                // 1. Search input + zero-results empty state + reset
                await page.FillAsync("#repo-search-input", "Glacier.Tune");
                await page.PressAsync("#repo-search-input", "Enter");
                Assert.Equal("1", (await page.TextContentAsync("#repo-match-count"))?.Trim());

                await page.FillAsync("#repo-search-input", "no_matching_glacier_repo_xyz");
                await page.PressAsync("#repo-search-input", "Enter");
                Assert.Equal("0", (await page.TextContentAsync("#repo-match-count"))?.Trim());
                Assert.True(await page.Locator(".repo-empty-state").IsVisibleAsync());
                await page.ClickAsync(".btn-clear-filters");
                Assert.Equal("36", (await page.TextContentAsync("#repo-match-count"))?.Trim());

                // 2. All 6 category filter pills
                var filters = page.Locator("button.filter-pill[data-filter]");
                int filterCount = await filters.CountAsync();
                Assert.Equal(6, filterCount);
                for (int i = 0; i < filterCount; i++)
                {
                    await filters.Nth(i).ClickAsync();
                    await AssertNoOverflowOrClippedControlsAsync(page, $"Filter[{i}] {viewport.Width}x{viewport.Height}");
                }
                await page.ClickAsync("button.filter-pill[data-filter='all']");
                Assert.Equal("36", (await page.TextContentAsync("#repo-match-count"))?.Trim());

                // 3. All 5 main tabs
                foreach (var (tabId, paneId) in new[]
                         {
                             ("#tab-btn-standard", "#tab-standard"),
                             ("#tab-btn-matrix", "#tab-matrix"),
                             ("#tab-btn-cornerstones", "#tab-cornerstones"),
                             ("#tab-btn-science", "#tab-science"),
                             ("#tab-btn-starter", "#tab-starter")
                         })
                {
                    await page.ClickAsync(tabId);
                    Assert.Contains("active", await page.GetAttributeAsync(paneId, "class") ?? "");
                    await AssertNoOverflowOrClippedControlsAsync(page, $"Tab {tabId} {viewport.Width}x{viewport.Height}");
                }

                // 4. Cornerstone subtabs + interactive architecture step nodes
                await page.ClickAsync("#tab-btn-cornerstones");
                foreach (var (subId, subPaneId, stepSelector) in new[]
                         {
                             ("#subtab-forge-btn", "#cornerstone-forge", "#cornerstone-forge .diag-step-node"),
                             ("#subtab-inference-btn", "#cornerstone-inference", "#cornerstone-inference .diag-step-node"),
                             ("#subtab-gpu-btn", "#cornerstone-gpu", "#cornerstone-gpu .diag-step-node")
                         })
                {
                    await page.ClickAsync(subId);
                    Assert.Contains("active", await page.GetAttributeAsync(subPaneId, "class") ?? "");
                    var steps = page.Locator(stepSelector);
                    if (await steps.CountAsync() > 1)
                    {
                        await steps.Nth(1).ClickAsync();
                        Assert.Contains("active", await steps.Nth(1).GetAttributeAsync("class") ?? "");
                    }
                    await AssertNoOverflowOrClippedControlsAsync(page, $"Subtab {subId} {viewport.Width}x{viewport.Height}");
                }

                // 5. Starter templates: 4 tabs, copy, and download
                await page.ClickAsync("#tab-btn-starter");
                var tplTabs = page.Locator("button.template-tab-btn");
                int tplCount = await tplTabs.CountAsync();
                Assert.Equal(4, tplCount);
                for (int i = 0; i < tplCount; i++)
                {
                    await tplTabs.Nth(i).ClickAsync();
                    string tplText = await page.TextContentAsync("#template-code-display") ?? "";
                    Assert.False(string.IsNullOrWhiteSpace(tplText));
                    await AssertNoOverflowOrClippedControlsAsync(page, $"Template[{i}] {viewport.Width}x{viewport.Height}");
                }

                await page.ClickAsync("#template-copy-btn");
                var download = await page.RunAndWaitForDownloadAsync(() => page.ClickAsync("#template-download-btn"));
                Assert.EndsWith("_TEMPLATE.md", download.SuggestedFilename, StringComparison.Ordinal);

                // 6. Code snippet copy button
                await page.Locator("button.btn-copy-code").First.ClickAsync();

                // 7. Diagram inspector modal open & close
                await page.Locator(".card-diagram[data-project='Glacier.Forge']").ClickAsync();
                await page.WaitForSelectorAsync("#diagram-inspector-modal.show");
                Assert.Equal("Glacier.Forge", (await page.TextContentAsync("#modal-project-name"))?.Trim());
                Assert.True(await page.Locator("#modal-diagram-stage svg").CountAsync() == 1);
                await page.ClickAsync("#diagram-inspector-modal button.btn-close-obsidian");
                await page.WaitForFunctionAsync("() => !document.getElementById('diagram-inspector-modal').classList.contains('show')");
            }

            Assert.Empty(consoleErrors);
            Assert.Empty(pageErrors);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync();
                }
            }
            catch { }
        }
    }
}
