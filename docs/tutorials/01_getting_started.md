# Tutorial 01: Getting Started with Glacier.Forge

This tutorial walks through building `Glacier.Forge`, setting up a safe local connection string, and bulk-loading a JSONL file with dead-letter recovery.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- A running PostgreSQL or Microsoft SQL Server instance with a target table

## Step 1: Build and Run Tests

Clone the repository, verify tests pass, and publish the CLI:

```bash
git clone https://github.com/ian-cowley/Glacier.Forge.git
cd Glacier.Forge
dotnet test Glacier.Forge.slnx -c Release
dotnet publish src/Glacier.Forge/Glacier.Forge.csproj -c Release -o ./publish
```

## Step 2: Configure Connection Credentials Safely

Never commit real database passwords. Store your connection string in `dotnet user-secrets` or pass `--conn` at runtime:

```bash
dotnet user-secrets set "ConnectionStrings:Postgres" \
  "Host=localhost;Database=analytics;Username=app;Password=your_local_password" \
  --project src/Glacier.Forge/Glacier.Forge.csproj
```

## Step 3: Validate and Bulk-Load JSONL

Suppose your database has a `public.events` table (`id INT NOT NULL, event_name VARCHAR(64) NOT NULL, score DOUBLE`). Create a sample `events.jsonl` file containing one valid row and one invalid row:

```json
{"id": 1, "name": "page_view", "score": 0.95}
{"id": "not_an_int", "name": "broken_event", "score": 0.1}
```

Run `Glacier.Forge` with `--map` to alias `"name"` to `event_name` and `--dlq-file` to capture rejected lines:

```bash
./publish/Glacier.Forge \
  --db postgres \
  --table public.events \
  --file events.jsonl \
  --map "name:event_name" \
  --dlq-file rejected.jsonl
```

Valid rows bulk-commit via `COPY BINARY`, while `stderr` prints a PII-redacted diagnostic (`[DLQ] Rejected invalid record #2 (... bytes).`) and `rejected.jsonl` preserves the malformed line for inspection.

## Next Steps

- Read the [User Manual](../manual.md) for all CLI flags, SQL Server vs. PostgreSQL type mapping, and `stdin` streaming.
- Check [Architecture](../architecture.md) for the 256-ary ASCII byte Trie and hybrid I/O dispatcher internals.
- Review [Benchmarks](../benchmarks.md) for zero-allocation validation throughput vs. `System.Text.Json`.
