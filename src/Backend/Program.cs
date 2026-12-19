using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Glacier.Forge.Backend;

public interface ILicenseDeliveryService
{
    Task DeliverAsync(string email, string product, string tier, string licenseKey, CancellationToken cancellationToken = default);
}

internal enum IdempotencyClaimResult : byte
{
    Acquired = 0,
    AlreadyCompleted = 1,
    InProgress = 2
}

internal interface IWebhookIdempotencyStore
{
    IdempotencyClaimResult TryAcquire(string key);
    void MarkCompleted(string key);
    void Release(string key);
}

internal sealed class BoundedWebhookIdempotencyStore : IWebhookIdempotencyStore
{
    private enum EntryState : byte
    {
        InProgress = 1,
        Completed = 2
    }

    private readonly struct IdempotencyEntry
    {
        public readonly EntryState State;
        public readonly long Generation;

        public IdempotencyEntry(EntryState state, long generation)
        {
            State = state;
            Generation = generation;
        }
    }

    private readonly int _capacity;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, IdempotencyEntry> _entries;
    private readonly Queue<(string Key, long Generation)> _fifoOrder;
    private long _nextGeneration;

    public BoundedWebhookIdempotencyStore(int capacity = 10_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _entries = new Dictionary<string, IdempotencyEntry>(StringComparer.Ordinal);
        _fifoOrder = new Queue<(string Key, long Generation)>();
    }

    public IdempotencyClaimResult TryAcquire(string key)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out IdempotencyEntry existing))
            {
                return existing.State == EntryState.Completed
                    ? IdempotencyClaimResult.AlreadyCompleted
                    : IdempotencyClaimResult.InProgress;
            }

            EvictIfFull();

            long generation = ++_nextGeneration;
            _entries[key] = new IdempotencyEntry(EntryState.InProgress, generation);
            _fifoOrder.Enqueue((key, generation));
            return IdempotencyClaimResult.Acquired;
        }
    }

    public void MarkCompleted(string key)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out IdempotencyEntry existing))
            {
                _entries[key] = new IdempotencyEntry(EntryState.Completed, existing.Generation);
            }
            else
            {
                EvictIfFull();

                long generation = ++_nextGeneration;
                _entries[key] = new IdempotencyEntry(EntryState.Completed, generation);
                _fifoOrder.Enqueue((key, generation));
            }
        }
    }

    public void Release(string key)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out IdempotencyEntry entry) && entry.State == EntryState.InProgress)
            {
                _entries.Remove(key);
            }
        }
    }

    private void EvictIfFull()
    {
        while (_entries.Count >= _capacity && _fifoOrder.TryDequeue(out var oldest))
        {
            if (_entries.TryGetValue(oldest.Key, out IdempotencyEntry current) &&
                current.Generation == oldest.Generation)
            {
                _entries.Remove(oldest.Key);
            }
        }

        while (_fifoOrder.Count > _capacity &&
               _fifoOrder.TryPeek(out var head) &&
               (!_entries.TryGetValue(head.Key, out IdempotencyEntry currentHead) ||
                currentHead.Generation != head.Generation))
        {
            _fifoOrder.Dequeue();
        }
    }
}

public sealed class SmtpLicenseDeliveryService : ILicenseDeliveryService
{
    public async Task DeliverAsync(string email, string product, string tier, string licenseKey, CancellationToken cancellationToken = default)
    {
        string? smtpHost = Environment.GetEnvironmentVariable("FORGE_SMTP_HOST");
        if (string.IsNullOrWhiteSpace(smtpHost))
        {
            throw new InvalidOperationException("License delivery provider is not configured (missing FORGE_SMTP_HOST).");
        }

        using var client = new SmtpClient(smtpHost)
        {
            Timeout = 15_000,
            EnableSsl = !string.Equals(Environment.GetEnvironmentVariable("FORGE_SMTP_ENABLE_SSL"), "false", StringComparison.OrdinalIgnoreCase)
        };

        string? portStr = Environment.GetEnvironmentVariable("FORGE_SMTP_PORT");
        if (int.TryParse(portStr, out int port) && port > 0)
        {
            client.Port = port;
        }

        string? user = Environment.GetEnvironmentVariable("FORGE_SMTP_USER");
        string? pass = Environment.GetEnvironmentVariable("FORGE_SMTP_PASSWORD");
        if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(pass))
        {
            client.Credentials = new NetworkCredential(user, pass);
        }

        string safeProduct = product.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
        string safeTier = tier.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
        string from = Environment.GetEnvironmentVariable("FORGE_SMTP_FROM") ?? "licenses@glacier.dev";
        using var msg = new MailMessage(from, email)
        {
            Subject = $"Your {safeProduct} License Key ({safeTier})",
            Body = $"Thank you for your order!\n\nYour license key for {safeProduct} ({safeTier}) is:\n\n{licenseKey}\n\nKeep this key secure."
        };

        await client.SendMailAsync(msg, cancellationToken);
    }
}

public sealed class BackendLicensePayload
{
    public string Product { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Tier { get; set; } = string.Empty;
    public string SubscriptionEnd { get; set; } = string.Empty;
}

[JsonSerializable(typeof(BackendLicensePayload))]
[JsonSerializable(typeof(string))]
internal partial class BackendJsonContext : JsonSerializerContext
{
}

public static class Program
{
    internal const int MaxWebhookBodyBytes = 64 * 1024;
    private static readonly BoundedWebhookIdempotencyStore DefaultIdempotencyStore = new();

    private struct WebhookEventData
    {
        public string? EventName;
        public string? DataId;
        public string? OrderId;
        public string? UserEmail;
        public string? ProductName;
        public string? FirstOrderProductName;
        public string? Tier;
        public string? VariantName;
        public string? FirstOrderVariantName;
        public string? EndsAt;
        public string? RenewsAt;
    }

    public static void Main(string[] args)
    {
        BuildWebApplication(args).Run();
    }

    internal static WebApplication BuildWebApplication(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);

        var portStr = Environment.GetEnvironmentVariable("PORT") ?? "8080";
        int port = int.TryParse(portStr, out int parsedPort) && parsedPort > 0 ? parsedPort : 8080;

        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, BackendJsonContext.Default));

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = MaxWebhookBodyBytes;
            options.ListenAnyIP(port);
        });

        builder.Services.AddSingleton<ILicenseDeliveryService, SmtpLicenseDeliveryService>();
        builder.Services.AddSingleton<IWebhookIdempotencyStore>(DefaultIdempotencyStore);

        var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();

        app.MapMethods("/", new[] { "GET", "HEAD" }, () =>
        {
            var filePath = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "index.html");
            if (File.Exists(filePath))
            {
                return Results.File(filePath, "text/html; charset=utf-8");
            }
            return Results.Text("Glacier API Online");
        });

        MapStaticHtmlRoute(app, "/ecosystem", "ecosystem.html");
        MapStaticHtmlRoute(app, "/architecture", "architecture.html");
        MapStaticHtmlRoute(app, "/training", "training.html");
        MapStaticHtmlRoute(app, "/about", "about.html");

        app.MapMethods("/health", new[] { "GET", "HEAD" }, () => Results.Text("Glacier API Online"));

        app.MapPost("/webhooks/lemonsqueezy", (
            HttpRequest request,
            IConfiguration config,
            ILicenseDeliveryService deliveryService,
            IWebhookIdempotencyStore idempotencyStore,
            CancellationToken ct) =>
            HandleLemonSqueezyWebhookAsync(
                request,
                config,
                deliveryService,
                Environment.GetEnvironmentVariable("ECDSA_PRIVATE_KEY"),
                ct,
                idempotencyStore));

        return app;
    }

    private static void MapStaticHtmlRoute(WebApplication app, string routePattern, string fileName)
    {
        app.MapMethods(routePattern, new[] { "GET", "HEAD" }, () =>
        {
            var filePath = Path.Combine(app.Environment.ContentRootPath, "wwwroot", fileName);
            return File.Exists(filePath)
                ? Results.File(filePath, "text/html; charset=utf-8")
                : Results.NotFound();
        });
    }

    internal static bool IsValidWebhookSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Trim().Length < 16)
        {
            return false;
        }

        string trimmed = secret.Trim();
        if (trimmed.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("SECRET_HERE", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("PLACEHOLDER", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    internal static async Task<IResult> HandleLemonSqueezyWebhookAsync(
        HttpRequest request,
        IConfiguration config,
        ILicenseDeliveryService deliveryService,
        string? privateKeyPem,
        CancellationToken cancellationToken = default,
        IWebhookIdempotencyStore? idempotencyStore = null)
    {
        // 1. Validate WebhookSecret configuration fail-closed (never accept empty or placeholder secrets)
        string? webhookSecret = Environment.GetEnvironmentVariable("FORGE_WEBHOOK_SECRET");
        if (string.IsNullOrWhiteSpace(webhookSecret))
        {
            webhookSecret = config["LemonSqueezy:WebhookSecret"];
        }

        if (!IsValidWebhookSecret(webhookSecret))
        {
            Console.Error.WriteLine("[Webhook] Rejecting request: WebhookSecret is missing, too short, or set to a placeholder.");
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }

        // 2. Enforce strict <= 64 KB body cap before reading/buffering
        if (request.ContentLength > MaxWebhookBodyBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        (byte[]? rawBodyBytes, bool tooLarge) = await ReadBodyCappedAsync(request.Body, MaxWebhookBodyBytes, cancellationToken);
        if (tooLarge || rawBodyBytes is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        // 3. Verify HMAC-SHA256 signature directly over raw UTF-8 body bytes in constant time
        string signatureHeader = request.Headers["X-Signature"].ToString().Trim();
        if (signatureHeader.Length != 64)
        {
            return Results.Unauthorized();
        }

        byte[] providedSigBytes;
        try
        {
            providedSigBytes = Convert.FromHexString(signatureHeader);
        }
        catch (FormatException)
        {
            return Results.Unauthorized();
        }

        byte[] computedSigBytes = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(webhookSecret!),
            rawBodyBytes);

        if (!CryptographicOperations.FixedTimeEquals(computedSigBytes, providedSigBytes))
        {
            return Results.Unauthorized();
        }

        // 4. Parse Webhook Payload via Utf8JsonReader (AOT/zero-reflection)
        WebhookEventData parsed;
        try
        {
            parsed = ParseWebhookPayload(rawBodyBytes);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        string eventName = parsed.EventName ?? string.Empty;

        if (eventName is "order_created" or "subscription_created")
        {
            if (!TryValidateEmail(parsed.UserEmail, out string email))
            {
                return Results.BadRequest();
            }

            string product = !string.IsNullOrWhiteSpace(parsed.ProductName)
                ? parsed.ProductName!.Trim()
                : (!string.IsNullOrWhiteSpace(parsed.FirstOrderProductName) ? parsed.FirstOrderProductName!.Trim() : "Glacier.Forge");

            string tier = ResolveTier(parsed.Tier, parsed.VariantName, parsed.FirstOrderVariantName);
            if (!TryResolveSubscriptionEnd(
                    parsed.EndsAt,
                    parsed.RenewsAt,
                    tier,
                    parsed.VariantName ?? parsed.FirstOrderVariantName,
                    DateTime.UtcNow,
                    out DateTime subscriptionEnd))
            {
                return Results.BadRequest();
            }

            if (string.IsNullOrWhiteSpace(privateKeyPem))
            {
                Console.Error.WriteLine("[Webhook] Missing ECDSA_PRIVATE_KEY environment variable.");
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            IWebhookIdempotencyStore store = idempotencyStore ?? DefaultIdempotencyStore;
            string? idempotencyKey = !string.IsNullOrWhiteSpace(parsed.OrderId)
                ? $"order:{parsed.OrderId.Trim()}"
                : (!string.IsNullOrWhiteSpace(parsed.DataId) ? $"data:{parsed.DataId.Trim()}" : null);

            if (idempotencyKey != null)
            {
                IdempotencyClaimResult claim = store.TryAcquire(idempotencyKey);
                if (claim == IdempotencyClaimResult.AlreadyCompleted)
                {
                    return Results.Ok();
                }
                if (claim == IdempotencyClaimResult.InProgress)
                {
                    return Results.StatusCode(StatusCodes.Status409Conflict);
                }
            }

            try
            {
                string licenseKey = GenerateLicenseKey(product, email, tier, subscriptionEnd, privateKeyPem);

                string maskedKey = licenseKey.Length > 16
                    ? $"{licenseKey[..8]}...{licenseKey[^8..]}"
                    : "[REDACTED]";
                Console.WriteLine($"Generated Key for {email}: {maskedKey}");

                await deliveryService.DeliverAsync(email, product, tier, licenseKey, cancellationToken);

                if (idempotencyKey != null)
                {
                    store.MarkCompleted(idempotencyKey);
                }
            }
            catch (Exception ex)
            {
                if (idempotencyKey != null)
                {
                    store.Release(idempotencyKey);
                }

                Console.Error.WriteLine($"[License Delivery] Failed delivering license to {email}: {ex.Message}");
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }

        return Results.Ok();
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadBodyCappedAsync(
        Stream body,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
        try
        {
            int totalRead = 0;
            while (totalRead <= maxBytes)
            {
                int bytesRead = await body.ReadAsync(
                    rented.AsMemory(totalRead, (maxBytes + 1) - totalRead),
                    cancellationToken);
                if (bytesRead == 0)
                {
                    return (rented.AsSpan(0, totalRead).ToArray(), false);
                }

                totalRead += bytesRead;
            }

            return (null, true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static WebhookEventData ParseWebhookPayload(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow
        });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Webhook payload root must be a JSON object.");
        }

        var result = new WebhookEventData();

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name.");
            }

            if (reader.ValueTextEquals("meta"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadMetaObject(ref reader, ref result);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("data"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadDataObject(ref reader, ref result);
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                reader.Skip();
            }
        }

        if (reader.Read())
        {
            throw new JsonException("Unexpected trailing JSON tokens.");
        }

        return result;
    }

    private static void ReadMetaObject(ref Utf8JsonReader reader, ref WebhookEventData result)
    {
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in meta.");
            }

            if (reader.ValueTextEquals("event_name"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.EventName = ReadScalarAsString(ref reader);
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                reader.Skip();
            }
        }

        throw new JsonException("Unterminated meta object.");
    }

    private static void ReadDataObject(ref Utf8JsonReader reader, ref WebhookEventData result)
    {
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in data.");
            }

            if (reader.ValueTextEquals("id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.DataId = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("attributes"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadAttributesObject(ref reader, ref result);
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                reader.Skip();
            }
        }

        throw new JsonException("Unterminated data object.");
    }

    private static void ReadAttributesObject(ref Utf8JsonReader reader, ref WebhookEventData result)
    {
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in attributes.");
            }

            if (reader.ValueTextEquals("user_email"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.UserEmail = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("product_name"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.ProductName = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("order_id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.OrderId = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("tier"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.Tier = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("variant_name"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.VariantName = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("ends_at"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.EndsAt = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("renews_at"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.RenewsAt = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("first_order_item"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadFirstOrderItemObject(ref reader, ref result);
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                reader.Skip();
            }
        }

        throw new JsonException("Unterminated attributes object.");
    }

    private static void ReadFirstOrderItemObject(ref Utf8JsonReader reader, ref WebhookEventData result)
    {
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in first_order_item.");
            }

            if (reader.ValueTextEquals("variant_name"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.FirstOrderVariantName = ReadScalarAsString(ref reader);
            }
            else if (reader.ValueTextEquals("product_name"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                result.FirstOrderProductName = ReadScalarAsString(ref reader);
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected end of JSON.");
                reader.Skip();
            }
        }

        throw new JsonException("Unterminated first_order_item object.");
    }

    private static string? ReadScalarAsString(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                return Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan);
            case JsonTokenType.True:
                return "true";
            case JsonTokenType.False:
                return "false";
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.StartObject:
            case JsonTokenType.StartArray:
                reader.Skip();
                return null;
            default:
                throw new JsonException($"Unexpected token type {reader.TokenType}.");
        }
    }

    internal static string ResolveTier(string? explicitTier, string? variantName, string? firstOrderVariantName)
    {
        string? candidate = !string.IsNullOrWhiteSpace(explicitTier)
            ? explicitTier.Trim()
            : (!string.IsNullOrWhiteSpace(variantName) ? variantName.Trim() : firstOrderVariantName?.Trim());

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return "Pro";
        }

        if (candidate.Contains("enterprise", StringComparison.OrdinalIgnoreCase))
        {
            return "Enterprise";
        }
        if (candidate.Contains("team", StringComparison.OrdinalIgnoreCase))
        {
            return "Team";
        }
        if (candidate.Contains("lifetime", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("perpetual", StringComparison.OrdinalIgnoreCase))
        {
            return "Lifetime";
        }
        if (candidate.Contains("starter", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("basic", StringComparison.OrdinalIgnoreCase))
        {
            return "Starter";
        }
        if (candidate.Contains("pro", StringComparison.OrdinalIgnoreCase))
        {
            return "Pro";
        }

        return candidate;
    }

    internal static bool TryValidateEmail(string? rawEmail, out string email)
    {
        email = string.Empty;
        if (string.IsNullOrWhiteSpace(rawEmail))
        {
            return false;
        }

        string trimmed = rawEmail.Trim();
        if (trimmed.AsSpan().ContainsAny(" \t\r\n") ||
            !MailAddress.TryCreate(trimmed, out MailAddress? parsed) ||
            !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(parsed.User) ||
            string.IsNullOrEmpty(parsed.Host) ||
            !parsed.Host.Contains('.') ||
            parsed.Host.StartsWith('.') ||
            parsed.Host.EndsWith('.') ||
            parsed.Host.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        email = parsed.Address;
        return true;
    }

    internal static bool TryResolveSubscriptionEnd(
        string? endsAt,
        string? renewsAt,
        string tier,
        string? variantName,
        DateTime utcNow,
        out DateTime subscriptionEnd)
    {
        if (!string.IsNullOrWhiteSpace(endsAt))
        {
            if (TryParseIsoUtc(endsAt, out DateTime parsedEnd))
            {
                subscriptionEnd = parsedEnd;
                return true;
            }

            subscriptionEnd = default;
            return false;
        }

        if (!string.IsNullOrWhiteSpace(renewsAt))
        {
            if (TryParseIsoUtc(renewsAt, out DateTime parsedRenew))
            {
                subscriptionEnd = parsedRenew;
                return true;
            }

            subscriptionEnd = default;
            return false;
        }

        if (string.Equals(tier, "Lifetime", StringComparison.OrdinalIgnoreCase) ||
            (variantName != null && (variantName.Contains("lifetime", StringComparison.OrdinalIgnoreCase) ||
                                     variantName.Contains("perpetual", StringComparison.OrdinalIgnoreCase))))
        {
            subscriptionEnd = utcNow.AddYears(100);
            return true;
        }

        if (variantName != null && variantName.Contains("month", StringComparison.OrdinalIgnoreCase))
        {
            subscriptionEnd = utcNow.AddMonths(1);
            return true;
        }

        subscriptionEnd = utcNow.AddYears(1);
        return true;
    }

    private static bool TryParseIsoUtc(string? value, out DateTime result)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            DateTime.TryParse(
                value.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out result))
        {
            return true;
        }

        result = default;
        return false;
    }

    internal static string GenerateLicenseKey(string product, string email, string tier, DateTime subscriptionEnd, string privateKeyPem)
    {
        var licenseData = new BackendLicensePayload
        {
            Product = product,
            Email = email,
            Tier = tier,
            SubscriptionEnd = subscriptionEnd.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };

        string jsonPayload = JsonSerializer.Serialize(licenseData, BackendJsonContext.Default.BackendLicensePayload);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(jsonPayload);

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);

        byte[] signatureBytes = ecdsa.SignData(
            payloadBytes,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        string base64Payload = Convert.ToBase64String(payloadBytes);
        string base64Signature = Convert.ToBase64String(signatureBytes);

        return $"{base64Payload}.{base64Signature}";
    }
}
