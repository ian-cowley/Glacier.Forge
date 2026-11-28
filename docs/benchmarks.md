# Glacier.Forge Benchmarks

All measurements below were collected in Release configuration on this machine using BenchmarkDotNet (`src/Benchmarks`).

## Test Environment

| Component | Specification |
| :--- | :--- |
| CPU | AMD Ryzen AI 9 HX 370 (12C/24T Zen 5, AVX-512) |
| Discrete GPU | NVIDIA GeForce RTX 4060 Laptop GPU (8 GB GDDR6, `sm_89`) |
| Integrated GPU | AMD Radeon 890M Graphics (16 CUs, RDNA 3.5 `gfx1150`) |
| Memory | 31 GB |
| Operating System | Windows 11 (`10.0.26300.9974`) |
| .NET Runtime | .NET 10.0.15 (`.NET SDK 11.0.100`, Release x64, X64 RyuJIT x86-64-v4) |

## Reproducing Locally

Run the full BenchmarkDotNet suite (short job):

```bash
dotnet run --project src/Benchmarks/Benchmarks.csproj -c Release -- --job short --filter *
```

For full default BenchmarkDotNet iteration counts:

```bash
dotnet run --project src/Benchmarks/Benchmarks.csproj -c Release
```

## Executed Release Results (`IngestionBenchmarks`, `1,000` JSONL records per op)

`BenchmarkDotNet v0.15.8`, `Job=ShortRun` (`IterationCount=3`, `LaunchCount=1`, `WarmupCount=3`):

| Method | Mean | Error | StdDev | Gen0 | Allocated | Throughput (`1,000 / Mean`) |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| `BenchmarkCustomZeroAllocParser` | `155.3 us` | `44.78 us` | `2.45 us` | `-` | `0 B` | `6.44 M rec/s` |
| `BenchmarkCustomZeroAllocParserWithMapping` | `225.0 us` | `26.01 us` | `1.43 us` | `-` | `0 B` | `4.44 M rec/s` |
| `BenchmarkSystemTextJson` | `126.6 us` | `1.97 us` | `0.11 us` | `4.6387` | `40,000 B` | `7.90 M rec/s` |

### Observations

- Both `Glacier.Forge` validation loops (`BenchmarkCustomZeroAllocParser` and `BenchmarkCustomZeroAllocParserWithMapping`) completed with `0 B` managed heap allocations and zero Gen0/Gen1/Gen2 collections across all 1,000-record batches.
- Reflection-less `System.Text.Json` deserialization ran faster on isolated 1,000-record bursts (`126.6 us` vs. `155.3 us`) while allocating `40,000 B` per 1,000 records (`40 B/record` of object/string churn triggering Gen0 collections under sustained streaming).

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
