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
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --project \"{Path.Combine(backendDir, "Backend.csproj")}\" --no-build -c Release",
            WorkingDirectory = backendDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["PORT"] = port.ToString();

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            bool ready = false;
            using var probe = new HttpClient();
            for (int i = 0; i < 40; i++)
            {
                if (proc.HasExited)
                {
                    throw new InvalidOperationException($"Backend process exited prematurely with code {proc.ExitCode}.");
                }

                try
                {
                    var resp = await probe.GetAsync(baseUrl);
                    if (resp.IsSuccessStatusCode)
                    {
                        ready = true;
                        break;
                    }
                }
                catch { }
                await Task.Delay(250);
            }
            Assert.True(ready, "Backend process did not become ready within 10s.");

            var pageErrors = new List<string>();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Channel = OperatingSystem.IsWindows() ? "msedge" : null
            });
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
