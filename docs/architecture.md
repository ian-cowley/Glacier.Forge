# Glacier.Forge Architecture

`Glacier.Forge` validates and loads streaming JSONL payloads directly in raw UTF-8 byte space without ORM abstractions or managed string/object deserialization on the validation path.

## Pipeline Overview

```
  stdin (PipeReader) / --file (HybridIoDispatcher: ArrayPool < 1MB | MMF >= 1MB, 1GB line slices)
         │
         ▼ ReadOnlySpan<byte> line
  Utf8JsonReader + stackalloc/ArrayPool presentFlags & unescapeScratch
         │
         ▼ O(L) lookup (256-ary ASCII case-insensitive Trie)
  SchemaValidator.TryMatchColumn & IsValidFormat (Utf8Parser.TryParse / reader.TrySkip)
         │
         ├──► Invalid? ──► sink.EndRecord(false) + redacted stderr [DLQ] + optional --dlq-file
         │
         └──► Valid?   ──► IRelationalSink.WriteField(...) ──► Flush every 10,000 records
                                  │
                    ┌─────────────┴─────────────┐
                    ▼                           ▼
          SqlServerSink                 PostgresSink
   (PooledBatchDataReader ->         (Column arrays -> Npgsql
          SqlBulkCopy)                  COPY BINARY importer)
```

## 1. Ingestion & Hybrid I/O (`Program.cs` & `HybridIoDispatcher`)

- **`stdin` Path**: `PipeReader.Create(Console.OpenStandardInput())` reads `ReadOnlySequence<byte>` segments and slices lines at `\n` (`TryReadLine`). Single lines `<= 2048` bytes copy into `stackalloc byte[2048]`; longer lines rent cleanly from `ArrayPool<byte>.Shared`.
- **File Path (`HybridIoDispatcher.ProcessFileAsync`)**:
  - **Files `< 1 MB`**: Uses `RandomAccess.ReadAsync` (`FileOptions.SequentialScan | FileOptions.Asynchronous`) into an `ArrayPool<byte>` buffer.
  - **Files `>= 1 MB`**: Opens a read-only `MemoryMappedFile` and exposes a `MemoryMappedViewAccessor` through `UnmanagedMemoryManager : MemoryManager<byte>`. Files larger than `2 GB` (`int.MaxValue`) are stepped in `<= 1 GB` windows, scanning backward from the tentative window end to `\n` so every `ReadOnlySpan<byte>` chunk ends on a record boundary.

## 2. UTF-8 Validation & Trie Matching (`SchemaValidator`)

- **256-Ary Byte Trie**: `LoadSchema` inserts every database column name (and any `--map` alias) into a `TrieNode` tree indexed by uppercase ASCII byte value (`ToUpperAscii`: clears bit 5 on `a..z`). Lookup (`TryMatchColumn`) requires `O(L)` direct array reads with zero heap allocations.
- **Zero-Allocation Escape Handling (`ProcessRecord`)**: Escaped property names and string values use `stackalloc byte[1024]` (`unescapeScratch`) via `reader.CopyString(...)`, falling back to `ArrayPool<byte>.Shared` only when a single unescaped string exceeds `1024` bytes.
- **Type & Structure Checks (`IsValidFormat`)**: Primitives validate directly against UTF-8 spans with `Utf8Parser.TryParse`. Unknown fields are bypassed without allocations using `reader.TrySkip()` on nested objects and arrays; columns typed as `json`/`jsonb` validate balanced JSON structure via `reader.TrySkip()` and forward the exact UTF-8 byte slice (`FieldValueKind.RawJson`).

## 3. Relational Bulk Sinks (`IRelationalSink`)

Both sinks separate token semantics (`FieldValueKind`: `Null`, `BooleanTrue`, `BooleanFalse`, `ScalarOrString`, `RawJson`) so literal strings like `"true"`, `"false"`, `"null"`, or `""` are preserved verbatim instead of coerced to `NULL` or booleans.

- **`SqlServerSink` (`Microsoft.Data.SqlClient`)**: Stages batches of up to `10,000` rows in pre-allocated typed column buffers and a reusable `SqlChars` slice-backed `PooledBatchDataReader : DbDataReader`, committing via `SqlBulkCopy`.
- **`PostgresSink` (`Npgsql`)**: Stages batches of up to `10,000` rows locally in memory (`Array[] _columnBuffers`, `bool[][] _nullIndicators`, contiguous UTF-8 `_stringBuffer`) and opens `NpgsqlConnection` + `BeginBinaryImportAsync` (`COPY ... FROM STDIN (FORMAT BINARY)`) strictly during `FlushBatchAsync()`. Keeping database connections closed while waiting on slow `stdin` producers prevents idle connection exhaustion.

## 4. Cryptographic Audit & Webhook Backend (`LicenseManager` & `src/Backend`)

- **ECDSA P-256 Verification (`LicenseManager`)**: Uses IEEE P1363 raw `(R || S)` SHA-256 verification and AOT source-generated `LicenseJsonContext`, enforcing product identity and compile-time perpetual fallback (`BuildMetadata.UtcTimestamp <= SubscriptionEnd`).
- **Hardened Webhook API (`src/Backend/Program.cs`)**: Fails closed if `FORGE_WEBHOOK_SECRET` / `LemonSqueezy:WebhookSecret` is missing, `< 16` chars, or set to a placeholder; caps reads at `64 KB`; verifies HMAC-SHA256 headers with `CryptographicOperations.FixedTimeEquals`; parses payloads via `Utf8JsonReader`; deduplicates retries via `BoundedWebhookIdempotencyStore` (10,000 FIFO capacity); signs keys with `ECDSA_PRIVATE_KEY`; and dispatches via SMTP.

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
