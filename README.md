![Glacier.Forge Banner](assets/banner.jpg)

# Glacier.Forge

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Forge` is a Native AOT CLI tool for validating and bulk-loading JSONL streams into Microsoft SQL Server and PostgreSQL in .NET 10+. Because LLM pipelines and event producers emit irregular JSON with out-of-order keys, unknown fields, and occasional malformed lines, `Glacier.Forge` inspects target table schemas at startup, routes bad lines to a dead-letter file without halting ingestion, and commits valid batches with zero GC heap churn on the validation path.

Under the hood, `SchemaValidator` builds a 256-ary ASCII byte Trie over raw UTF-8 spans (`0 B` allocated per record), `HybridIoDispatcher` pairs `PipeReader` stdin streaming with `RandomAccess` or 1 GB line-aligned memory-mapped windows, and native sinks batch up to `10,000` rows through `SqlBulkCopy` or PostgreSQL `COPY BINARY`.

![Glacier.Forge Overview](assets/overview.jpg)

## Quick Start

Clone and publish the Native AOT CLI binary:

```bash
git clone https://github.com/ian-cowley/Glacier.Forge.git
cd Glacier.Forge
dotnet publish src/Glacier.Forge/Glacier.Forge.csproj -c Release -o ./publish
```

Stream JSONL from stdin into PostgreSQL or bulk-load a file into SQL Server with column aliases and dead-letter capture:

```bash
# Stream JSONL from stdin into PostgreSQL
python stream_records.py | Glacier.Forge --db postgres --table public.events --conn "Host=localhost;Database=app;Username=postgres"

# Bulk-load a local file into SQL Server with column aliases and a DLQ file
Glacier.Forge --db sqlserver --table dbo.users --file users.jsonl --map "user_id:id,full_name:name" --dlq-file rejected.jsonl
```

For local configuration, copy `src/Glacier.Forge/appsettings.template.json` to a git-ignored `appsettings.json` or use `dotnet user-secrets` (`UserSecretsId`: `f34b054f-c873-4b64-9d11-bb0b3f033a4a`).

## Key Capabilities

| Area | What It Handles | Mechanics |
| :--- | :--- | :--- |
| **Dynamic Schema Discovery** | Queries `sys.columns`/`sys.types` (SQL Server) and `information_schema.columns` (PostgreSQL) | Zero static ORM models; builds a case-insensitive 256-ary ASCII byte Trie |
| **Zero-Alloc UTF-8 Validation** | Out-of-order keys, escaped strings, unknown objects/arrays, `json`/`jsonb`, nullability, lengths | Direct `ReadOnlySpan<byte>` parsing (`Utf8Parser`) with `0 B` heap allocation |
| **Hybrid File & Stream I/O** | `stdin` streams, small files (`< 1 MB`), and multi-gigabyte JSONL files | `PipeReader` (`stdin`), `ArrayPool<byte>` + `RandomAccess`, or `<= 1 GB` line-aligned MMF slices |
| **Native Bulk Sinks** | Batches up to `10,000` valid rows per flush | `SqlBulkCopy` (`PooledBatchDataReader`) and `NpgsqlBinaryImporter` (`COPY BINARY`) |
| **Dead-Letter Isolation** | Malformed lines and type mismatches | PII-redacted `stderr` counters plus optional raw output via `--dlq-file` |

## Benchmarks

Measured in `Release` on Windows 11 with `.NET 10.0.15` and an AMD Ryzen AI 9 HX 370 (`BenchmarkDotNet v0.15.8`, `ShortRun`, `1,000` JSONL records per call):

| Benchmark Method | Mean | Error | Gen0 | Allocated | Throughput |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `BenchmarkCustomZeroAllocParser` | `155.3 us` | `44.78 us` | `-` | `0 B` | `6.44 M rec/s` |
| `BenchmarkCustomZeroAllocParserWithMapping` | `225.0 us` | `26.01 us` | `-` | `0 B` | `4.44 M rec/s` |
| `BenchmarkSystemTextJson` (deserialize objects) | `126.6 us` | `1.97 us` | `4.6387` | `40,000 B` | `7.90 M rec/s` |

See [Benchmark Report](docs/benchmarks.md) for machine specifications and reproduction commands.

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — build the CLI, configure a local connection string, and ingest your first JSONL file
- [User Manual](docs/manual.md) — CLI flags, connection loading, SQL type validation rules, DLQ handling, and Backend setup
- [Architecture](docs/architecture.md) — byte-space Trie design, hybrid I/O dispatcher, bulk sinks, and ECDSA key verification
- [Benchmarks](docs/benchmarks.md) and [Changelog](CHANGELOG.md) — BenchmarkDotNet statistics and commit history

## Part of the Glacier Ecosystem

`Glacier.Forge` bridges external JSONL event streams into relational databases alongside Pillar 1 tools in the [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem):

- [Glacier.Sql](https://github.com/ian-cowley/Glacier.Sql) — embedded transactional T-SQL engine over columnar DataFrames
- [Glacier.Polaris](https://github.com/ian-cowley/Glacier.Polaris) — in-process DataFrame engine for transforming CSV, Parquet, and NDJSON
- [Glacier.Scrape](https://github.com/ian-cowley/Glacier.Scrape) — zero-alloc HTML5/CSS extractor emitting JSONL ready for bulk ingestion
- [Glacier.Codec](https://github.com/ian-cowley/Glacier.Codec) — hardware-accelerated cryptographic hashing and compression primitives

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · [MIT License](LICENSE)  
Developed with Antigravity (Google DeepMind) and Claude.

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
