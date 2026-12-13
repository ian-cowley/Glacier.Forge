# Glacier.Forge User Manual

This manual covers all features of the `Glacier.Forge` ingestion CLI (`src/Glacier.Forge`) and the companion webhook and licensing service (`src/Backend`).

## Table of Contents

1. [CLI Syntax, Arguments, and Exit Codes](#1-cli-syntax-arguments-and-exit-codes)
2. [Connection Configuration and Secrets](#2-connection-configuration-and-secrets)
3. [Dynamic Catalog Discovery and Type Validation](#3-dynamic-catalog-discovery-and-type-validation)
4. [Key Mapping (`--map`), Streaming (`stdin`), and Hybrid File I/O](#4-key-mapping---map-streaming-stdin-and-hybrid-file-io)
5. [Validation Failures and Dead-Letter Recovery](#5-validation-failures-and-dead-letter-recovery)
6. [Optional Enterprise Audit Keys (`--key`)](#6-optional-enterprise-audit-keys---key)
7. [Companion Licensing Backend (`src/Backend`)](#7-companion-licensing-backend-srcbackend)
8. [Troubleshooting](#8-troubleshooting)

---

## 1. CLI Syntax, Arguments, and Exit Codes

```bash
Glacier.Forge --db <sqlserver|postgres> --table <schema.table_name> [options]
```

| Flag | Shorthands | Required | Description |
| :--- | :--- | :--- | :--- |
| `--db <value>` | `-db` | Yes | Target database engine: `sqlserver`, `postgres`, or `pg`. |
| `--table <name>` | `-t` | Yes | Target table name (e.g., `dbo.events` for SQL Server, `public.events` or `schema.table` for PostgreSQL). |
| `--conn <string>` | `-c`, `--connection` | No | ADO.NET connection string. Falls back to `appsettings.json` and `dotnet user-secrets`. |
| `--file <path>` | `-f` | No | Input JSONL file path. If omitted, reads continuously from standard input (`stdin`). |
| `--dlq-file <path>` | — | No | File path where raw rejected JSONL lines are written verbatim (parent directory is created automatically). |
| `--map <pairs>` | `-m` | No | Comma-separated `jsonKey:dbColumnName` aliases (e.g., `"user_id:id,full_name:name"`). |
| `--key <token>` | `-k` | No | Optional ECDSA P-256 enterprise audit key (`PayloadBase64.SignatureBase64`). |
| `--help` | `-h`, `-?` | No | Displays CLI usage summary and returns exit code `0`. |

Exit codes:
- `0`: Completed ingestion or `--help`.
- `1`: Invalid arguments, missing connection string, empty/non-existent table catalog, missing input file, unhandled database error, or invalid `--key`.

---

## 2. Connection Configuration and Secrets

If `--conn` is omitted, `Glacier.Forge` resolves `ConnectionStrings:SqlServer` or `ConnectionStrings:Postgres` in this order:

1. `appsettings.json` in `AppContext.BaseDirectory` (`ConnectionStrings.SqlServer` / `ConnectionStrings.Postgres`).
2. `dotnet user-secrets` for `UserSecretsId = f34b054f-c873-4b64-9d11-bb0b3f033a4a` if `appsettings.json` is absent, empty, or still starts with `YOUR_`.

Never commit real credentials. Copy `src/Glacier.Forge/appsettings.template.json` locally (make sure `appsettings*.json` is git-ignored) or set user secrets:

```bash
dotnet user-secrets set "ConnectionStrings:Postgres" "Host=localhost;Database=analytics;Username=app;Password=..." --project src/Glacier.Forge/Glacier.Forge.csproj
```

---

## 3. Dynamic Catalog Discovery and Type Validation

At startup, `Glacier.Forge` queries the database catalog and builds a 256-ary ASCII case-insensitive Trie (`SchemaValidator`):

- **SQL Server (`sys.columns` + `sys.types`)**: Normalizes `nvarchar`/`nchar` max length from UTF-16 bytes (`max_length / 2`) to character counts.
- **PostgreSQL (`information_schema.columns`)**: Splits optional `schema.table` prefix (defaulting to `public`) and reads `column_name`, `data_type`, `is_nullable`, and `character_maximum_length`.

| Relational Column Type | Accepted JSON Token | Validation & Coercion |
| :--- | :--- | :--- |
| `int`, `integer`, `int4` | `Number` | `Utf8Parser.TryParse(span, out int)` |
| `smallint`, `int2` | `Number` | `Utf8Parser.TryParse(span, out short)` |
| `bigint`, `int8` | `Number` | `Utf8Parser.TryParse(span, out long)` |
| `uuid`, `uniqueidentifier`, `guid` | `String` | `Utf8Parser.TryParse(span, out Guid)` |
| `varchar`, `nvarchar`, `char`, `nchar`, `character`, `bpchar`, `text` | `String` | Unescapes JSON strings (`reader.CopyString`) and checks character/UTF-16 bounds against `MaxLength`; rejects nested objects/arrays |
| `datetime`, `datetime2`, `timestamp` | `String` | `Utf8Parser.TryParse(span, out DateTime)` / ISO 8601 parsing |
| `boolean`, `bool`, `bit` | `True`, `False`, `Number` (`1`/`0`) | Mapped to explicit boolean token kind |
| `float`, `double precision` | `Number` | `Utf8Parser.TryParse(span, out double)` |
| `decimal`, `numeric` | `Number` | `Utf8Parser.TryParse(span, out decimal)` |
| `json`, `jsonb` | Any valid JSON value | Skips/validates balanced objects or arrays via `reader.TrySkip()` and stores raw UTF-8 JSON |

Other rules enforced per record (`ProcessRecord`):
- JSON fields may appear in any order.
- Unknown properties are skipped (`reader.TrySkip()` for objects/arrays).
- `null` JSON tokens are accepted only when `IsNullable == true`.
- Omitted non-nullable columns mark the record invalid.
- Trailing tokens or truncated JSON lines are rejected.

---

## 4. Key Mapping (`--map`), Streaming (`stdin`), and Hybrid File I/O

### Mapping JSON Keys to Columns

Pass comma-separated `jsonKey:dbColumnName` pairs when input JSON property names differ from table column names:

```bash
Glacier.Forge --db postgres --table public.audit_log \
  --map "user_ident:id,user_display_name:username,is_authorized:active" \
  --file events.jsonl
```

### Standard Input (`stdin`) vs. `--file`

- **Without `--file`**: Reads from `Console.OpenStandardInput()` via `PipeReader`, flushing batches to the sink every `10,000` valid records and again at EOF.
- **With `--file`**: Uses `HybridIoDispatcher.ProcessFileAsync`:
  - Files `< 1 MB`: Rented `ArrayPool<byte>` buffer + asynchronous `RandomAccess.ReadAsync`.
  - Files `>= 1 MB`: `MemoryMappedFile` view accessors wrapped in `UnmanagedMemoryManager`, split into line-aligned `<= 1 GB` slices on `\n` boundaries so multi-gigabyte files never breach `Span<byte>`'s `2 GB` limit or slice JSON lines in half.

---

## 5. Validation Failures and Dead-Letter Recovery

Malformed JSON, type validation errors, length overflows, or missing non-nullable fields reject only the invalid line (`sink.EndRecord(false, lineBytes)`) without aborting the batch or process:

- `stderr` receives a PII-redacted diagnostic message containing only record index and byte length:
  `[DLQ] Rejected invalid record #14 (128 bytes).`
- If `--dlq-file <path>` is specified, the raw rejected JSONL line bytes are also written (one line per failure) to that file and flushed at EOF. Never enable `--dlq-file` in unencrypted/untrusted log storage if inputs contain regulated secrets or PII.

---

## 6. Optional Enterprise Audit Keys (`--key`)

`Glacier.Forge` runs free under the MIT License without a key. If your organization supplies an audit key via `--key`, the `GLACIER_LICENSE` environment variable, or a local `license.lic` file, `LicenseManager.ValidateLicense` verifies:

1. Format `PayloadBase64.SignatureBase64`.
2. ECDSA P-256 SHA-256 signature (`DSASignatureFormat.IeeeP1363FixedFieldConcatenation`) against the embedded public key.
3. Product equals `"Glacier.Forge"`.
4. Compile-time build UTC timestamp (`BuildMetadata.UtcTimestamp` / `AssemblyInformationalVersionAttribute`) is less than or equal to `SubscriptionEnd`.

---

## 7. Companion Licensing Backend (`src/Backend`)

`src/Backend` is an ASP.NET Core minimal API (`.NET 10`) that issues signed `Glacier.Forge` keys from Lemon Squeezy order webhooks (`PORT` defaults to `8080`):

- `GET` / `HEAD /` and `/health`: Health check (`Glacier API Online` or `wwwroot/index.html`).
- `POST /webhooks/lemonsqueezy`:
  - Validates `FORGE_WEBHOOK_SECRET` (or `LemonSqueezy:WebhookSecret`, minimum 16 non-placeholder chars, fail-closed `500` otherwise).
  - Enforces `<= 64 KB` request body limit (`413` above cap).
  - Verifies constant-time HMAC-SHA256 `X-Signature` header (`401` on mismatch).
  - Parses webhook JSON via zero-reflection `Utf8JsonReader` for `order_created` and `subscription_created`.
  - Enforces bounded idempotency (`BoundedWebhookIdempotencyStore`, capacity `10,000`, `200` on replay, `409` if in-progress).
  - Signs keys with `ECDSA_PRIVATE_KEY` (PEM) and sends them via `SmtpLicenseDeliveryService` (`FORGE_SMTP_HOST`, `FORGE_SMTP_PORT`, `FORGE_SMTP_USER`, `FORGE_SMTP_PASSWORD`, `FORGE_SMTP_FROM`, `FORGE_SMTP_ENABLE_SSL`).

---

## 8. Troubleshooting

| Message | Cause | Fix |
| :--- | :--- | :--- |
| `Error: Missing required database arguments.` | Omitted `--db` or `--table` | Supply both `--db` and `--table` |
| `Error: Connection string not provided...` | No `--conn`, `appsettings.json`, or `user-secrets` entry | Pass `--conn` or configure user secrets |
| `Error: No columns found for table '...'` | Missing table, wrong schema prefix, or insufficient permissions | Include schema prefix (`dbo.table` or `public.table`) and check DB permissions |
| High rejected record count | Mismatched JSON property names or missing `NOT NULL` fields | Check `--map` aliases or capture raw lines locally with `--dlq-file` |

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
