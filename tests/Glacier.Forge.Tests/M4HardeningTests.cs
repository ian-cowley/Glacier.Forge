using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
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
public class M4HardeningTests
{
    private sealed class CountingFlushSink : IRelationalSink
    {
        private int _pending;
        public int CommittedCount { get; private set; }
        public int FlushCallCount { get; private set; }
        public int FlushedRecordCount { get; private set; }

        public Task InitializeAsync(string connectionString, string targetTable, ColumnSchema[] schema) => Task.CompletedTask;
        public void StartRecord() { }
        public void WriteField(int colIndex, ReadOnlySpan<byte> value, ReadOnlySpan<byte> line, FieldValueKind kind = FieldValueKind.Auto) { }

        public void EndRecord(bool commit, ReadOnlySpan<byte> line)
        {
            if (commit)
            {
                CommittedCount++;
                _pending++;
            }
        }

        public Task FlushBatchAsync()
        {
            if (_pending > 0)
            {
                FlushCallCount++;
                FlushedRecordCount += _pending;
                _pending = 0;
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TrackingChunkedStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkLimit;
        private int _position;

        public long TotalBytesRead { get; private set; }

        public TrackingChunkedStream(byte[] data, int chunkLimit = 8192)
        {
            _data = data;
            _chunkLimit = chunkLimit;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = _data.Length - _position;
            if (remaining <= 0) return 0;
            int toCopy = Math.Min(Math.Min(count, _chunkLimit), remaining);
            Buffer.BlockCopy(_data, _position, buffer, offset, toCopy);
            _position += toCopy;
            TotalBytesRead += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int remaining = _data.Length - _position;
            if (remaining <= 0) return ValueTask.FromResult(0);
            int toCopy = Math.Min(Math.Min(buffer.Length, _chunkLimit), remaining);
            _data.AsSpan(_position, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            TotalBytesRead += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CapturingDeliveryService : ILicenseDeliveryService
    {
        public bool ShouldFail { get; set; }
        public int DeliveryCount { get; private set; }
        public string? LastEmail { get; private set; }
        public string? LastTier { get; private set; }
        public string? LastLicenseKey { get; private set; }

        public Task DeliverAsync(string email, string product, string tier, string licenseKey, CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                throw new InvalidOperationException("Simulated SMTP outage.");
            }
            DeliveryCount++;
            LastEmail = email;
            LastTier = tier;
            LastLicenseKey = licenseKey;
            return Task.CompletedTask;
        }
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

    private static DefaultHttpContext CreateSignedWebhookContext(
        byte[] bodyBytes,
        string signingSecret,
        bool setContentLength,
        bool useChunkedTrackingStream,
        out TrackingChunkedStream? trackingStream)
    {
        var ctx = new DefaultHttpContext();
        if (useChunkedTrackingStream)
        {
            trackingStream = new TrackingChunkedStream(bodyBytes);
            ctx.Request.Body = trackingStream;
        }
        else
        {
            trackingStream = null;
            ctx.Request.Body = new MemoryStream(bodyBytes);
        }

        if (setContentLength)
        {
            ctx.Request.ContentLength = bodyBytes.Length;
        }

        byte[] hmac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), bodyBytes);
        ctx.Request.Headers["X-Signature"] = Convert.ToHexString(hmac).ToLowerInvariant();
        return ctx;
    }

    [Fact]
    public async Task HybridIoDispatcher_MemoryMapped_ExactLength_SyncAndAsync_NoPagePaddingOverread()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"forge_mmf_{Guid.NewGuid():N}.jsonl");
        try
        {
            const int exactLength = 1_080_003; // > 1 MB and not a multiple of 4096
            byte[] payload = new byte[exactLength];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)('A' + (i % 26));
            }
            payload[^1] = (byte)'\n';
            await File.WriteAllBytesAsync(tempFile, payload);

            int syncLength = 0;
            byte syncLastByte = 0;
            HybridIoDispatcher.ProcessFile(tempFile, exactLength, data =>
            {
                syncLength = data.Length;
                syncLastByte = data[^1];
            });

            Assert.Equal(exactLength, syncLength);
            Assert.Equal((byte)'\n', syncLastByte);

            int asyncLength = 0;
            byte asyncLastByte = 0;
            await HybridIoDispatcher.ProcessFileAsync(tempFile, exactLength, data =>
            {
                asyncLength += data.Length;
                if (!data.IsEmpty)
                {
                    asyncLastByte = data.Span[^1];
                }
                return Task.CompletedTask;
            });

            Assert.Equal(exactLength, asyncLength);
            Assert.Equal((byte)'\n', asyncLastByte);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void Program_ProcessRecord_SchemaLargerThan1024_UsesArrayPoolWithoutStackOverflow()
    {
        const int columnCount = 1500;
        var schema = new ColumnSchema[columnCount];
        schema[0] = new ColumnSchema { Index = 0, ColumnName = "id", DataType = "integer", IsNullable = false };
        for (int i = 1; i < columnCount; i++)
        {
            schema[i] = new ColumnSchema { Index = i, ColumnName = $"col_{i}", DataType = "varchar", IsNullable = true };
        }

        var validator = new SchemaValidator();
        validator.LoadSchema(schema);

        var sink = new CountingFlushSink();
        byte[] validLine = "{\"id\":99,\"col_1499\":\"tail_ok\"}"u8.ToArray();
        Assert.True(Program.ProcessRecord(validLine, sink, validator, schema));
        Assert.Equal(1, sink.CommittedCount);

        byte[] invalidLine = "{\"col_1499\":\"missing_id\"}"u8.ToArray();
        Assert.False(Program.ProcessRecord(invalidLine, sink, validator, schema));
        Assert.Equal(1, sink.CommittedCount);
    }

    [Fact]
    public async Task PostgresSink_LazyConnectionAndAlignedTypes_And_SchemaValidator()
    {
        var schema = new[]
        {
            new ColumnSchema { Index = 0, ColumnName = "id", DataType = "integer", IsNullable = false },
            new ColumnSchema { Index = 1, ColumnName = "sm", DataType = "smallint", IsNullable = false },
            new ColumnSchema { Index = 2, ColumnName = "ty", DataType = "tinyint", IsNullable = false },
            new ColumnSchema { Index = 3, ColumnName = "uid", DataType = "uniqueidentifier", IsNullable = false },
            new ColumnSchema { Index = 4, ColumnName = "gid", DataType = "guid", IsNullable = false },
            new ColumnSchema { Index = 5, ColumnName = "f32", DataType = "real", IsNullable = false },
            new ColumnSchema { Index = 6, ColumnName = "f32_alt", DataType = "float4", IsNullable = false },
            new ColumnSchema { Index = 7, ColumnName = "f64", DataType = "float8", IsNullable = false },
            new ColumnSchema { Index = 8, ColumnName = "flag", DataType = "bit", IsNullable = false },
            new ColumnSchema { Index = 9, ColumnName = "dt", DataType = "date", IsNullable = false }
        };

        var validator = new SchemaValidator();
        validator.LoadSchema(schema);

        var sink = new PostgresSink();
        await sink.InitializeAsync("Host=localhost;Database=test", "public.typed_rows", schema);
        Assert.False(sink.HasActiveConnection);

        byte[] validLine = Encoding.UTF8.GetBytes(
            "{\"id\":7,\"sm\":-12,\"ty\":250,\"uid\":\"11111111-1111-1111-1111-111111111111\",\"gid\":\"22222222-2222-2222-2222-222222222222\",\"f32\":1.5,\"f32_alt\":2.25,\"f64\":3.75,\"flag\":true,\"dt\":\"2026-11-28\"}");

        Assert.True(Program.ProcessRecord(validLine, sink, validator, schema));
        Assert.Equal(1, sink.BufferedRecordCount);
        Assert.Equal(7, sink.GetBufferedInt32(0, 0));
        Assert.Equal((short)-12, sink.GetBufferedInt16(1, 0));
        Assert.Equal((short)250, sink.GetBufferedInt16(2, 0));
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), sink.GetBufferedGuid(3, 0));
        Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), sink.GetBufferedGuid(4, 0));
        Assert.Equal(1.5f, sink.GetBufferedSingle(5, 0));
        Assert.Equal(2.25f, sink.GetBufferedSingle(6, 0));
        Assert.Equal(3.75d, sink.GetBufferedDouble(7, 0));
        Assert.True(sink.GetBufferedBoolean(8, 0));
        Assert.Equal(new DateTime(2026, 11, 28), sink.GetBufferedDateTime(9, 0).Date);

        // Invalid tinyint (>255) and invalid real rejected by SchemaValidator
        byte[] badTinyInt = Encoding.UTF8.GetBytes(
            "{\"id\":7,\"sm\":-12,\"ty\":256,\"uid\":\"11111111-1111-1111-1111-111111111111\",\"gid\":\"22222222-2222-2222-2222-222222222222\",\"f32\":1.5,\"f32_alt\":2.25,\"f64\":3.75,\"flag\":true,\"dt\":\"2026-11-28\"}");
        Assert.False(Program.ProcessRecord(badTinyInt, sink, validator, schema));

        byte[] badReal = Encoding.UTF8.GetBytes(
            "{\"id\":7,\"sm\":-12,\"ty\":10,\"uid\":\"11111111-1111-1111-1111-111111111111\",\"gid\":\"22222222-2222-2222-2222-222222222222\",\"f32\":\"not_float\",\"f32_alt\":2.25,\"f64\":3.75,\"flag\":true,\"dt\":\"2026-11-28\"}");
        Assert.False(Program.ProcessRecord(badReal, sink, validator, schema));

        Assert.Equal(NpgsqlDbType.Uuid, PostgresSink.MapToNpgsqlDbType("uniqueidentifier"));
        Assert.Equal(NpgsqlDbType.Uuid, PostgresSink.MapToNpgsqlDbType("guid"));
        Assert.Equal(NpgsqlDbType.Real, PostgresSink.MapToNpgsqlDbType("real"));
        Assert.Equal(NpgsqlDbType.Real, PostgresSink.MapToNpgsqlDbType("float4"));
        Assert.Equal(NpgsqlDbType.Smallint, PostgresSink.MapToNpgsqlDbType("tinyint"));
        Assert.Equal(NpgsqlDbType.Double, PostgresSink.MapToNpgsqlDbType("float8"));

        // DisposeAsync with 0 pending records on a fresh sink must NOT attempt TCP connection
        var idleSink = new PostgresSink();
        await idleSink.InitializeAsync("Host=localhost;Database=test", "public.typed_rows", schema);
        await idleSink.DisposeAsync();
        Assert.False(idleSink.HasActiveConnection);
    }

    [Fact]
    public void SqlServerSink_PooledBatchDataReader_GetFieldType_Matches_GetValue_AcrossAllTypes()
    {
        var schema = new[]
        {
            new ColumnSchema { Index = 0, ColumnName = "c_int", DataType = "int", IsNullable = false },
            new ColumnSchema { Index = 1, ColumnName = "c_small", DataType = "smallint", IsNullable = false },
            new ColumnSchema { Index = 2, ColumnName = "c_tiny", DataType = "tinyint", IsNullable = false },
            new ColumnSchema { Index = 3, ColumnName = "c_big", DataType = "bigint", IsNullable = false },
            new ColumnSchema { Index = 4, ColumnName = "c_uid", DataType = "uniqueidentifier", IsNullable = false },
            new ColumnSchema { Index = 5, ColumnName = "c_guid", DataType = "guid", IsNullable = false },
            new ColumnSchema { Index = 6, ColumnName = "c_uuid", DataType = "uuid", IsNullable = false },
            new ColumnSchema { Index = 7, ColumnName = "c_bit", DataType = "bit", IsNullable = false },
            new ColumnSchema { Index = 8, ColumnName = "c_date", DataType = "date", IsNullable = false },
            new ColumnSchema { Index = 9, ColumnName = "c_tz", DataType = "timestamptz", IsNullable = false },
            new ColumnSchema { Index = 10, ColumnName = "c_real", DataType = "real", IsNullable = false },
            new ColumnSchema { Index = 11, ColumnName = "c_f4", DataType = "float4", IsNullable = false },
            new ColumnSchema { Index = 12, ColumnName = "c_f8", DataType = "float8", IsNullable = false },
            new ColumnSchema { Index = 13, ColumnName = "c_dec", DataType = "decimal", IsNullable = false },
            new ColumnSchema { Index = 14, ColumnName = "c_str", DataType = "nvarchar", IsNullable = false }
        };

        var validator = new SchemaValidator();
        validator.LoadSchema(schema);

        var sink = new SqlServerSink();
        sink.InitializeBuffersForTesting(schema);

        byte[] line = Encoding.UTF8.GetBytes(
            "{\"c_int\":1,\"c_small\":2,\"c_tiny\":254,\"c_big\":9999999999,\"c_uid\":\"11111111-1111-1111-1111-111111111111\",\"c_guid\":\"22222222-2222-2222-2222-222222222222\",\"c_uuid\":\"33333333-3333-3333-3333-333333333333\",\"c_bit\":true,\"c_date\":\"2026-11-28\",\"c_tz\":\"2026-11-28T04:00:00Z\",\"c_real\":1.25,\"c_f4\":2.5,\"c_f8\":3.5,\"c_dec\":12.34,\"c_str\":\"glacier\"}");

        Assert.True(Program.ProcessRecord(line, sink, validator, schema));

        var reader = sink.DataReader;
        reader.Reset(sink.BufferedRecordCount);
        Assert.True(reader.Read());

        for (int i = 0; i < schema.Length; i++)
        {
            Type declaredType = reader.GetFieldType(i);
            object value = reader.GetValue(i);
            Assert.Equal(declaredType, value.GetType());
        }

        Assert.Equal((byte)254, reader.GetByte(2));
        Assert.Equal(1.25f, reader.GetFloat(10));
        Assert.Equal(2.5f, reader.GetFloat(11));
        Assert.Equal(typeof(System.Data.SqlTypes.SqlChars), reader.GetFieldType(14));
        Assert.Equal("glacier", reader.GetString(14));
    }

    [Fact]
    public void LicenseManager_GetAssemblyBuildDate_ReturnsValidUtcCompileTimeDate()
    {
        DateTime? prevOverride = LicenseManager.OverrideBuildDate;
        string prevPublicKey = LicenseManager.PublicKeyPem;

        try
        {
            LicenseManager.OverrideBuildDate = null;
            DateTime buildDate = LicenseManager.GetAssemblyBuildDate();

            Assert.NotEqual(DateTime.MaxValue, buildDate);
            Assert.Equal(DateTimeKind.Utc, buildDate.Kind);
            Assert.InRange(buildDate.Year, 2024, 2100);

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            LicenseManager.PublicKeyPem = ecdsa.ExportSubjectPublicKeyInfoPem();

            string validKey = Glacier.Forge.Backend.Program.GenerateLicenseKey(
                "Glacier.Forge",
                "audit@example.com",
                "Enterprise",
                buildDate.AddDays(30),
                ecdsa.ExportECPrivateKeyPem());
            Assert.True(LicenseManager.ValidateLicense(validKey));

            string expiredKey = Glacier.Forge.Backend.Program.GenerateLicenseKey(
                "Glacier.Forge",
                "audit@example.com",
                "Enterprise",
                buildDate.AddDays(-1),
                ecdsa.ExportECPrivateKeyPem());
            Assert.False(LicenseManager.ValidateLicense(expiredKey));
        }
        finally
        {
            LicenseManager.OverrideBuildDate = prevOverride;
            LicenseManager.PublicKeyPem = prevPublicKey;
        }
    }

    [Fact]
    public async Task Program_IngestFileWithDlqAsync_FlushesMultipleBatchesAndWritesDlqFile()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"forge_batch_{Guid.NewGuid():N}.jsonl");
        string dlqPath = Path.Combine(Path.GetTempPath(), $"forge_dlq_{Guid.NewGuid():N}.jsonl");
        try
        {
            const int validCount = 10_050;
            using (var sw = new StreamWriter(inputPath, false, new UTF8Encoding(false)))
            {
                for (int i = 0; i < validCount; i++)
                {
                    await sw.WriteLineAsync($"{{\"id\":{i},\"name\":\"row_{i}\"}}");
                }
                await sw.WriteLineAsync("{\"id\":\"not_int\",\"name\":\"bad1\"}");
                await sw.WriteLineAsync("{malformed_json");
                await sw.WriteLineAsync("{\"name\":\"missing_id\"}");
            }

            var schema = new[]
            {
                new ColumnSchema { Index = 0, ColumnName = "id", DataType = "integer", IsNullable = false },
                new ColumnSchema { Index = 1, ColumnName = "name", DataType = "varchar", IsNullable = true }
            };
            var validator = new SchemaValidator();
            validator.LoadSchema(schema);

            var sink = new CountingFlushSink();
            await using (var dlqStream = new FileStream(dlqPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                await Program.IngestFileWithDlqAsync(inputPath, sink, validator, schema, dlqStream);
            }

            Assert.Equal(validCount, sink.CommittedCount);
            Assert.Equal(validCount, sink.FlushedRecordCount);
            Assert.Equal(2, sink.FlushCallCount);

            string[] dlqLines = await File.ReadAllLinesAsync(dlqPath);
            Assert.Equal(3, dlqLines.Length);
            Assert.Equal("{\"id\":\"not_int\",\"name\":\"bad1\"}", dlqLines[0]);
            Assert.Equal("{malformed_json", dlqLines[1]);
            Assert.Equal("{\"name\":\"missing_id\"}", dlqLines[2]);

            // Also verify streaming stdin ingestion writes DLQ
            var pipe = new Pipe();
            byte[] streamBytes = Encoding.UTF8.GetBytes("{\"id\":1,\"name\":\"ok\"}\n{\"id\":\"bad\",\"name\":\"nope\"}\n");
            await pipe.Writer.WriteAsync(streamBytes);
            await pipe.Writer.CompleteAsync();

            var streamSink = new CountingFlushSink();
            using var streamDlq = new MemoryStream();
            await Program.IngestStreamAsync(pipe.Reader, streamSink, validator, schema, streamDlq);
            Assert.Equal(1, streamSink.CommittedCount);
            Assert.Equal("{\"id\":\"bad\",\"name\":\"nope\"}\n", Encoding.UTF8.GetString(streamDlq.ToArray()));
        }
        finally
        {
            if (File.Exists(inputPath)) File.Delete(inputPath);
            if (File.Exists(dlqPath)) File.Delete(dlqPath);
        }
    }

    [Fact]
    public async Task Backend_Enforces64KbBodyCap_ExactBoundary_And_ChunkedEarlyAbort()
    {
        const string secret = "whsec_live_9876543210abcdef9876543210";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LemonSqueezy:WebhookSecret"] = secret })
            .Build();

        string? prevEnvSecret = Environment.GetEnvironmentVariable("FORGE_WEBHOOK_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", null);
            var delivery = new CapturingDeliveryService();
            var store = new BoundedWebhookIdempotencyStore();

            // 1. Exact 65,536 bytes -> 200 OK
            const string prefix = "{\"meta\":{\"event_name\":\"ping\"},\"pad\":\"";
            const string suffix = "\"}";
            int padLen = Glacier.Forge.Backend.Program.MaxWebhookBodyBytes - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
            byte[] exactBytes = Encoding.UTF8.GetBytes(prefix + new string('a', padLen) + suffix);
            Assert.Equal(Glacier.Forge.Backend.Program.MaxWebhookBodyBytes, exactBytes.Length);

            var exactCtx = CreateSignedWebhookContext(exactBytes, secret, setContentLength: true, useChunkedTrackingStream: false, out _);
            int exactStatus = await ExecuteResultStatusCodeAsync(
                await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(exactCtx.Request, config, delivery, null, CancellationToken.None, store));
            Assert.Equal(StatusCodes.Status200OK, exactStatus);

            // 2. 65,537 bytes with Content-Length -> 413 PayloadTooLarge
            byte[] overByOne = Encoding.UTF8.GetBytes(prefix + new string('a', padLen + 1) + suffix);
            Assert.Equal(Glacier.Forge.Backend.Program.MaxWebhookBodyBytes + 1, overByOne.Length);

            var overCtx = CreateSignedWebhookContext(overByOne, secret, setContentLength: true, useChunkedTrackingStream: false, out _);
            int overStatus = await ExecuteResultStatusCodeAsync(
                await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(overCtx.Request, config, delivery, null, CancellationToken.None, store));
            Assert.Equal(StatusCodes.Status413PayloadTooLarge, overStatus);

            // 3. Chunked stream (ContentLength == null) with 512 KB -> 413 PayloadTooLarge and stops reading early
            byte[] hugeBytes = Encoding.UTF8.GetBytes(prefix + new string('a', 512 * 1024) + suffix);
            var chunkedCtx = CreateSignedWebhookContext(hugeBytes, secret, setContentLength: false, useChunkedTrackingStream: true, out var trackingStream);
            int chunkedStatus = await ExecuteResultStatusCodeAsync(
                await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(chunkedCtx.Request, config, delivery, null, CancellationToken.None, store));
            Assert.Equal(StatusCodes.Status413PayloadTooLarge, chunkedStatus);
            Assert.NotNull(trackingStream);
            Assert.True(trackingStream!.TotalBytesRead <= Glacier.Forge.Backend.Program.MaxWebhookBodyBytes + 8192,
                $"Expected early stream abort near 64 KB, read {trackingStream.TotalBytesRead} bytes.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", prevEnvSecret);
        }
    }

    [Fact]
    public async Task Backend_OrderIdIdempotency_DynamicTier_And_EmailValidation()
    {
        const string secret = "whsec_live_9876543210abcdef9876543210";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LemonSqueezy:WebhookSecret"] = secret })
            .Build();

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string privatePem = ecdsa.ExportECPrivateKeyPem();
        string publicPem = ecdsa.ExportSubjectPublicKeyInfoPem();

        string? prevEnvSecret = Environment.GetEnvironmentVariable("FORGE_WEBHOOK_SECRET");
        string prevPublicKey = LicenseManager.PublicKeyPem;
        DateTime? prevBuildDate = LicenseManager.OverrideBuildDate;

        try
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", null);
            LicenseManager.PublicKeyPem = publicPem;
            LicenseManager.OverrideBuildDate = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);

            var delivery = new CapturingDeliveryService();
            var store = new BoundedWebhookIdempotencyStore();

            // 1. Failed delivery (503) releases order_id lock so retry succeeds (200) and duplicate replay is suppressed
            string orderJson = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"id\":\"evt_1\",\"attributes\":{\"order_id\":9001,\"user_email\":\"ent@example.com\",\"product_name\":\"Glacier.Forge\",\"variant_name\":\"Enterprise Annual\",\"ends_at\":\"2031-06-15T12:00:00Z\"}}}";
            byte[] orderBytes = Encoding.UTF8.GetBytes(orderJson);

            delivery.ShouldFail = true;
            var failCtx = CreateSignedWebhookContext(orderBytes, secret, true, false, out _);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(failCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal(0, delivery.DeliveryCount);

            delivery.ShouldFail = false;
            var retryCtx = CreateSignedWebhookContext(orderBytes, secret, true, false, out _);
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(retryCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal(1, delivery.DeliveryCount);
            Assert.Equal("Enterprise", delivery.LastTier);

            // Verify generated license payload reflects dynamic tier and ends_at
            string payloadJson = Encoding.UTF8.GetString(Convert.FromBase64String(delivery.LastLicenseKey!.Split('.')[0]));
            var decoded = JsonSerializer.Deserialize(payloadJson, LicenseJsonContext.Default.LicensePayload);
            Assert.NotNull(decoded);
            Assert.Equal("Enterprise", decoded!.Tier);
            Assert.Equal(new DateTime(2031, 6, 15, 12, 0, 0, DateTimeKind.Utc), decoded.SubscriptionEnd.ToUniversalTime());
            Assert.True(LicenseManager.ValidateLicense(delivery.LastLicenseKey!));

            // Replay same order_id -> 200 OK without calling DeliverAsync again
            var replayCtx = CreateSignedWebhookContext(orderBytes, secret, true, false, out _);
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(replayCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal(1, delivery.DeliveryCount);

            // 2. Dynamic tier variants (Team via first_order_item, Lifetime, Starter)
            string teamJson = "{\"meta\":{\"event_name\":\"subscription_created\"},\"data\":{\"attributes\":{\"order_id\":9002,\"user_email\":\"team@example.com\",\"first_order_item\":{\"variant_name\":\"Team Seat\"},\"renews_at\":\"2028-01-01T00:00:00Z\"}}}";
            var teamCtx = CreateSignedWebhookContext(Encoding.UTF8.GetBytes(teamJson), secret, true, false, out _);
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(teamCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal("Team", delivery.LastTier);

            string lifetimeJson = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"attributes\":{\"order_id\":9003,\"user_email\":\"life@example.com\",\"variant_name\":\"Lifetime Perpetual\"}}}";
            var lifeCtx = CreateSignedWebhookContext(Encoding.UTF8.GetBytes(lifetimeJson), secret, true, false, out _);
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(lifeCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal("Lifetime", delivery.LastTier);

            // 3. Malformed email -> 400 BadRequest
            string badEmailJson = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"attributes\":{\"order_id\":9004,\"user_email\":\"not-an-email\"}}}";
            var badEmailCtx = CreateSignedWebhookContext(Encoding.UTF8.GetBytes(badEmailJson), secret, true, false, out _);
            Assert.Equal(StatusCodes.Status400BadRequest,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(badEmailCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));

            // 4. Non-object JSON root -> 400 BadRequest
            var arrayCtx = CreateSignedWebhookContext("[]"u8.ToArray(), secret, true, false, out _);
            Assert.Equal(StatusCodes.Status400BadRequest,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(arrayCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", prevEnvSecret);
            LicenseManager.PublicKeyPem = prevPublicKey;
            LicenseManager.OverrideBuildDate = prevBuildDate;
        }
    }

    [Fact]
    public void Program_ProcessRecord_RejectsTrailingGarbageAndConcatenatedObjects()
    {
        var schema = new[]
        {
            new ColumnSchema { Index = 0, ColumnName = "id", DataType = "integer", IsNullable = false }
        };
        var validator = new SchemaValidator();
        validator.LoadSchema(schema);
        var sink = new CountingFlushSink();

        Assert.False(Program.ProcessRecord("{\"id\":1} trailing_garbage"u8, sink, validator, schema));
        Assert.False(Program.ProcessRecord("{\"id\":1} {\"id\":2}"u8, sink, validator, schema));
        Assert.False(Program.ProcessRecord("{\"id\":1"u8, sink, validator, schema));
        Assert.Equal(0, sink.CommittedCount);

        Assert.True(Program.ProcessRecord("{\"id\":1}   \t "u8, sink, validator, schema));
        Assert.Equal(1, sink.CommittedCount);
    }

    [Fact]
    public async Task Backend_RejectsMalformedDates_And_WhitespaceOrDisplayEmails_With400()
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
            var delivery = new CapturingDeliveryService();
            var store = new BoundedWebhookIdempotencyStore();

            string badEndsAt = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"attributes\":{\"order_id\":91001,\"user_email\":\"ok@example.com\",\"variant_name\":\"Pro\",\"ends_at\":\"not-a-valid-date\"}}}";
            var badEndsCtx = CreateSignedWebhookContext(Encoding.UTF8.GetBytes(badEndsAt), secret, true, false, out _);
            Assert.Equal(StatusCodes.Status400BadRequest,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(badEndsCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));

            string badRenewsAt = "{\"meta\":{\"event_name\":\"subscription_created\"},\"data\":{\"attributes\":{\"order_id\":91002,\"user_email\":\"ok@example.com\",\"variant_name\":\"Pro\",\"ends_at\":null,\"renews_at\":\"invalid-renew\"}}}";
            var badRenewsCtx = CreateSignedWebhookContext(Encoding.UTF8.GetBytes(badRenewsAt), secret, true, false, out _);
            Assert.Equal(StatusCodes.Status400BadRequest,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(badRenewsCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));

            foreach (string badEmail in new[] { "a b@c.com", "Display <ok@example.com>", "<ok@example.com>", "user@invalid" })
            {
                string payload = $"{{\"meta\":{{\"event_name\":\"order_created\"}},\"data\":{{\"attributes\":{{\"order_id\":91003,\"user_email\":{JsonSerializer.Serialize(badEmail)}}}}}}}";
                var emailCtx = CreateSignedWebhookContext(Encoding.UTF8.GetBytes(payload), secret, true, false, out _);
                Assert.Equal(StatusCodes.Status400BadRequest,
                    await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(emailCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            }

            Assert.Equal(0, delivery.DeliveryCount);

            // Null/empty ends_at still falls back cleanly to +1 year
            string nullEndsAt = "{\"meta\":{\"event_name\":\"order_created\"},\"data\":{\"attributes\":{\"order_id\":91004,\"user_email\":\"ok@example.com\",\"variant_name\":\"Pro\",\"ends_at\":null}}}";
            var okCtx = CreateSignedWebhookContext(Encoding.UTF8.GetBytes(nullEndsAt), secret, true, false, out _);
            Assert.Equal(StatusCodes.Status200OK,
                await ExecuteResultStatusCodeAsync(await Glacier.Forge.Backend.Program.HandleLemonSqueezyWebhookAsync(okCtx.Request, config, delivery, privatePem, CancellationToken.None, store)));
            Assert.Equal(1, delivery.DeliveryCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_WEBHOOK_SECRET", prevEnvSecret);
        }
    }

    [Fact]
    public void BoundedWebhookIdempotencyStore_ReleaseDoesNotEvictRetriedKeyPrematurely()
    {
        var store = new BoundedWebhookIdempotencyStore(capacity: 3);

        Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("k1"));
        store.Release("k1");

        Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("k2"));
        store.MarkCompleted("k2");

        Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("k3"));
        store.MarkCompleted("k3");

        Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("k1"));
        store.MarkCompleted("k1");

        Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("k4"));
        store.MarkCompleted("k4");

        // k1 was newest and must remain Completed; oldest active key k2 must have been evicted
        Assert.Equal(IdempotencyClaimResult.AlreadyCompleted, store.TryAcquire("k1"));
        Assert.Equal(IdempotencyClaimResult.Acquired, store.TryAcquire("k2"));
    }

    [Fact]
    public async Task PostgresSink_NormalizesDateTimeKind_ForTimestampTzAndTimestamp()
    {
        var schema = new[]
        {
            new ColumnSchema { Index = 0, ColumnName = "tz_offset", DataType = "timestamptz", IsNullable = false },
            new ColumnSchema { Index = 1, ColumnName = "tz_utc", DataType = "timestamp with time zone", IsNullable = false },
            new ColumnSchema { Index = 2, ColumnName = "tz_unspec", DataType = "timestamptz", IsNullable = false },
            new ColumnSchema { Index = 3, ColumnName = "ts_utc", DataType = "timestamp", IsNullable = false },
            new ColumnSchema { Index = 4, ColumnName = "ts_offset", DataType = "timestamp without time zone", IsNullable = false },
            new ColumnSchema { Index = 5, ColumnName = "dt_only", DataType = "date", IsNullable = false }
        };

        var validator = new SchemaValidator();
        validator.LoadSchema(schema);

        var sink = new PostgresSink();
        await sink.InitializeAsync("Host=localhost;Database=test", "public.ts_kinds", schema);

        byte[] line = Encoding.UTF8.GetBytes(
            "{\"tz_offset\":\"2026-11-28T05:00:00+02:00\",\"tz_utc\":\"2026-11-28T05:00:00Z\",\"tz_unspec\":\"2026-11-28T05:00:00\",\"ts_utc\":\"2026-11-28T05:00:00Z\",\"ts_offset\":\"2026-11-28T05:00:00+02:00\",\"dt_only\":\"2026-11-28\"}");

        Assert.True(Program.ProcessRecord(line, sink, validator, schema));

        DateTime tzOffset = sink.GetBufferedDateTime(0, 0);
        DateTime tzUtc = sink.GetBufferedDateTime(1, 0);
        DateTime tzUnspec = sink.GetBufferedDateTime(2, 0);
        DateTime tsUtc = sink.GetBufferedDateTime(3, 0);
        DateTime tsOffset = sink.GetBufferedDateTime(4, 0);
        DateTime dtOnly = sink.GetBufferedDateTime(5, 0);

        Assert.Equal(DateTimeKind.Utc, tzOffset.Kind);
        Assert.Equal(new DateTime(2026, 11, 28, 3, 0, 0, DateTimeKind.Utc), tzOffset);
        Assert.Equal(DateTimeKind.Utc, tzUtc.Kind);
        Assert.Equal(new DateTime(2026, 11, 28, 5, 0, 0, DateTimeKind.Utc), tzUtc);
        Assert.Equal(DateTimeKind.Utc, tzUnspec.Kind);

        Assert.Equal(DateTimeKind.Unspecified, tsUtc.Kind);
        Assert.Equal(DateTimeKind.Unspecified, tsOffset.Kind);
        Assert.Equal(new DateTime(2026, 11, 28, 3, 0, 0, DateTimeKind.Unspecified), tsOffset);
        Assert.Equal(DateTimeKind.Unspecified, dtOnly.Kind);
        Assert.Equal(new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Unspecified), dtOnly);
    }

    [Theory]
    [InlineData("int", "\"12abc\"", false)]
    [InlineData("smallint", "\"12abc\"", false)]
    [InlineData("tinyint", "\"12abc\"", false)]
    [InlineData("bigint", "\"12abc\"", false)]
    [InlineData("real", "\"12.5abc\"", false)]
    [InlineData("float8", "\"12.5abc\"", false)]
    [InlineData("decimal", "\"12.5abc\"", false)]
    [InlineData("int", "\"12\"", true)]
    [InlineData("tinyint", "\"250\"", true)]
    [InlineData("decimal", "\"12.5\"", true)]
    public void SchemaValidator_StringEncodedNumbers_RequireFullSpanMatch(string dataType, string jsonValue, bool expected)
    {
        var col = new ColumnSchema { Index = 0, ColumnName = "val", DataType = dataType, IsNullable = false };
        byte[] jsonBytes = Encoding.UTF8.GetBytes($"{{\"val\":{jsonValue}}}");
        var reader = new Utf8JsonReader(jsonBytes);

        Assert.True(reader.Read());
        Assert.True(reader.Read());
        Assert.True(reader.Read());

        Assert.Equal(expected, SchemaValidator.IsValidFormat(col, ref reader));
    }
}
