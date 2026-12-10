![Glacier.Forge Banner](assets/banner.jpg)

# Glacier.Forge

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](https://opensource.org/licenses/MIT)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Compatible-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Tests](https://img.shields.io/badge/tests-57%2F57%20passing-brightgreen.svg)]()
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Forge` is a Native AOT CLI engine for validating and bulk-loading JSONL streams into Microsoft SQL Server and PostgreSQL in .NET 10+. It validates keys, types, nullability, and length bounds directly in raw UTF-8 byte spans before batching records to native bulk copy drivers.

Because LLM pipelines and event producers emit irregular JSON with out-of-order keys, unknown fields, and occasional malformed lines, `Glacier.Forge` inspects target table schemas at startup, routes bad lines to a dead-letter output without halting ingestion, and commits valid batches without GC heap churn on the validation path.

## Install

Build from source or publish a Native AOT binary:

```bash
git clone https://github.com/ian-cowley/Glacier.Forge.git
cd Glacier.Forge
dotnet publish src/Glacier.Forge/Glacier.Forge.csproj -c Release -o ./publish
```

`Glacier.Forge` is MIT-licensed open-source software; no license key is required for normal operation.

## Quick Start

Ingest JSONL from standard input or a local file into PostgreSQL or SQL Server:

```bash
# Stream JSONL from stdin into PostgreSQL
python stream_records.py | Glacier.Forge --db postgres --table public.events --conn "Host=localhost;Database=app;Username=postgres"

# Bulk-load a local file into SQL Server with column aliases and a DLQ file
Glacier.Forge --db sqlserver --table dbo.users --file users.jsonl --map "user_id:id,full_name:name" --dlq-file rejected.jsonl
```

For local development configuration, copy `src/Glacier.Forge/appsettings.template.json` to a git-ignored `appsettings.json` or use `dotnet user-secrets` (`UserSecretsId`: `f34b054f-c873-4b64-9d11-bb0b3f033a4a`).

## What You Can Do

- **Dynamic Database Catalog Discovery**: Queries `sys.columns` / `sys.types` (SQL Server) and `information_schema.columns` (PostgreSQL) at startup so no static ORM models or schema files are needed.
- **Zero-Allocation UTF-8 Schema Validation (`SchemaValidator`)**: Matches JSON property names case-insensitively with a 256-ary ASCII byte Trie, handles escaped strings without steady-state allocations, skips unknown objects/arrays, and validates integers, `Guid`s, booleans, dates, floats, decimals, `varchar`/`text` lengths, and raw `json`/`jsonb`.
- **Hybrid File & Stream I/O (`HybridIoDispatcher`)**: Reads `stdin` via `System.IO.Pipelines.PipeReader`, reads files under `1 MB` with `ArrayPool<byte>` + `RandomAccess`, and memory-maps files `>= 1 MB` in line-aligned `1 GB` windows.
- **Native Bulk Sinks**: Commits batches of up to `10,000` rows through `SqlBulkCopy` (`SqlServerSink` + `PooledBatchDataReader`) and PostgreSQL `COPY BINARY` (`PostgresSink` + `NpgsqlBinaryImporter`), holding PostgreSQL connections open only during flushes.
- **Dead-Letter Isolation**: Emits PII-redacted `[DLQ] Rejected invalid record #N (M bytes).` diagnostics to `stderr` and optionally writes raw rejected lines to `--dlq-file`.
- **Companion Licensing API (`src/Backend`)**: Includes a minimal ASP.NET Core webhook service with HMAC-SHA256 signature verification, bounded idempotency tracking, ECDSA P-256 license signing, and SMTP delivery.

## Platform & Compatibility

- **Runtime**: .NET 10.0 (`net10.0`) on Windows, Linux, and macOS (x64 and ARM64).
- **Databases**: Microsoft SQL Server (via `Microsoft.Data.SqlClient`) and PostgreSQL (via `Npgsql`).
- **Native AOT & Trimming**: Uses `PublishAot=true`, source-generated JSON contexts (`LicenseJsonContext`, `BackendJsonContext`), and partial trim mode for ADO.NET driver compatibility.

## Benchmarks

Measured in Release on Windows 11 with .NET 10.0.15 and an AMD Ryzen AI 9 HX 370 (`BenchmarkDotNet v0.15.8`, `ShortRun`, `1,000` JSONL records per call). See [Benchmark Report](docs/benchmarks.md) for machine specs and reproduction commands.

| Benchmark Method | Mean | Error | Gen0 | Allocated | Throughput |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `BenchmarkCustomZeroAllocParser` | `155.3 us` | `44.78 us` | `-` | `0 B` | `6.44 M rec/s` |
| `BenchmarkCustomZeroAllocParserWithMapping` | `225.0 us` | `26.01 us` | `-` | `0 B` | `4.44 M rec/s` |
| `BenchmarkSystemTextJson` (deserialize objects) | `126.6 us` | `1.97 us` | `4.6387` | `40,000 B` | `7.90 M rec/s` |

## Documentation

- [User Manual](docs/manual.md) — CLI flags, connection loading, type validation rules, DLQ handling, and Backend setup
- [Architecture](docs/architecture.md) — Byte-space Trie design, hybrid I/O dispatcher, bulk sinks, and ECDSA verification
- [Benchmarks](docs/benchmarks.md) — Full BenchmarkDotNet statistics and CLI reproduction instructions
- [Changelog](CHANGELOG.md) — Commit and milestone history

## License & Credits

Licensed under the [MIT License](https://opensource.org/licenses/MIT). Copyright (c) 2026 Ian Cowley.

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
