namespace Glacier.Forge.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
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

    private static string FindWwwRoot()
        => Path.Combine(FindForgeRepoRoot(), "src", "Backend", "wwwroot");

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WebPortal_MultiPageAssetsAndCatalog_ContainAll46PublicReposOnly()
    {
        string wwwRoot = FindWwwRoot();
        foreach (string page in new[] { "index.html", "ecosystem.html", "architecture.html", "training.html", "about.html", "style.css", "script.js" })
        {
            Assert.True(File.Exists(Path.Combine(wwwRoot, page)), $"Expected {page} to exist.");
        }

        string catalogPath = Path.Combine(wwwRoot, "js", "catalog-data.js");
        Assert.True(File.Exists(catalogPath), "Expected js/catalog-data.js to exist.");
        string catalogJs = await File.ReadAllTextAsync(catalogPath);

        var repoMatches = Regex.Matches(catalogJs, @"repo:\s*""(https://github\.com/ian-cowley/[^""]+)""");
        Assert.Equal(46, repoMatches.Count);

        var uniqueUrls = repoMatches.Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
        Assert.Equal(46, uniqueUrls.Count);

        foreach (string excluded in new[]
                 {
                     "Glacier.Predict",
                     "Glacier.Inference.Distributed",
                     "Glacier.StatsViz",
                     "Glacier.Windowing",
                     "tinypdf-csharp",
                     "AgentDevKit",
                     "Glacier.SpanCoder"
                 })
        {
            Assert.DoesNotContain(excluded, catalogJs, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("https://github.com/ian-cowley/SpanCoder", uniqueUrls);
        Assert.Contains("https://github.com/ian-cowley/Glacier.Pdf", uniqueUrls);

        string indexHtml = await File.ReadAllTextAsync(Path.Combine(wwwRoot, "index.html"));
        var context = BrowsingContext.New(Configuration.Default);
        var indexDoc = await context.OpenAsync(req => req.Content(indexHtml));
        Assert.Equal(2, indexDoc.QuerySelectorAll("[data-code-tab]").Length);
        Assert.NotNull(indexDoc.QuerySelector("button.btn-copy-code[data-copy-target]"));

        string ecoHtml = await File.ReadAllTextAsync(Path.Combine(wwwRoot, "ecosystem.html"));
        var ecoDoc = await context.OpenAsync(req => req.Content(ecoHtml));
        Assert.NotNull(ecoDoc.QuerySelector("#repo-search-input"));
        Assert.NotNull(ecoDoc.QuerySelector("#repo-match-count"));
        Assert.NotNull(ecoDoc.QuerySelector("#repo-grid"));
        Assert.Equal(7, ecoDoc.QuerySelectorAll("button.filter-pill[data-filter]").Length);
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

    private static async Task AssertNoOverflowOrBrokenImagesAsync(IPage page, string stepName)
    {
        string[] issues = await page.EvaluateAsync<string[]>(@"() => {
            const problems = [];
            const docEl = document.documentElement;
            if (docEl.scrollWidth > docEl.clientWidth) {
                problems.push(`Horizontal overflow: scrollWidth=${docEl.scrollWidth} > clientWidth=${docEl.clientWidth}`);
            }

            for (const img of document.querySelectorAll('img')) {
                const style = window.getComputedStyle(img);
                if (style.display === 'none' || img.closest('[hidden]')) continue;
                if (!img.complete || img.naturalWidth === 0) {
                    problems.push(`Broken image: ${img.getAttribute('src')}`);
                }
            }
            return problems;
        }");

        Assert.True(issues.Length == 0, $"[{stepName}] Layout/image issues:\n" + string.Join("\n", issues));
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task WebPortal_Playwright_WalksAllFivePagesAndCatalogFilters()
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

        try
        {
            bool ready = false;
            using var handler = new HttpClientHandler { UseProxy = false };
            using var probe = new HttpClient(handler);
            for (int i = 0; i < 60; i++)
            {
                if (proc.HasExited)
                {
                    throw new InvalidOperationException($"Backend exited prematurely with code {proc.ExitCode}.");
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
                ViewportSize = new ViewportSize { Width = 1440, Height = 900 }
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

            foreach (var viewport in new[] { (Width: 1440, Height: 900), (Width: 390, Height: 844) })
            {
                await page.SetViewportSizeAsync(viewport.Width, viewport.Height);

                foreach (string route in new[] { "/", "/ecosystem", "/architecture", "/training", "/about" })
                {
                    await page.GotoAsync($"{baseUrl}{route}", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
                    await AssertNoOverflowOrBrokenImagesAsync(page, $"{route} {viewport.Width}x{viewport.Height}");
                }

                // Ecosystem search & filters
                await page.GotoAsync($"{baseUrl}/ecosystem", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
                await page.WaitForSelectorAsync("#repo-grid .repo-card");
                Assert.Equal("46", (await page.TextContentAsync("#repo-match-count"))?.Trim());

                await page.FillAsync("#repo-search-input", "Glacier.Pdf");
                Assert.Equal("1", (await page.TextContentAsync("#repo-match-count"))?.Trim());

                await page.FillAsync("#repo-search-input", "no_matching_glacier_repo_xyz");
                Assert.Equal("0", (await page.TextContentAsync("#repo-match-count"))?.Trim());
                await page.ClickAsync(".btn-clear-filters");
                Assert.Equal("46", (await page.TextContentAsync("#repo-match-count"))?.Trim());

                await page.ClickAsync("button.filter-pill[data-filter='security']");
                Assert.Equal("3", (await page.TextContentAsync("#repo-match-count"))?.Trim());
                await AssertNoOverflowOrBrokenImagesAsync(page, $"/ecosystem?pillar=security {viewport.Width}x{viewport.Height}");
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
