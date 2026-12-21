/* ==========================================================================
   GLACIER SOFTWARE — AUTHORITATIVE 46-REPOSITORY PUBLIC CATALOG
   Matches Glacier.Ecosystem/CATALOG.md (public, active, non-archived only)
   ========================================================================== */

window.GLACIER_PILLARS = [
    {
        slug: "data",
        name: "DataFrames, SQL, Storage & Search",
        shortName: "Data & SQL",
        color: "#22d3ee",
        image: "assets/pillar_01_data.jpg",
        description: "Columnar DataFrames, embedded T-SQL, Arrow/Parquet IPC codecs, ACID storage kernels, PDF extraction, and SIMD HTML5/text search."
    },
    {
        slug: "science",
        name: "Scientific Computing, Classical ML & Vision",
        shortName: "SciPy, ML & CV",
        color: "#34d399",
        image: "assets/pillar_02_science.jpg",
        description: "Zero-allocation FFTs, differential equations, statistical tests, GBDTs, classical computer vision, and INT8 ONNX execution."
    },
    {
        slug: "gpu",
        name: "Deep Learning, Bare-Metal GPU & Compute",
        shortName: "Tensors & GPU",
        color: "#fbbf24",
        image: "assets/pillar_03_gpu.jpg",
        description: "Reverse-mode autograd, native CUDA/D3D12/Vulkan/HIP/Metal 4 (Apple11) dispatch, SSA bytecode assembly, quantization, LoRA tuning, and LLM/MoE runtimes."
    },
    {
        slug: "agents",
        name: "LLM Serving, Agents, GraphRAG & Memory",
        shortName: "LLMs & Agents",
        color: "#c084fc",
        image: "assets/pillar_04_agents.jpg",
        description: "PagedAttention OpenAI/KServe serving, HNSW vectors, CSR graphs, episodic agent memory, conformal routing, and sandboxed MCP agents."
    },
    {
        slug: "ui",
        name: "Visualization, Media, Desktop, Mobile & IDEs",
        shortName: "UI, Media & IDEs",
        color: "#38bdf8",
        image: "assets/pillar_05_ui.jpg",
        description: "GPU-accelerated plotting, 2D vector graphics and PDF export, generative media, retained desktop/mobile UI frameworks, and Roslyn notebooks."
    },
    {
        slug: "security",
        name: "Security, Cryptography & Remote Operations",
        shortName: "Security & Remote",
        color: "#2dd4bf",
        image: "assets/pillar_06_security.jpg",
        description: "Hardware-accelerated BLAKE3/ML-KEM/Zstd codecs, read-only post-quantum TLS/SSH audits, and zero-allocation peer-to-peer LAN remote desktop."
    }
];

window.GLACIER_REPOSITORIES = [
    // Pillar 1: DataFrames, SQL, Storage & Search (10)
    {
        name: "Glacier.Polaris",
        pillar: "data",
        tier: "Tier 0",
        repo: "https://github.com/ian-cowley/Glacier.Polaris",
        description: "Strongly-typed, SIMD-accelerated columnar DataFrame and lazy query engine inspired by Polars (v1.2.11)."
    },
    {
        name: "Glacier.Sql",
        pillar: "data",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Sql",
        description: "Embedded transactional T-SQL query engine over Glacier.Polaris with CRC32 WAL and MCP host."
    },
    {
        name: "Glacier.Formats",
        pillar: "data",
        tier: "Tier 0",
        repo: "https://github.com/ian-cowley/Glacier.Formats",
        description: "Zero-dependency Apache Arrow IPC and vectorized Parquet v1/v2 columnar codecs with ARM64 NEON (AdvSimd.Arm64) paths (v2.1.0)."
    },
    {
        name: "Glacier.Storage",
        pillar: "data",
        tier: "Tier 0",
        repo: "https://github.com/ian-cowley/Glacier.Storage",
        description: "Managed embedded storage kernel (e_sqlite3-free) with Clock-Pro buffer pool, ALP floats, ACID WAL, and ARM64 NEON FastLanes unpackers (v1.3.0)."
    },
    {
        name: "Glacier.Chrono",
        pillar: "data",
        tier: "Tier 0",
        repo: "https://github.com/ian-cowley/Glacier.Chrono",
        description: "Lock-free in-process time-series engine using Gorilla XOR compression and zone-map pruning."
    },
    {
        name: "Glacier.Forge",
        pillar: "data",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Forge",
        description: "Native AOT JSONL validator and bulk loader for SQL Server and PostgreSQL with web cockpit."
    },
    {
        name: "Glacier.Grep",
        pillar: "data",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Grep",
        description: "SIMD-accelerated UTF-8 file search CLI and Native AOT MCP server honoring .gitignore rules."
    },
    {
        name: "Glacier.DocTree",
        pillar: "data",
        tier: "Tier 0",
        repo: "https://github.com/ian-cowley/Glacier.DocTree",
        description: "Hierarchical Markdown AST parser and structural chunker preserving headings, lists, and code blocks."
    },
    {
        name: "Glacier.Scrape",
        pillar: "data",
        tier: "Tier 1 / 4",
        repo: "https://github.com/ian-cowley/Glacier.Scrape",
        description: "Zero-alloc Span HTML5 tokenizer, SoA DOM, CSS selector engine, polite crawler, CLI, and Scrape Inspector UI."
    },
    {
        name: "Glacier.Pdf",
        pillar: "data",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Pdf",
        description: "Pure C# PDF/HTML text reader, corrupt-/ToUnicode visual glyph recovery, stealth-text sanitization, and glacier-pdf CLI."
    },

    // Pillar 2: Scientific Computing, Classical ML & Computer Vision (5)
    {
        name: "Glacier.Sci",
        pillar: "science",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.Sci",
        description: "Zero-alloc SIMD (incl. ARM64 NEON CsrMatrix.Multiply) scientific computing: FFT, filters, distributions, hypothesis tests, optimization, ODEs, splines, and sparse solvers (v1.1.0)."
    },
    {
        name: "Glacier.ML",
        pillar: "science",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.ML",
        description: "SIMD and multi-GPU (CUDA, ROCm/HIP, Apple Metal 4 Apple11) classical ML (histogram GBDT, Random Forest, K-Means, PCA, L-BFGS) over Glacier.Polaris columns (v2.1.0)."
    },
    {
        name: "Glacier.Vision",
        pillar: "science",
        tier: "Tier 2 / 4",
        repo: "https://github.com/ian-cowley/Glacier.Vision",
        description: "Zero-alloc SIMD and multi-GPU (CUDA, HIP, Vulkan, D3D12, Apple Metal 4 Apple11) classical and neural CV plus Vision Studio UI (v2.1.0)."
    },
    {
        name: "Glacier.Onnx",
        pillar: "science",
        tier: "Tier 0",
        repo: "https://github.com/ian-cowley/Glacier.Onnx",
        description: "Pure C# parser, converter, and SIMD/multi-GPU (CUDA, HIP, Vulkan, DirectML, Apple Metal 4 Apple11) execution engine for ONNX, TFLite, TensorFlow, and Keras models (v2.1.0)."
    },
    {
        name: "Glacier.Data",
        pillar: "science",
        tier: "Tier 3",
        repo: "https://github.com/ian-cowley/Glacier.Data",
        description: "Native AOT data pipeline, Keras-style training loop, distributed gradient bucketer, and telemetry bridge."
    },

    // Pillar 3: Deep Learning, Bare-Metal GPU & Distributed Compute (8)
    {
        name: "Glacier.Tensor",
        pillar: "gpu",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.Tensor",
        description: "N-dimensional strided tensor, reverse-mode autograd, FlashAttention, AMP, and CUDA/HIP/Vulkan/D3D12/Metal 4 (Apple11) execution (v2.1.0)."
    },
    {
        name: "Glacier.Gpu",
        pillar: "gpu",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Gpu",
        description: "Heterogeneous bare-metal GPU execution engine spanning CUDA, D3D12, Vulkan, HIP, and Apple Silicon M6 Metal 4 (Apple11) UMA (v2.1.0)."
    },
    {
        name: "Glacier.Compute",
        pillar: "gpu",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Compute",
        description: "Pure C# SSA graph compiler, shader bytecode assembler (PTX, SPIR-V, DXIL), VRAM arena, and Ring AllReduce."
    },
    {
        name: "Glacier.Quant",
        pillar: "gpu",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.Quant",
        description: "SIMD (AVX-512/AVX2 and ARM64 NEON) and GPU quantization (Q4_K_M, Q8_0, FP8, 1-bit, HTQ2/HTQ3, NariQ), AWQ/GPTQ/imatrix, and GGUF/Safetensors writers (v1.7.0)."
    },
    {
        name: "Glacier.Tune",
        pillar: "gpu",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.Tune",
        description: "Pure C# LoRA/QLoRA fine-tuning (CUDA, ROCm/HIP, Apple Metal 4 Apple11), Direct Preference Optimization (DPO), and GGUF adapter merging (v1.10.0)."
    },
    {
        name: "Glacier.Cluster",
        pillar: "gpu",
        tier: "Tier 3",
        repo: "https://github.com/ian-cowley/Glacier.Cluster",
        description: "Distributed DAG scheduler, zero-copy Arrow IPC shuffle bus, Ring AllReduce collectives, and ARM64 NEON quantization kernels (v1.5.0)."
    },
    {
        name: "Glacier.Engine",
        pillar: "gpu",
        tier: "Tier 3",
        repo: "https://github.com/ian-cowley/Glacier.Engine",
        description: "Bare-metal C++20 + Vulkan 1.4 RADV + Zen 5 AVX-512 MoE engine tuned for AMD Strix Point APUs (formerly Glacier.Strix)."
    },
    {
        name: "Glacier.Inference",
        pillar: "gpu",
        tier: "Tier 3",
        repo: "https://github.com/ian-cowley/Glacier.Inference",
        description: "Pure C# LLM and MoE inference runtime with GGUF mmap, speculative decoding, PagedAttention, and CUDA/HIP/Vulkan/Metal 4 (Apple11) backends (v1.16.0)."
    },

    // Pillar 4: LLM Serving, Agents, GraphRAG & Memory (10)
    {
        name: "Glacier.Serve",
        pillar: "agents",
        tier: "Tier 3",
        repo: "https://github.com/ian-cowley/Glacier.Serve",
        description: "Native AOT SIMD HTTP server with continuous LLM batching, OpenAI-compatible, and KServe v2 endpoints (v1.12.0)."
    },
    {
        name: "Glacier.Cli",
        pillar: "agents",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Cli",
        description: "Unified glacier CLI for local GGUF inference, LoRA tuning, GraphRAG, PagedAttention serving, and audits."
    },
    {
        name: "Glacier.Agent",
        pillar: "agents",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Agent",
        description: "Autonomous agent runtime with OS sandbox (Windows Job Objects, Linux clone3, macOS Seatbelt SBPL), SIMD radix-trie tokenizer, HNSW index, and MCP transport (v1.12.0)."
    },
    {
        name: "Glacier.Rag",
        pillar: "agents",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.Rag",
        description: "In-process GraphRAG unifying dense vector retrieval, CSR entity graph traversal, and LLM sessions."
    },
    {
        name: "Glacier.Vector",
        pillar: "agents",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Vector",
        description: "Embedded AVX-512/AVX2 and multi-GPU (CUDA, HIP, Vulkan, Apple Metal 4 Apple11) vector similarity engine (HNSW, DiskANN, IVF-PQ, CsvSvdMips) and MCP server (v2.1.0)."
    },
    {
        name: "Glacier.Graph",
        pillar: "agents",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Graph",
        description: "Zero-allocation Forward Star CSR graph database and traversal engine with memory-mapped .gcsr files."
    },
    {
        name: "Glacier.MemEx",
        pillar: "agents",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.MemEx",
        description: "Episodic agent memory combining temporal decay, binary/FP32 recall, PPR graph activation, and knapsack packing (v1.6.3)."
    },
    {
        name: "Glacier.Bundle",
        pillar: "agents",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Bundle",
        description: "Token-budgeted prompt compiler synthesizing Polaris, Vector, Graph, and DocTree slices."
    },
    {
        name: "Glacier.Clavier",
        pillar: "agents",
        tier: "Tier 2",
        repo: "https://github.com/ian-cowley/Glacier.Clavier",
        description: "Non-autoregressive System-1 decision engine (Choice, Noul, Score) with conformal confidence gating and ARM64 NEON SIMD kernels (v1.3.0)."
    },
    {
        name: "Glacier.Inkling2",
        pillar: "agents",
        tier: "Tier 3",
        repo: "https://github.com/ian-cowley/Glacier.Inkling2",
        description: "Looped-MoE inference optimization stack with selective loop-gate LoRA and 256K unified-memory context."
    },

    // Pillar 5: Visualization, Media, Desktop, Mobile & IDEs (10)
    {
        name: "Glacier.Plot",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Plot",
        description: "Multi-GPU (CUDA, HIP, Vulkan, Apple Metal 4 Apple11) and SIMD 2D/3D plotting engine with LTTB decimation over Polaris and Tensor (v2.1.0)."
    },
    {
        name: "Glacier.Graphics",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Graphics",
        description: "Pure managed 2D vector path engine, analytical rasterizer, ARM64 NEON PNG/JPEG/prefix-sum kernels, TrueType/WOFF1/WOFF2 fonts, and PDF 1.7 export (v2.1.0)."
    },
    {
        name: "Glacier.Media",
        pillar: "ui",
        tier: "Tier 3",
        repo: "https://github.com/ian-cowley/Glacier.Media",
        description: "Generative audio, image, and video engine (FLUX.1 DiT, Wan 2.1, Kokoro/KittenTTS, Whisper STT) with ARM64 NEON pixel and PNG filter kernels (v1.3.0)."
    },
    {
        name: "Glacier.Desktop",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Desktop",
        description: "Retained-mode GPU UI engine with virtualized 1M-row grid, AVX-512 flexbox, and cross-platform HAL."
    },
    {
        name: "Glacier.Mobile",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Mobile",
        description: "Native AOT mobile UI tree, lock-free touch ring buffer, Metal/Vulkan swapchains, and edge inference host."
    },
    {
        name: "Glacier.Game",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Game",
        description: "AOT-compatible 2D/3D archetype ECS engine with AVX-512 physics, CUDA/HIP/Vulkan/Metal 4 (Apple11) GPU bridge, and tensor interop (v2.1.0)."
    },
    {
        name: "Glacier.Studio",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Studio",
        description: "Photino.Blazor desktop AI coding IDE, AST workspace graph, and distributed GPU cluster cockpit."
    },
    {
        name: "SpanCoder",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/SpanCoder",
        description: "Multi-process Avalonia 11 code editor and IDE isolating UI, text buffers, AI tools, and extensions."
    },
    {
        name: "Glacier.Notebook",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Notebook",
        description: "Persistent Roslyn C#, SQL, and Markdown interactive notebook IDE with .glnb and .ipynb v4.5 support."
    },
    {
        name: "Glacier.Showcase",
        pillar: "ui",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Showcase",
        description: "Blazor Web Mission Control dashboard demonstrating 15+ Glacier libraries and live CPU/GPU telemetry."
    },

    // Pillar 6: Security, Cryptography & Remote Operations (3)
    {
        name: "Glacier.Codec",
        pillar: "security",
        tier: "Tier 1",
        repo: "https://github.com/ian-cowley/Glacier.Codec",
        description: "Hardware-accelerated cryptography and compression (BLAKE3, SHA-256, AES-GCM, Argon2id, ML-KEM, Zstd, LZ4) with CUDA, HIP, Metal 4 (Apple11), and Aes.Arm64 paths (v1.8.0)."
    },
    {
        name: "Glacier.Shield",
        pillar: "security",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Shield",
        description: "Read-only Native AOT post-quantum cryptography (glacier-pqc) TLS/SSH scanner and migration advisor."
    },
    {
        name: "Glacier.Remote",
        pillar: "security",
        tier: "Tier 4",
        repo: "https://github.com/ian-cowley/Glacier.Remote",
        description: "Zero-allocation P2P LAN remote desktop engine using DXGI/NVENC on Windows, PipeWire/uinput on Linux, and Avalonia UI."
    }
];
