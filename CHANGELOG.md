# Changelog

All notable milestones and changes to `Glacier.Forge` are documented here from git history.

## 2026-11-28 — Documentation, Hygiene & Adversarial Hardening

- Standardized `README.md`, `docs/manual.md`, `docs/architecture.md`, and `docs/benchmarks.md` with executed Release BenchmarkDotNet telemetry (`5f33081`, `444e684`).
- Replaced bare `catch` blocks in `Program.cs` with filtered exception tracing (`c704c32`).
- Aligned standalone `Directory.Build.props` `Company` fallback condition (`70d1a35`), fixed `NU1507` multi-source CPM CI restore (`89d9eab`), and applied adversarial review hardening with `M4HardeningTests` (`3650588`).

## 2026-11-27 — Bulk Sink Hardening

- Hardened `PostgresSink` and `SqlServerSink` from adversarial audit findings and added `TrackAForgeAdversarialTests` (`eccc572`).

## 2026-11-14 — Web & Webhook Verification

- Added AngleSharp DOM inventory tests, Playwright E2E UI tests (`847e3ab`), and webhook secret/signature and modal DOM tests (`3c60a60`).

## 2026-11-01 — Security & DLQ Hardening

- Hardened backend webhook HMAC authentication, zero-allocation JSON string unescaping, PII-redacted `[DLQ]` diagnostics, and sanitized `appsettings.template.json` configuration (`5a3254b`).

## 2026-10-21 — 2026-10-24 — 2 GB+ I/O, MIT Transition & Portal

- Upgraded zero-allocation literal handling, dynamic buffer growth, 2 GB+ memory-mapped file chunking (`HybridIoDispatcher`), Cloud Run `Dockerfile`, and MIT open-source transition (`962dbb3`, `bda7144`).
- Enhanced `.gitignore` credential/key exclusions (`e697865`) and updated the Obsidian Ice portal UI and catalog (`530bc39`, `2927402`).

## 2026-07-15 — Dynamic Schema Discovery & Zero-Alloc Validation

- Implemented startup database schema discovery (`sys.columns` / `information_schema.columns`) and zero-allocation UTF-8 `SchemaValidator` byte Trie with unit tests and BenchmarkDotNet suites (`84cb0f3`, `dec001e`).
