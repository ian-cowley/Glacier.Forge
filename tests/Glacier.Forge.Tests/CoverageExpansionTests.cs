using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Forge;
using Glacier.Forge.Backend;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NpgsqlTypes;
using Xunit;

namespace Glacier.Forge.Tests;

[Collection("LicenseTests")]
public class CoverageExpansionTests
{
    private sealed class RecordingSink : IRelationalSink
    {
        public int RecordCount { get; private set; }
        public int FlushCount { get; private set; }
        public bool Disposed { get; private set; }
        public List<(int Index, string Value, FieldValueKind Kind)> Writes { get; } = [];

        public Task InitializeAsync(string connectionString, string targetTable, ColumnSchema[] schema) => Task.CompletedTask;
        public void StartRecord() { }
        public void WriteField(int colIndex, ReadOnlySpan<byte> value, ReadOnlySpan<byte> line, FieldValueKind kind = FieldValueKind.Auto)
        {
            Writes.Add((colIndex, Encoding.UTF8.GetString(value), kind));
        }

        public void EndRecord(bool commit, ReadOnlySpan<byte> line)
        {
            if (commit)
            {
                RecordCount++;
            }
        }

        public Task FlushBatchAsync()
        {
            FlushCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubDeliveryService : ILicenseDeliveryService
    {
        public int Calls { get; private set; }
        public string? LastProduct { get; private set; }
        public string? LastTier { get; private set; }
        public string? LastEmail { get; private set; }

        public Task DeliverAsync(string email, string product, string tier, string licenseKey, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastEmail = email;
            LastProduct = product;
            LastTier = tier;
            return Task.CompletedTask;
        }
    }

    private static int GetClosedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<int> ExecuteResultStatusCodeAsync(IResult result)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        using var provider = services.BuildServiceProvider();

        var ctx = new DefaultHttpContext { RequestServices = provider };
        ctx.Response.Body = new MemoryStream();
        await result.ExecuteAsync(ctx);
        return ctx.Response.StatusCode;
    }

    private static DefaultHttpContext CreateSignedWebhook(string body, string secret, string? signatureOverride = null)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(bodyBytes);
        ctx.Request.ContentLength = bodyBytes.Length;

        if (signatureOverride != null)
        {
            ctx.Request.Headers["X-Signature"] = signatureOverride;
        }
        else
        {
            byte[] hmac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bodyBytes);
            ctx.Request.Headers["X-Signature"] = Convert.ToHexString(hmac).ToLowerInvariant();
        }
        return ctx;
    }

    // =========================================================================
    // Backend Coverage Tests
    // =========================================================================

    [Fact]
    public void Backend_BoundedWebhookIdempotencyStore_CoversCapacityValidationInProgressDirectCompleteAndStaleEviction()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedWebhookIdempotencyStore(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedWebhookIdempotencyStore(-5));

        var store = new BoundedWebhookIdempotencyStore(capacity: 2);

        // InProgress claim prevents concurrent duplicate
        Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("k1"));
        Assert.Equal(IdempotencyClaimResult.InProgress, store.TryAcquire("k1"));

        // Release removes InProgress, while Release on Completed or unknown is a no-op
        store.Release("k1");
        store.Release("unknown_key");

        // MarkCompleted on an unseen key inserts it directly
        store.MarkCompleted("direct_done");
        Assert.Equal(IdempotencyClaimResult.AlreadyCompleted, store.TryAcquire("direct_done"));
        store.Release("direct_done"); // Completed key must NOT be removed by Release
        Assert.Equal(IdempotencyClaimResult.AlreadyCompleted, store.TryAcquire("direct_done"));

        // Flood with acquire/release pairs so _fifoOrder grows past _capacity with stale heads
        for (int i = 0; i < 6; i++)
        {
            string tempKey = $"released_{i}";
            Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire(tempKey));
            store.Release(tempKey);
        }

        // Adding one more live entry triggers EvictIfFull + stale head pruning loop
        store.MarkCompleted("direct_done_2");
        store.MarkCompleted("direct_done_3");
        Assert.Equal(IdempotencyClaimResult.AlreadyCompleted, store.TryAcquire("direct_done_3"));
    }

    [Fact]
    public async Task Backend_SmtpLicenseDeliveryService_DeliversOverLoopbackSmtpWithAuthAndCustomPort()
    {
        string? prevHost = Environment.GetEnvironmentVariable("FORGE_SMTP_HOST");
        string? prevPort = Environment.GetEnvironmentVariable("FORGE_SMTP_PORT");
        string? prevSsl = Environment.GetEnvironmentVariable("FORGE_SMTP_ENABLE_SSL");
        string? prevUser = Environment.GetEnvironmentVariable("FORGE_SMTP_USER");
        string? prevPass = Environment.GetEnvironmentVariable("FORGE_SMTP_PASSWORD");
        string? prevFrom = Environment.GetEnvironmentVariable("FORGE_SMTP_FROM");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(cts.Token);
            using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };

            await writer.WriteLineAsync("220 localhost ESMTP FakeSmtp");
            while (!cts.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cts.Token);
                if (line == null) break;

                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250-localhost");
                    await writer.WriteLineAsync("250 AUTH LOGIN PLAIN");
                }
                else if (line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("235 Authentication successful");
                }
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                    while (true)
                    {
                        string? bodyLine = await reader.ReadLineAsync(cts.Token);
                        if (bodyLine == null || bodyLine == ".") break;
                    }
                    await writer.WriteLineAsync("250 Queued");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
                else
                {
                    await writer.WriteLineAsync("250 OK");
                }
            }
        }, cts.Token);

        try
        {
            Environment.SetEnvironmentVariable("FORGE_SMTP_HOST", "127.0.0.1");
            Environment.SetEnvironmentVariable("FORGE_SMTP_PORT", port.ToString());
            Environment.SetEnvironmentVariable("FORGE_SMTP_ENABLE_SSL", "false");
            Environment.SetEnvironmentVariable("FORGE_SMTP_USER", "smtp-user");
            Environment.SetEnvironmentVariable("FORGE_SMTP_PASSWORD", "smtp-pass");
            Environment.SetEnvironmentVariable("FORGE_SMTP_FROM", "noreply@glacier.dev");

            var svc = new SmtpLicenseDeliveryService();
            await svc.DeliverAsync("buyer@example.com", "Glacier.Forge", "Pro", "payload.sig", cts.Token);
            await serverTask;
        }
        finally
        {
            listener.Stop();
            Environment.SetEnvironmentVariable("FORGE_SMTP_HOST", prevHost);
            Environment.SetEnvironmentVariable("FORGE_SMTP_PORT", prevPort);
            Environment.SetEnvironmentVariable("FORGE_SMTP_ENABLE_SSL", prevSsl);
            Environment.SetEnvironmentVariable("FORGE_SMTP_USER", prevUser);
            Environment.SetEnvironmentVariable("FORGE_SMTP_PASSWORD", prevPass);
            Environment.SetEnvironmentVariable("FORGE_SMTP_FROM", prevFrom);
        }
    }

    [Fact]
    public async Task Backend_WebApplication_Routes_RootHealthAndWebhookEndpoints_InProcess()
    {
        string? prevPort = Environment.GetEnvironmentVariable("PORT");
        string? prevSecret = Environment.GetEnvironmentVariable("FORGE_WEBHOOK_SECRET");
        int port = GetClosedLoopbackPort();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"forge_web_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            Environment.SetEnvironmentVariable("PORT", port.ToString());
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", "whsec_inproc_1234567890abcdef");

            // 1. ContentRoot without wwwroot -> "/" returns fallback text "Glacier API Online"
            await using (var appNoHtml = Glacier.Forge.Backend.Program.BuildWebApplication(["--contentRoot", tempRoot]))
            {
                await appNoHtml.StartAsync();
                using var handler = new HttpClientHandler { UseProxy = false };
                using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

                var rootResp = await http.GetAsync("/");
                string rootBody = await rootResp.Content.ReadAsStringAsync();
                Assert.True(rootResp.StatusCode == HttpStatusCode.OK, $"GET / returned {(int)rootResp.StatusCode} ({rootResp.StatusCode}): {rootBody}");
                Assert.Equal("Glacier API Online", rootBody);

                var healthResp = await http.GetAsync("/health");
                Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
                Assert.Equal("Glacier API Online", await healthResp.Content.ReadAsStringAsync());

                using var headReq = new HttpRequestMessage(HttpMethod.Head, "/health");
                var headResp = await http.SendAsync(headReq);
                Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);

                // POST /webhooks/lemonsqueezy with bad signature -> 401
                var webhookResp = await http.PostAsync("/webhooks/lemonsqueezy", new StringContent("{}", Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Unauthorized, webhookResp.StatusCode);

                await appNoHtml.StopAsync();
            }

            // 2. ContentRoot with wwwroot/index.html -> "/" serves HTML file
            string wwwDir = Path.Combine(tempRoot, "wwwroot");
            Directory.CreateDirectory(wwwDir);
            await File.WriteAllTextAsync(Path.Combine(wwwDir, "index.html"), "<!doctype html><html><body>Glacier Test</body></html>");

            int port2 = GetClosedLoopbackPort();
            Environment.SetEnvironmentVariable("PORT", port2.ToString());
            await using (var appWithHtml = Glacier.Forge.Backend.Program.BuildWebApplication(["--contentRoot", tempRoot]))
            {
                await appWithHtml.StartAsync();
                using var handler = new HttpClientHandler { UseProxy = false };
                using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port2}") };
                var htmlResp = await http.GetAsync("/");
                Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
                Assert.Contains("Glacier Test", await htmlResp.Content.ReadAsStringAsync());
                await appWithHtml.StopAsync();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PORT", prevPort);
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", prevSecret);
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Backend_Webhook_CoversAllParserEdgeCasesTiersDatesConflictAndMissingKey()
    {
        const string secret = "whsec_live_9876543210abcdef9876543210";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LemonSqueezy:WebhookSecret"] = secret })
            .Build();

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string privatePem = ecdsa.ExportECPrivateKeyPem();

        string? prevEnvSecret = Environment.GetEnvironmentVariable("FORGE_WEBHOOK_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", null);
            var delivery = new StubDeliveryService();
            var store = new BoundedWebhookIdempotencyStore();

            // 1. Placeholder variants in IsValidWebhookSecret
            Assert.False(Glacier.Forge.Backend.Program.IsValidWebhookSecret("   "));
            Assert.False(Glacier.Forge.Backend.Program.IsValidWebhookSecret("PLACEHOLDER_1234567890"));

            // 2. 64-char non-hex X-Signature -> 401 (FormatException branch)
            var badHexCtx = CreateSignedWebhook("{}", secret, new string('Z', 64));
            Assert.Equal(StatusCodes.Status401Unauthorized,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(badHexCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));

            // 3. Missing ECDSA_PRIVATE_KEY -> 500
            string validOrder = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"id\":42,\"attributes\":{\"user_email\":\"ok@example.com\"}}}";
            var noKeyCtx = CreateSignedWebhook(validOrder, secret);
            Assert.Equal(StatusCodes.Status500InternalServerError,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(noKeyCtx.Request, config, delivery, "   ", CancellationToken.None, store)));

            // 4. InProgress idempotency key -> 409 Conflict
            Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("data:42"));
            var conflictCtx = CreateSignedWebhook(validOrder, secret);
            Assert.Equal(StatusCodes.Status409Conflict,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(conflictCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            store.Release("data:42");

            // 5. Fallback data.id idempotency + FirstOrderProductName + Monthly variant + scalar types (bool/number/null/object) + unknown keys
            string richJson = """
                {
                  "extra_top": [1, 2, 3],
                  "meta": { "extra_meta": true, "event_name": "order_created" },
                  "data": {
                    "type": "orders",
                    "id": 777,
                    "attributes": {
                      "unknown_attr": { "a": 1 },
                      "user_email": "starter@example.com",
                      "product_name": null,
                      "tier": null,
                      "variant_name": null,
                      "ends_at": null,
                      "renews_at": null,
                      "first_order_item": {
                        "sku": 123,
                        "product_name": "Glacier.Forge.Custom",
                        "variant_name": "Starter Monthly"
                      }
                    }
                  }
                }
                """;
            var richCtx = CreateSignedWebhook(richJson, secret);
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(richCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal("Glacier.Forge.Custom", delivery.LastProduct);
            Assert.Equal("Starter", delivery.LastTier);

            // 6. No order_id and no data.id + Pro tier + monthly variant_name + boolean/null/object scalars skipped
            string noIdJson = """
                {
                  "meta": { "event_name": "subscription_created" },
                  "data": {
                    "attributes": {
                      "user_email": "pro@example.com",
                      "tier": "Pro",
                      "variant_name": "Monthly Plan",
                      "first_order_item": "ignored_non_object"
                    }
                  }
                }
                """;
            var noIdCtx = CreateSignedWebhook(noIdJson, secret);
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(noIdCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal("Pro", delivery.LastTier);

            // 7. Non-order event -> 200 OK without delivery, with non-object meta/data
            string nonOrderJson = "{\"meta\":123,\"data\":[1,2]}";
            var nonOrderCtx = CreateSignedWebhook(nonOrderJson, secret);
            int beforeCalls = delivery.Calls;
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(nonOrderCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal(beforeCalls, delivery.Calls);

            // 8. Non-object attributes & nested scalar object on user_email -> 400
            string nonObjAttrJson = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"attributes\":null}}";
            var nonObjAttrCtx = CreateSignedWebhook(nonObjAttrJson, secret);
            Assert.Equal(StatusCodes.Status400BadRequest,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(nonObjAttrCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));

            string objEmailJson = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"attributes\":{\"user_email\":{\"nested\":true},\"order_id\":true,\"tier\":false}}}";
            var objEmailCtx = CreateSignedWebhook(objEmailJson, secret);
            Assert.Equal(StatusCodes.Status400BadRequest,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(objEmailCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));

            // 9. Trailing JSON tokens & truncated JSON -> 400
            foreach (string malformed in new[]
            {
                "{\"meta\":{}} {}",
                "{\"meta\":{\"event_name\":\"order_created\"",
                "{\"meta\":{\"event_name\":",
                "{\"data\":{\"attributes\":",
                "{\"data\":{\"attributes\":{\"first_order_item\":{\"variant_name\":"
            })
            {
                var badJsonCtx = CreateSignedWebhook(malformed, secret);
                Assert.Equal(StatusCodes.Status400BadRequest,
                    await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(badJsonCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            }

            // 10. ResolveTier & TryResolveSubscriptionEnd branches
            Assert.Equal("Pro", Glacier.Forge.Backend.Program.ResolveTier(null, null, null));
            Assert.Equal("Platinum", Glacier.Forge.Backend.Program.ResolveTier("Platinum", null, null));
            Assert.Equal("Starter", Glacier.Forge.Backend.Program.ResolveTier(null, "Basic Plan", null));
            Assert.Equal("Pro", Glacier.Forge.Backend.Program.ResolveTier(null, "Pro Yearly", null));

            DateTime now = new(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
            Assert.True(Glacier.Forge.Backend.Program.TryResolveSubscriptionEnd(null, null, "Custom", "Month Pass", now, out DateTime monthEnd));
            Assert.Equal(now.AddMonths(1), monthEnd);
            Assert.True(Glacier.Forge.Backend.Program.TryResolveSubscriptionEnd(null, null, "Custom", "Perpetual", now, out DateTime lifeEnd));
            Assert.Equal(now.AddYears(100), lifeEnd);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", prevEnvSecret);
        }
    }

    // =========================================================================
    // Glacier.Forge Coverage Tests
    // =========================================================================

    [Fact]
    public async Task HybridIoDispatcher_CoversEmptySmallMmfEmptyMmfMultiChunkAndPinning()
    {
        string smallFile = Path.Combine(Path.GetTempPath(), $"forge_small_{Guid.NewGuid():N}.jsonl");
        string emptyFile = Path.Combine(Path.GetTempPath(), $"forge_empty_{Guid.NewGuid():N}.jsonl");
        string largeFile = Path.Combine(Path.GetTempPath(), $"forge_chunk_{Guid.NewGuid():N}.jsonl");

        try
        {
            // 1. length <= 0 sync and async
            int emptySyncLen = -1;
            HybridIoDispatcher.ProcessFile(emptyFile, 0, span => emptySyncLen = span.Length);
            Assert.Equal(0, emptySyncLen);

            int emptyAsyncLen = -1;
            await HybridIoDispatcher.ProcessFileAsync(emptyFile, 0, mem =>
            {
                emptyAsyncLen = mem.Length;
                return Task.CompletedTask;
            });
            Assert.Equal(0, emptyAsyncLen);

            // 2. Small file (< 1 MB) sync ProcessFile
            byte[] smallBytes = Encoding.UTF8.GetBytes("{\"id\":1}\n{\"id\":2}\n");
            await File.WriteAllBytesAsync(smallFile, smallBytes);
            int readSync = 0;
            HybridIoDispatcher.ProcessFile(smallFile, smallBytes.Length, span => readSync = span.Length);
            Assert.Equal(smallBytes.Length, readSync);

            // 3. MemoryMapped with actualLength == 0 (requested >= 1 MB on 0-byte file)
            await File.WriteAllBytesAsync(emptyFile, Array.Empty<byte>());
            int mmfEmptySync = -1;
            HybridIoDispatcher.ProcessFile(emptyFile, 2 * 1024 * 1024, span => mmfEmptySync = span.Length);
            Assert.Equal(0, mmfEmptySync);

            int mmfEmptyAsync = -1;
            await HybridIoDispatcher.ProcessFileAsync(emptyFile, 2 * 1024 * 1024, mem =>
            {
                mmfEmptyAsync = mem.Length;
                return Task.CompletedTask;
            });
            Assert.Equal(0, mmfEmptyAsync);

            // 4. Multi-chunk MMF newline splitting + UnmanagedMemoryManager.Pin/Unpin & no-newline fallback
            byte[] largeBytes = new byte[1_150_000];
            Array.Fill(largeBytes, (byte)'x');
            largeBytes[400_000] = (byte)'\n'; // newline inside first 512 KB chunk
            // Second 512 KB chunk intentionally has NO newline to cover candidateChunk == 0 fallback!
            await File.WriteAllBytesAsync(largeFile, largeBytes);

            HybridIoDispatcher.MaxSpanChunkSizeForTesting = 512 * 1024;
            int syncChunkCount = 0;
            int syncTotal = 0;
            HybridIoDispatcher.ProcessFile(largeFile, largeBytes.Length, span =>
            {
                syncChunkCount++;
                syncTotal += span.Length;
            });
            Assert.True(syncChunkCount >= 3);
            Assert.Equal(largeBytes.Length, syncTotal);

            int asyncChunkCount = 0;
            int asyncTotal = 0;
            ReadOnlyMemory<byte> capturedDisposedMem = default;
            await HybridIoDispatcher.ProcessFileAsync(largeFile, largeBytes.Length, mem =>
            {
                asyncChunkCount++;
                asyncTotal += mem.Length;
                using var handle = mem.Pin();
                capturedDisposedMem = mem;
                return Task.CompletedTask;
            });
            Assert.True(asyncChunkCount >= 3);
            Assert.Equal(largeBytes.Length, asyncTotal);

            // Accessing Memory after chunk manager disposed throws ObjectDisposedException
            Assert.Throws<ObjectDisposedException>(() => _ = capturedDisposedMem.Span);
        }
        finally
        {
            HybridIoDispatcher.MaxSpanChunkSizeForTesting = 1024 * 1024 * 1024;
            if (File.Exists(smallFile)) File.Delete(smallFile);
            if (File.Exists(emptyFile)) File.Delete(emptyFile);
            if (File.Exists(largeFile)) File.Delete(largeFile);
        }
    }

    [Fact]
    public void LicenseManager_CoversMalformedFormatNullPayloadAndAppConfigSerialization()
    {
        DateTime? prevOverride = LicenseManager.OverrideBuildDate;
        string prevPublicKey = LicenseManager.PublicKeyPem;

        try
        {
            Assert.False(LicenseManager.ValidateLicense("no_dot_separator"));
            Assert.False(LicenseManager.ValidateLicense("not_base64!.also_bad!"));

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            LicenseManager.PublicKeyPem = ecdsa.ExportSubjectPublicKeyInfoPem();
            byte[] nullJson = Encoding.UTF8.GetBytes("null");
            byte[] sig = ecdsa.SignData(nullJson, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            Assert.False(LicenseManager.ValidateLicense($"{Convert.ToBase64String(nullJson)}.{Convert.ToBase64String(sig)}"));

            // Exercise LicenseJsonContext AppConfig + ConnectionStringsSection
            var cfg = JsonSerializer.Deserialize(
                "{\"ConnectionStrings\":{\"SqlServer\":\"Server=a;\",\"Postgres\":\"Host=b;\"}}",
                LicenseJsonContext.Default.AppConfig);
            Assert.NotNull(cfg);
            Assert.Equal("Server=a;", cfg!.ConnectionStrings.SqlServer);
            Assert.Equal("Host=b;", cfg.ConnectionStrings.Postgres);
        }
        finally
        {
            LicenseManager.OverrideBuildDate = prevOverride;
            LicenseManager.PublicKeyPem = prevPublicKey;
        }
    }

    [Fact]
    public void SchemaValidator_CoversAllRemainingTypesAndBranches()
    {
        var cols = new[]
        {
            new ColumnSchema { Index = 0, ColumnName = "c_int", DataType = "int4" },
            new ColumnSchema { Index = 1, ColumnName = "c_sm", DataType = "int2" },
            new ColumnSchema { Index = 2, ColumnName = "c_ty", DataType = "tinyint" },
            new ColumnSchema { Index = 3, ColumnName = "c_bg", DataType = "int8" },
            new ColumnSchema { Index = 4, ColumnName = "c_uid", DataType = "uuid" },
            new ColumnSchema { Index = 5, ColumnName = "c_str", DataType = "varchar", MaxLength = 2000 },
            new ColumnSchema { Index = 6, ColumnName = "c_dt", DataType = "datetime" },
            new ColumnSchema { Index = 7, ColumnName = "c_js", DataType = "json" },
            new ColumnSchema { Index = 8, ColumnName = "c_fl", DataType = "real" },
            new ColumnSchema { Index = 9, ColumnName = "c_db", DataType = "float8" },
            new ColumnSchema { Index = 10, ColumnName = "c_dc", DataType = "numeric" },
            new ColumnSchema { Index = 11, ColumnName = "c_unk", DataType = "bytea" }
        };

        Assert.Equal("int4", cols[0].DataType);

        var validator = new SchemaValidator();
        validator.LoadSchema(cols, new Dictionary<string, string> { ["ignored_alias"] = "nonexistent_col" });

        static bool Check(ColumnSchema col, string jsonLiteral)
        {
            byte[] bytes = Encoding.UTF8.GetBytes($"{{\"v\":{jsonLiteral}}}");
            var r = new Utf8JsonReader(bytes);
            Assert.True(r.Read());
            Assert.True(r.Read());
            Assert.True(r.Read());
            return SchemaValidator.IsValidFormat(col, ref r);
        }

        Assert.False(Check(cols[0], "true"));
        Assert.False(Check(cols[1], "true"));
        Assert.True(Check(cols[2], "true"));
        Assert.True(Check(cols[2], "false"));
        Assert.False(Check(cols[2], "{}"));
        Assert.False(Check(cols[3], "true"));
        Assert.False(Check(cols[4], "123"));

        // Long escaped string (> 1024 bytes) triggers ArrayPool rent in SchemaValidator
        string longEscaped = "\"" + string.Concat(System.Linq.Enumerable.Repeat("\\u0041", 300)) + "\"";
        Assert.True(Check(cols[5], longEscaped));

        Assert.False(Check(cols[6], "123"));
        Assert.True(Check(cols[7], "\"scalar_json\""));
        Assert.False(Check(cols[8], "true"));
        Assert.False(Check(cols[9], "true"));
        Assert.False(Check(cols[10], "true"));
        Assert.True(Check(cols[11], "\"anything\""));
    }

    [Fact]
    public async Task PostgresSink_CoversAllTypesFallbacksErrorStatesAndConnectionFailureCleanup()
    {
        Assert.Throws<ArgumentException>(() => PostgresSink.QuoteIdentifier(" "));
        Assert.Throws<ArgumentException>(() => PostgresSink.QuoteIdentifier("\"\""));
        Assert.Throws<ArgumentException>(() => PostgresSink.QuoteTableName("bad\0name"));
        Assert.Equal("\"events\"", PostgresSink.QuoteTableName("events"));

        var schema = new[]
        {
            new ColumnSchema { Index = 0, ColumnName = "i32", DataType = "integer", IsNullable = true },
            new ColumnSchema { Index = 1, ColumnName = "i16", DataType = "smallint", IsNullable = true },
            new ColumnSchema { Index = 2, ColumnName = "u8", DataType = "tinyint", IsNullable = true },
            new ColumnSchema { Index = 3, ColumnName = "i64", DataType = "bigint", IsNullable = true },
            new ColumnSchema { Index = 4, ColumnName = "uid", DataType = "uuid", IsNullable = true },
            new ColumnSchema { Index = 5, ColumnName = "b", DataType = "boolean", IsNullable = true },
            new ColumnSchema { Index = 6, ColumnName = "dt", DataType = "timestamp", IsNullable = true },
            new ColumnSchema { Index = 7, ColumnName = "f4", DataType = "real", IsNullable = true },
            new ColumnSchema { Index = 8, ColumnName = "f8", DataType = "float8", IsNullable = true },
            new ColumnSchema { Index = 9, ColumnName = "dec", DataType = "decimal", IsNullable = true },
            new ColumnSchema { Index = 10, ColumnName = "txt", DataType = "text", IsNullable = true }
        };

        var sink = new PostgresSink();
        int closedPort = GetClosedLoopbackPort();
        await sink.InitializeAsync($"Host=127.0.0.1;Port={closedPort};Database=test;Timeout=1", "my_table", schema);

        // Flush with 0 records returns immediately
        await sink.FlushBatchAsync();

        // Guard exceptions
        Assert.Throws<InvalidOperationException>(() => sink.WriteField(0, "1"u8, "1"u8));
        Assert.Throws<InvalidOperationException>(() => sink.EndRecord(true, "1"u8));

        // Discarded record
        sink.StartRecord();
        sink.EndRecord(commit: false, ReadOnlySpan<byte>.Empty);

        // Record with valid decimal + Auto "null" + Auto "true"/"false" on integer/smallint/text + scratch > 4096 bytes
        byte[] line = "{\"x\":1}"u8.ToArray();
        sink.StartRecord();
        sink.WriteField(0, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanTrue);
        sink.WriteField(1, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanTrue);
        sink.WriteField(2, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.WriteField(3, "9999999999"u8, line);
        sink.WriteField(4, "11111111-1111-1111-1111-111111111111"u8, line);
        sink.WriteField(5, "0"u8, line);
        sink.WriteField(6, "2026-12-12 10:20:30"u8, line); // DateTime.TryParse fallback
        sink.WriteField(7, "1.25"u8, line);
        sink.WriteField(8, "2.5"u8, line);
        sink.WriteField(9, "123.45"u8, line);
        byte[] hugeString = Encoding.UTF8.GetBytes(new string('S', 5000));
        sink.WriteField(10, hugeString, line);
        sink.EndRecord(commit: true, line);

        Assert.Equal(1, sink.GetBufferedInt32(0, 0));
        Assert.Equal((short)1, sink.GetBufferedInt16(1, 0));
        Assert.Equal((short)0, sink.GetBufferedInt16(2, 0));
        Assert.False(sink.GetBufferedBoolean(5, 0));

        // Record with BooleanFalse on int/smallint/text, BooleanTrue on text, empty scratch, and invalid scalar fallbacks -> NULL
        sink.StartRecord();
        sink.WriteField(0, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.WriteField(1, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.WriteField(2, "bad_u8"u8, line);
        sink.WriteField(3, "bad_i64"u8, line);
        sink.WriteField(4, "bad_uid"u8, line);
        sink.WriteField(5, "bad_bool"u8, line);
        sink.WriteField(6, "bad_date"u8, line);
        sink.WriteField(7, "bad_f4"u8, line);
        sink.WriteField(8, "bad_f8"u8, line);
        sink.WriteField(9, "bad_dec"u8, line);
        sink.WriteField(10, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanTrue);
        sink.EndRecord(commit: true, line);

        Assert.Equal(0, sink.GetBufferedInt32(0, 1));
        Assert.Equal((short)0, sink.GetBufferedInt16(1, 1));
        Assert.True(sink.IsBufferedNull(2, 1));
        Assert.True(sink.IsBufferedNull(3, 1));
        Assert.True(sink.IsBufferedNull(4, 1));
        Assert.True(sink.IsBufferedNull(5, 1));
        Assert.True(sink.IsBufferedNull(6, 1));
        Assert.True(sink.IsBufferedNull(7, 1));
        Assert.True(sink.IsBufferedNull(8, 1));
        Assert.True(sink.IsBufferedNull(9, 1));
        Assert.Equal("true", sink.GetBufferedString(10, 1));

        // Record with Auto ""/null + invalid int/smallint + BooleanFalse on text
        sink.StartRecord();
        sink.WriteField(0, "bad_i32"u8, line);
        sink.WriteField(1, "bad_i16"u8, line);
        sink.WriteField(5, "1"u8, line);
        sink.WriteField(10, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.EndRecord(commit: true, line);

        Assert.True(sink.IsBufferedNull(0, 2));
        Assert.True(sink.IsBufferedNull(1, 2));
        Assert.True(sink.GetBufferedBoolean(5, 2));
        Assert.Equal("false", sink.GetBufferedString(10, 2));

        // MapToNpgsqlDbType full switch coverage
        Assert.Equal(NpgsqlDbType.Integer, PostgresSink.MapToNpgsqlDbType("int"));
        Assert.Equal(NpgsqlDbType.Bigint, PostgresSink.MapToNpgsqlDbType("bigint"));
        Assert.Equal(NpgsqlDbType.Boolean, PostgresSink.MapToNpgsqlDbType("boolean"));
        Assert.Equal(NpgsqlDbType.Timestamp, PostgresSink.MapToNpgsqlDbType("timestamp"));
        Assert.Equal(NpgsqlDbType.TimestampTz, PostgresSink.MapToNpgsqlDbType("timestamptz"));
        Assert.Equal(NpgsqlDbType.Date, PostgresSink.MapToNpgsqlDbType("date"));
        Assert.Equal(NpgsqlDbType.Numeric, PostgresSink.MapToNpgsqlDbType("numeric"));
        Assert.Equal(NpgsqlDbType.Json, PostgresSink.MapToNpgsqlDbType("json"));
        Assert.Equal(NpgsqlDbType.Jsonb, PostgresSink.MapToNpgsqlDbType("jsonb"));
        Assert.Equal(NpgsqlDbType.Text, PostgresSink.MapToNpgsqlDbType("varchar"));

        // Record 4: > 5 MB string triggers AppendStringToBuffer growth + Boolean "True" fallback + DateTime 'O' roundtrip & 'G' fallback + LineSlice OOB guard
        sink.StartRecord();
        byte[] over5Mb = Encoding.UTF8.GetBytes(new string('M', 5_200_000));
        sink.WriteField(5, "True"u8, line);
        sink.WriteField(6, "2026-12-12T10:20:30.0000000Z"u8, line);
        sink.WriteField(10, over5Mb, line);
        sink.EndRecord(commit: true, line);

        byte[] lineGDate = "12/12/2026 10:20:30"u8.ToArray();
        sink.StartRecord();
        sink.WriteField(6, lineGDate, lineGDate);
        sink.WriteField(10, line[..4], line); // LineSlice offset+length=4 > shorter EndRecord span
        sink.EndRecord(commit: true, line[..1]);

        // FlushBatchAsync / DisposeAsync against closed port covers EnsureOpenConnectionAsync (both null and non-open branches) + DisposeAsync finally cleanup
        await Assert.ThrowsAnyAsync<Exception>(() => sink.FlushBatchAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => sink.FlushBatchAsync());
        await Assert.ThrowsAnyAsync<Exception>(async () => await sink.DisposeAsync());
        Assert.False(sink.HasActiveConnection);
    }

    [Fact]
    public async Task SqlServerSink_CoversAllTypesFallbacksReaderOverridesAndErrorPaths()
    {
        Assert.Throws<ArgumentException>(() => SqlServerSink.QuoteSqlServerTableName(" "));
        Assert.Equal("[dbo].[users]", SqlServerSink.QuoteSqlServerTableName("[dbo].[users]"));
        Assert.Equal("[users]", SqlServerSink.QuoteSqlServerTableName("users"));

        var schema = new[]
        {
            new ColumnSchema { Index = 0, ColumnName = "i32", DataType = "int", IsNullable = true },
            new ColumnSchema { Index = 1, ColumnName = "i16", DataType = "smallint", IsNullable = true },
            new ColumnSchema { Index = 2, ColumnName = "u8", DataType = "tinyint", IsNullable = true },
            new ColumnSchema { Index = 3, ColumnName = "i64", DataType = "bigint", IsNullable = true },
            new ColumnSchema { Index = 4, ColumnName = "uid", DataType = "uniqueidentifier", IsNullable = true },
            new ColumnSchema { Index = 5, ColumnName = "b", DataType = "bit", IsNullable = true },
            new ColumnSchema { Index = 6, ColumnName = "dt", DataType = "datetime2", IsNullable = true },
            new ColumnSchema { Index = 7, ColumnName = "f4", DataType = "real", IsNullable = true },
            new ColumnSchema { Index = 8, ColumnName = "f8", DataType = "float8", IsNullable = true },
            new ColumnSchema { Index = 9, ColumnName = "dec", DataType = "decimal", IsNullable = true },
            new ColumnSchema { Index = 10, ColumnName = "txt", DataType = "nvarchar", IsNullable = true, MaxLength = 4 }
        };

        var sink = new SqlServerSink();
        sink.InitializeBuffersForTesting(schema);

        // Flush with 0 records is no-op; flush with uninitialized connection throws
        await sink.FlushBatchAsync();
        Assert.Throws<InvalidOperationException>(() => sink.WriteField(0, "1"u8, "1"u8));
        Assert.Throws<InvalidOperationException>(() => sink.EndRecord(true, "1"u8));

        sink.StartRecord();
        sink.EndRecord(commit: false, ReadOnlySpan<byte>.Empty);

        byte[] line = "{\"x\":1}"u8.ToArray();
        // Row 0: BooleanTrue/False + Auto "true"/"false"/"null" + DateTime fallback + large scratch > 4096
        sink.StartRecord();
        sink.WriteField(0, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanTrue);
        sink.WriteField(1, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.WriteField(2, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanTrue);
        sink.WriteField(3, "42"u8, line);
        sink.WriteField(4, "null"u8, line);
        sink.WriteField(5, "true"u8, line);
        sink.WriteField(6, "2026-12-12 08:30:00"u8, line);
        sink.WriteField(7, "1.5"u8, line);
        sink.WriteField(8, "2.5"u8, line);
        sink.WriteField(9, "9.99"u8, line);
        byte[] longText = Encoding.UTF8.GetBytes(new string('Q', 5000));
        sink.WriteField(10, longText, line);
        sink.EndRecord(commit: true, line);

        // Row 1: invalid fallbacks -> DBNull + BooleanFalse on int/tinyint/text
        sink.StartRecord();
        sink.WriteField(0, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.WriteField(1, "bad_i16"u8, line);
        sink.WriteField(2, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.WriteField(3, "bad_i64"u8, line);
        sink.WriteField(4, "bad_uid"u8, line);
        sink.WriteField(5, "false"u8, line);
        sink.WriteField(6, "bad_date"u8, line);
        sink.WriteField(7, "bad_f4"u8, line);
        sink.WriteField(8, "bad_f8"u8, line);
        sink.WriteField(9, "bad_dec"u8, line);
        sink.WriteField(10, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanTrue);
        sink.EndRecord(commit: true, line);

        // Row 2: invalid int/tinyint/bool + BooleanFalse on text
        sink.StartRecord();
        sink.WriteField(0, "bad_i32"u8, line);
        sink.WriteField(2, "bad_u8"u8, line);
        sink.WriteField(5, "bad_bool"u8, line);
        sink.WriteField(10, ReadOnlySpan<byte>.Empty, line, FieldValueKind.BooleanFalse);
        sink.EndRecord(commit: true, line);

        // Row 3: bit "1"/"0"/"True", datetime 'O', and >5M char string triggers PooledBatchDataReader string buffer growth
        sink.StartRecord();
        sink.WriteField(5, "1"u8, line);
        sink.WriteField(6, "2026-12-12T08:30:00.0000000Z"u8, line);
        sink.WriteField(10, Encoding.UTF8.GetBytes(new string('W', 5_200_000)), line);
        sink.EndRecord(commit: true, line);

        sink.StartRecord();
        sink.WriteField(5, "0"u8, line);
        sink.EndRecord(commit: true, line);

        sink.StartRecord();
        sink.WriteField(5, "True"u8, line);
        byte[] gDate = "12/12/2026 08:30:00"u8.ToArray();
        sink.WriteField(6, gDate, gDate);
        sink.WriteField(10, line[..4], line);
        sink.EndRecord(commit: true, line[..1]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sink.FlushBatchAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sink.DisposeAsync());

        var r = sink.DataReader;
        r.Reset(sink.BufferedRecordCount);
        Assert.Equal(11, r.FieldCount);
        Assert.Equal(0, r.Depth);
        Assert.False(r.IsClosed);
        Assert.Equal(-1, r.RecordsAffected);
        Assert.True(r.HasRows);
        Assert.Equal("i32", r.GetName(0));
        Assert.Equal(0, r.GetOrdinal("I32"));
        Assert.Equal(-1, r.GetOrdinal("missing"));
        Assert.Equal("int", r.GetDataTypeName(0));

        Assert.True(r.Read());
        object[] rowValues = new object[11];
        Assert.Equal(11, r.GetValues(rowValues));
        Assert.Equal(DBNull.Value, r[4]);
        Assert.Equal(1, r["i32"]);
        Assert.IsType<System.Data.SqlTypes.SqlChars>(r.GetValue(10)); // grew SqlChars beyond MaxLength=4

        Assert.True(r.Read());
        Assert.Equal("true", r.GetString(10));
        Assert.True(r.Read());
        Assert.Equal("false", r.GetString(10));
        Assert.True(r.Read());
        Assert.True(r.GetBoolean(5));
        Assert.True(r.Read());
        Assert.False(r.GetBoolean(5));
        Assert.True(r.Read());
        Assert.True(r.GetBoolean(5));
        Assert.False(r.Read());

        Assert.False(r.NextResult());
        r.Close();
        Assert.Throws<NotSupportedException>(() => r.GetEnumerator());
        Assert.Throws<NotSupportedException>(() => r.GetBytes(0, 0, null, 0, 0));
        Assert.Throws<NotSupportedException>(() => r.GetChar(0));
        Assert.Throws<NotSupportedException>(() => r.GetChars(0, 0, null, 0, 0));

        r.ClearBatch();
        Assert.False(r.HasRows);

        // Dispose empty sink cleanly
        var emptySink = new SqlServerSink();
        emptySink.InitializeBuffersForTesting(schema);
        await emptySink.DisposeAsync();

        // InitializeAsync against closed loopback port exercises connection setup path
        int closedPort = GetClosedLoopbackPort();
        var connSink = new SqlServerSink();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            connSink.InitializeAsync($"Server=127.0.0.1,{closedPort};Database=test;Connect Timeout=1;Encrypt=false", "dbo.t", schema));
    }

    [Fact]
    public async Task GlacierForgeProgram_CoversMainCliRoutesOverridesSchemaReadersAndEdgeRecords()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"forge_cli_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string inputFile = Path.Combine(tempDir, "input.jsonl");
        string dlqFile = Path.Combine(tempDir, "nested", "dlq.jsonl");
        string? prevLicenseEnv = Environment.GetEnvironmentVariable("GLACIER_LICENSE");
        var prevSchemaOverride = Program.FetchSchemaOverride;
        var prevSinkOverride = Program.CreateSinkOverride;
        var prevStdinOverride = Program.OpenStdinOverride;

        try
        {
            Environment.SetEnvironmentVariable("GLACIER_LICENSE", null);

            // 1. Help & invalid argument branches
            Assert.Equal(0, await Program.Main(["--help"]));
            Assert.Equal(0, await Program.Main(["-h"]));
            Assert.Equal(0, await Program.Main(["-?"]));
            Assert.Equal(1, await Program.Main([]));
            Assert.Equal(1, await Program.Main(["--key", "bad_license_key", "--db", "postgres", "--table", "t"]));
            Assert.Equal(1, await Program.Main(["--db", "mysql", "--table", "t"]));
            Assert.Equal(1, await Program.Main(["--db", "pg", "--table", "t"])); // missing connection string

            // 2. Missing file & empty schema
            var schema = new[]
            {
                new ColumnSchema { Index = 0, ColumnName = "id", DataType = "integer", IsNullable = false },
                new ColumnSchema { Index = 1, ColumnName = "note", DataType = "varchar", IsNullable = true }
            };
            Program.FetchSchemaOverride = (_, _, _) => Task.FromResult(Array.Empty<ColumnSchema>());
            Assert.Equal(1, await Program.Main(["--db", "postgres", "--table", "public.t", "--conn", "Host=localhost"]));

            Program.FetchSchemaOverride = (_, _, _) => Task.FromResult(schema);
            Program.CreateSinkOverride = _ => new RecordingSink();
            Assert.Equal(1, await Program.Main(["--db", "sqlserver", "--table", "dbo.t", "-c", "Server=localhost", "-f", Path.Combine(tempDir, "missing.jsonl")]));

            // 3. Full --file + --dlq-file + --map run via Main
            await File.WriteAllTextAsync(inputFile, "{\"src_id\":1,\"note\":\"ok\"}\n{\"src_id\":\"bad\",\"note\":\"dlq\"}\n");
            var recordingSink = new RecordingSink();
            Program.CreateSinkOverride = _ => recordingSink;
            Assert.Equal(0, await Program.Main([
                "--db", "postgres",
                "--table", "public.t",
                "--conn", "Host=localhost",
                "--file", inputFile,
                "--dlq-file", dlqFile,
                "--map", "src_id:id"
            ]));
            Assert.Equal(1, recordingSink.RecordCount);
            Assert.True(recordingSink.Disposed);
            Assert.Contains("\"bad\"", await File.ReadAllTextAsync(dlqFile));

            // 4. Full --file WITHOUT --dlq-file + stdin via OpenStdinOverride
            var recordingSink2 = new RecordingSink();
            Program.CreateSinkOverride = _ => recordingSink2;
            Assert.Equal(0, await Program.Main(["--db", "pg", "--table", "public.t", "-c", "Host=localhost", "-f", inputFile, "--map", "src_id:id"]));
            Assert.Equal(1, recordingSink2.RecordCount);

            var stdinSink = new RecordingSink();
            Program.CreateSinkOverride = _ => stdinSink;
            Program.OpenStdinOverride = () => new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":9,\"note\":\"stdin\"}\n{\"id\":10,\"note\":\"last_no_nl\"}"));
            Assert.Equal(0, await Program.Main(["--db", "postgres", "--table", "public.t", "-c", "Host=localhost"]));
            Assert.Equal(2, stdinSink.RecordCount);

            // 5. Real FetchSchemaAsync error catch in Main when no override is set (Postgres + SqlServer) + real sink factory paths
            Program.FetchSchemaOverride = null;
            int closedPort = GetClosedLoopbackPort();
            Assert.Equal(1, await Program.Main(["--db", "postgres", "--table", "public.t", "-c", $"Host=127.0.0.1;Port={closedPort};Database=x;Timeout=1"]));
            Assert.Equal(1, await Program.Main(["--db", "sqlserver", "--table", "dbo.t", "-c", $"Server=127.0.0.1,{closedPort};Database=x;Connect Timeout=1;Encrypt=false"]));

            Program.FetchSchemaOverride = (_, _, _) => Task.FromResult(schema);
            Program.CreateSinkOverride = null;
            Assert.Equal(1, await Program.Main(["--db", "sqlserver", "--table", "dbo.t", "-c", $"Server=127.0.0.1,{closedPort};Database=x;Connect Timeout=1;Encrypt=false", "-f", inputFile]));
            Assert.Equal(1, await Program.Main(["--db", "postgres", "--table", "public.t", "-c", $"Host=127.0.0.1;Port={closedPort};Database=x;Timeout=1", "-f", inputFile, "--map", "src_id:id"]));
            Program.CreateSinkOverride = _ => new RecordingSink();

            // 6. ParsePostgresTableName + ReadSqlServerColumnsAsync + ReadPostgresColumnsAsync
            Assert.Equal(("analytics", "events"), Program.ParsePostgresTableName("analytics.events"));
            Assert.Equal(("public", "events"), Program.ParsePostgresTableName("events"));

            var sqlTable = new DataTable();
            sqlTable.Columns.Add("ColumnName", typeof(string));
            sqlTable.Columns.Add("DataType", typeof(string));
            sqlTable.Columns.Add("IsNullable", typeof(bool));
            sqlTable.Columns.Add("MaxLength", typeof(int));
            sqlTable.Rows.Add("id", "int", false, -1);
            sqlTable.Rows.Add("name", "nvarchar", true, 50);
            ColumnSchema[] readSqlCols = await Program.ReadSqlServerColumnsAsync(sqlTable.CreateDataReader());
            Assert.Equal(2, readSqlCols.Length);
            Assert.False(readSqlCols[0].IsNullable);
            Assert.Equal(50, readSqlCols[1].MaxLength);

            var pgTable = new DataTable();
            pgTable.Columns.Add("ColumnName", typeof(string));
            pgTable.Columns.Add("DataType", typeof(string));
            pgTable.Columns.Add("IsNullable", typeof(int));
            pgTable.Columns.Add("MaxLength", typeof(int));
            pgTable.Rows.Add("id", "integer", 0, -1);
            pgTable.Rows.Add("payload", "jsonb", 1, -1);
            ColumnSchema[] readPgCols = await Program.ReadPostgresColumnsAsync(pgTable.CreateDataReader());
            Assert.Equal(2, readPgCols.Length);
            Assert.True(readPgCols[1].IsNullable);

            // 7. ProcessRecord edge cases: >1024 escaped prop/value, truncated JSON, scalar root, and IngestStream >2048 line
            string longProp = "p_" + string.Concat(System.Linq.Enumerable.Repeat("\\u0061", 300));
            string longPropUnescaped = "p_" + new string('a', 300);
            string longVal = string.Concat(System.Linq.Enumerable.Repeat("\\u0042", 300));
            var edgeSchema = new[]
            {
                new ColumnSchema { Index = 0, ColumnName = longPropUnescaped, DataType = "varchar", IsNullable = false },
                new ColumnSchema { Index = 1, ColumnName = "doc", DataType = "jsonb", IsNullable = true }
            };
            var edgeValidator = new SchemaValidator();
            edgeValidator.LoadSchema(edgeSchema);
            var edgeSink = new RecordingSink();

            byte[] longRecord = Encoding.UTF8.GetBytes($"{{\"{longProp}\":\"{longVal}\",\"doc\":{{\"k\":1}}}}");
            Assert.True(Program.ProcessRecord(longRecord, edgeSink, edgeValidator, edgeSchema));

            Assert.False(Program.ProcessRecord("123"u8, edgeSink, edgeValidator, edgeSchema));
            Assert.False(Program.ProcessRecord(Encoding.UTF8.GetBytes($"{{\"{longPropUnescaped}\":"), edgeSink, edgeValidator, edgeSchema));
            Assert.False(Program.ProcessRecord("{\"unknown\":"u8, edgeSink, edgeValidator, edgeSchema));
            Assert.False(Program.ProcessRecord("{\"unknown\":{\"a\":"u8, edgeSink, edgeValidator, edgeSchema));
            Assert.False(Program.ProcessRecord("{\"doc\":{\"a\":"u8, edgeSink, edgeValidator, edgeSchema));

            // ProcessLine > 2048 bytes and empty lines via IngestStreamAsync + 10,000 batch flush + trailing invalid non-newline record
            var pipe = new System.IO.Pipelines.Pipe(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 0));
            string bigLine = $"{{\"{longPropUnescaped}\":\"{new string('Z', 2400)}\",\"doc\":null}}";
            var streamSb = new StringBuilder();
            streamSb.Append($"\n\r\n{bigLine}\r\n");
            string okRow = $"{{\"{longPropUnescaped}\":\"ok\",\"doc\":null}}\n";
            for (int i = 0; i < 10_000; i++)
            {
                streamSb.Append(okRow);
            }
            streamSb.Append("{bad_trailing_no_newline");
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(streamSb.ToString()));
            await pipe.Writer.CompleteAsync();
            var bigSink = new RecordingSink();
            await Program.IngestStreamAsync(pipe.Reader, bigSink, edgeValidator, edgeSchema);
            Assert.Equal(10_001, bigSink.RecordCount);
            Assert.True(bigSink.FlushCount >= 2);

            // 8. GLACIER_LICENSE env var + appsettings.json config resolution (using dummy closed-port strings)
            using var licEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string prevPub = LicenseManager.PublicKeyPem;
            DateTime? prevBuild = LicenseManager.OverrideBuildDate;
            string appSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            bool hadAppSettings = File.Exists(appSettingsPath);
            byte[]? prevAppSettingsBytes = hadAppSettings ? await File.ReadAllBytesAsync(appSettingsPath) : null;
            try
            {
                LicenseManager.PublicKeyPem = licEcdsa.ExportSubjectPublicKeyInfoPem();
                LicenseManager.OverrideBuildDate = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
                string validLic = Glacier.Forge.Backend.Program.GenerateLicenseKey(
                    "Glacier.Forge", "test@glacier.dev", "Pro", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), licEcdsa.ExportECPrivateKeyPem());
                Environment.SetEnvironmentVariable("GLACIER_LICENSE", validLic);

                await File.WriteAllTextAsync(appSettingsPath,
                    $"{{\"ConnectionStrings\":{{\"SqlServer\":\"Server=127.0.0.1,{closedPort};Database=d;Connect Timeout=1;Encrypt=false\",\"Postgres\":\"Host=127.0.0.1;Port={closedPort};Database=d;Timeout=1\"}}}}");

                Program.FetchSchemaOverride = (_, _, _) => Task.FromResult(schema);
                Program.CreateSinkOverride = _ => new RecordingSink();
                Assert.Equal(0, await Program.Main(["--db", "postgres", "--table", "public.t", "-f", inputFile, "--map", "src_id:id"]));
                Assert.Equal(0, await Program.Main(["--db", "sqlserver", "--table", "dbo.t", "-f", inputFile, "--map", "src_id:id"]));

                await File.WriteAllTextAsync(appSettingsPath, "{invalid_json");
                Assert.Equal(1, await Program.Main(["--db", "postgres", "--table", "public.t"]));

                // IngestFileWithDlqAsync without trailing newline
                string noNewlineFile = Path.Combine(tempDir, "no_nl.jsonl");
                await File.WriteAllTextAsync(noNewlineFile, "{\"src_id\":77,\"note\":\"eof\"}");
                Assert.Equal(0, await Program.Main(["--db", "postgres", "--table", "public.t", "-c", "Host=localhost", "-f", noNewlineFile, "--map", "src_id:id"]));

                // license.lic fallback in CWD + YOUR_ placeholder appsettings fallback
                Environment.SetEnvironmentVariable("GLACIER_LICENSE", null);
                await File.WriteAllTextAsync(appSettingsPath, "{\"ConnectionStrings\":{\"Postgres\":\"YOUR_CONN_HERE\"}}");
                await Program.Main(["--db", "postgres", "--table", "public.t"]);
                string prevCwd = Directory.GetCurrentDirectory();
                try
                {
                    Directory.SetCurrentDirectory(tempDir);
                    await File.WriteAllTextAsync(Path.Combine(tempDir, "license.lic"), validLic);
                    Assert.Equal(0, await Program.Main(["--db", "postgres", "--table", "public.t", "-c", "Host=localhost", "-f", noNewlineFile, "--map", "src_id:id"]));

                    // Locked license.lic triggers IOException catch cleanly
                    using (new FileStream(Path.Combine(tempDir, "license.lic"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        Assert.Equal(0, await Program.Main(["--db", "postgres", "--table", "public.t", "-c", "Host=localhost", "-f", noNewlineFile, "--map", "src_id:id"]));
                    }
                }
                finally
                {
                    Directory.SetCurrentDirectory(prevCwd);
                }
            }
            finally
            {
                LicenseManager.PublicKeyPem = prevPub;
                LicenseManager.OverrideBuildDate = prevBuild;
                if (hadAppSettings && prevAppSettingsBytes != null)
                {
                    await File.WriteAllBytesAsync(appSettingsPath, prevAppSettingsBytes);
                }
                else if (File.Exists(appSettingsPath))
                {
                    File.Delete(appSettingsPath);
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GLACIER_LICENSE", prevLicenseEnv);
            Program.FetchSchemaOverride = prevSchemaOverride;
            Program.CreateSinkOverride = prevSinkOverride;
            Program.OpenStdinOverride = prevStdinOverride;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
