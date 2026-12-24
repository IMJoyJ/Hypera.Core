# Hypera.Core

Cross-platform, 100% instance-isolated `.NET 10` compiler, register virtual machine (`.heb` v5 bytecode), Skia/HarfBuzz compositor (with `ConsoleButtonNavigator` spatial focus traversal), two-tier `.hss` save states, copy-on-write undo, streaming hardened virtual filesystem (`.hep` v1/v2 / `.zip` / directory / overlay), audio mixer, database provider, and legacy `CALLSHARP` plugin shim for Emuera-compatible scripts.

> [!NOTE]
> **Neutral Engine Notice**: This repository contains only the neutral runtime libraries and tests. It does not include, bundle, or distribute any third-party game scripts or game assets.

## Projects (`Hypera.Core.slnx`)

| Project | Target | Responsibility |
| --- | --- | --- |
| `src/Hypera.Core` | `net10.0` | Static 4-pass ERB/ERH compiler (`.heb` v5 with 3-tier `BytecodeOptimizationProfile`), 16-byte register VM, two-tier `.hss` save states (`EngineSaveState` / Zstd `SaveStateCodec`), CoW undo, CSV/Config/Save persistence (STJ source-gen for NativeAOT), streaming `.hep` v1/v2 (atomic `HepPackageWriter`, Zstd/dict, SHA-512, optional ML-DSA-87) / `.zip` / overlay VFS with decoupled soft/hard resource limits, Skia/HarfBuzz rendering (HTML `<div>` border parity + `ConsoleButtonNavigator`), and `HyperaGameHost` |
| `src/Hypera.Audio` | `net10.0` | Cross-platform 10-channel SE + 1-channel looping BGM software audio mixer |
| `src/Hypera.LegacyPluginShim` | `net10.0` (`Emuera.dll`) | Isolated `AssemblyLoadContext` + `AsyncLocal` compatibility shim for legacy `CALLSHARP` plugins |
| `src/Hypera.Database.Sqlite` | `net10.0` | Hardened SQLite database backend plugin for EE `SQL_*` runtime extensions |
| `tests/Hypera.Core.Tests` | `net10.0` (xUnit) | Compiler, VM runtime, `.hss` save states, rendering, HTML `<div>` borders, `ConsoleButtonNavigator`, VFS, `.hep`/`.heb` binary formats, audio, plugin isolation, and integration tests |
| `tests/Hypera.Database.Sqlite.Tests` | `net10.0` (xUnit) | SQLite database backend, sandboxing, and writable storage persistence tests |

## HEB v5 Bytecode Format

`.heb` (`HEBC`) is the compiled module format. Published packages carry no source, so v5 is the last breaking change: every later engine reads every v5 file (`BytecodeModuleHeader.LowestReadableVersion` stays 5). Later additions may only append extension sections, enum values or feature names.

Layout: a 28-byte header, the extension area, then the sections below in a fixed order.

The extension area is a `u32` section count followed, per section, by a 4-byte ASCII tag, `u16` flags (bit 0: required), `u16` section version, `u64` payload length and the payload, all little-endian. A reader refuses a required section whose tag or version it does not know, naming it, and skips an optional one. It checks this and the feature names before it decodes anything else. A file has at most 1024 sections and 4096 feature names, flag bits 1 to 15 are ignored, and a known tag that appears twice is refused.

| Tag | Content | Written |
| --- | --- | --- |
| `FEAT` | Engine features the file needs. Everything present when v5 was finalised is the baseline and is not listed | When not empty |
| `EXTI` | Extension instruction imports: name, return type, variadic, directly used, `FORM` tail, parameters | When not empty |
| `FNAT` | Function attributes (exported, body omitted) by function position | When a function has any |

- **Instruction streams**: variable-width `AoS-Compact PC-rel` wire encoding by default (with flat 16-byte `AoS16` available when uncompacted).
- **Source maps**: SoA delta+ZigZag encoded `SourceMap` runs.
- **Metadata & string pool**: deduplicated `MetaV4NoDup` metadata and an order-preserving `StringConstants` SoA UTF-8 blob.
- **Jump tables**: dedicated position-independent `JumpTables` section supporting `DenseIntJumpTable`, sorted `SparseIntJumpTable`, and lazy shared `StringComparison.Ordinal` `StringJumpTable` dispatch tables (hash codes are never serialized).
- **Version compatibility**: a version outside the readable range throws `InvalidDataException` with a `BytecodeCompatibilityException` inside, which tells too old (the author must repackage) from too new. `HyperaGameHost` compiles the package's ERB source instead of embedded bytecode that is too old, if there is source. A damaged file is never replaced by source.
- **Game fingerprint**: save states and replays identify a game by the SHA-256 of its `.heb` bytes as they are in the package, or, for a game compiled from a loose folder, of what the running engine writes.
- **Built-in variables**: the `Scope` of a stored variable, never its name, says whether it is the engine's or the game's own.
- **Sample corpus**: every sample under `tests/Hypera.Core.Tests/Fixtures/HebCorpus` must load and print the same forever. Add one with `HYPERA_HEB_CORPUS_ADD=<game folder> dotnet test --filter AddSampleWhenAsked`; existing samples are refused.

## Compiler Optimization Profiles

Compile-time lowering and wire encoding are controlled by the 3-tier `BytecodeOptimizationProfile` on `CompilerOptions`:

| Profile | Source Map | Wire Encoding (Auto) | Transformations |
| --- | --- | --- | --- |
| `DebugUnoptimized` (`O0`) | Full line-level | `AoS16` | Minimal lowering; all optimizations disabled |
| `DebugOptimized` (`O1`, default) | Full line-level | `AoS-Compact PC-rel` | Lossless debug-preserving optimizations and Tier 1 ADCE |
| `Release` | Function headers | `AoS-Compact PC-rel` | Strict ICF, Tier 2 bounds-preserving ADCE, and whole-program reflection-gated dead built-in `ARG`/`ARGS` parameter pruning (with `ERA1902` `Info` diagnostics) |

Fine-grained opt-in flags on `CompilerOptions`:

- `StripDebugStatements` *(default `false`)* — strips debug-only statements (such as `DEBUGPRINT*`) during compilation.
- `AdceElideBoundsChecks` *(default `false`)* — allows ADCE to elide side-effect-free bounds checks on discarded pure branches.
- `ForceDiscardDeadArgParams` *(default `false`)* — forces dead built-in `ARG`/`ARGS` parameter discard even when unconstrained dynamic variable reads are present.
- `CompactInstructions` *(default `null` / auto)* — overrides `AoS-Compact PC-rel` (`true`) vs flat `AoS16` (`false`); auto resolves to `false` for `DebugUnoptimized` and `true` for `DebugOptimized` / `Release`.

## Streaming VFS, Parallel Decode & Shared Caches

- **Streaming CRC-verified decompression (`BoundedCrcDecompressionStream`)**: forward-only sequential single-thread I/O across `Stored`, `Deflate`, `Zstd`, and `ZstdWithDict` `.hep` entries without materializing full `byte[]` buffers, enforcing exact declared uncompressed byte bounds, probing `+1` byte past EOF on compressed codecs to defeat decompression bombs, and verifying incremental CRC-32 before returning EOF.
- **Optional parallel section decode & verification**: `BytecodeReadOptions.MaxDecodeParallelism` bounds pure-CPU section decoding and static verification (`0` = auto bounded by CPU core count; `1` = strictly single-threaded for high-concurrency Web hosts or WASM).
- **Atomic archive packing**: `HepPackageWriter` writes through a temporary file before replacing the target path so interrupted or failed writes do not corrupt existing `.hep` packages.
- **Lock-free shared `BytecodeModule` caches**: a single immutable `BytecodeModule` can be safely shared across concurrent engine instances (such as multi-tenant Web hosts) via `Volatile.Read` / `Interlocked.CompareExchange` caches, including the internal `SharedFunctionBindingPlan` and lazy ordinal `StringJumpTable` hash tables.

## Decoupled Soft vs. Hard Resource Limits

Archive reading (`HepReadOptions`) and bytecode loading (`BytecodeReadOptions`) separate **hard** safety invariants from **soft** policy caps while keeping `Hypera.Core` completely headless:

- **Hard limits (`ResourceLimitPolicy`)**: structural corruption, integer overflow, truncation, CRC mismatch, and CLR `Array.MaxLength` ceilings are non-bypassable, always throw `InvalidDataException`, and never consult approval callbacks.
- **Soft limits & structured exceptions**: configurable caps (entry count/bytes, instruction/constant/variable/jump-table counts, string length, etc.) throw `ResourceLimitExceededException : IOException` carrying an immutable `ResourceLimitPromptContext` with `CompressedBytes`, `UncompressedBytes`, `CompressionRatio`, `LimitBytesOrCount`, `ActualBytesOrCount`, package/entry path, fingerprint, and unit label.
- **Headless approval hook**: both options expose `SoftLimitApprovalCallback` (`Func<ResourceLimitPromptContext, bool>?`), which defaults to `null` (fail-safe deny) so CLI, desktop, or server hosts can plug in interactive prompts or policy overrides.

## Submodule MSBuild Isolation

`Directory.Build.props` and `Directory.Packages.props` are intentionally standalone and do not import parent directory files. This allows `Hypera.Core` to be embedded directly as a git submodule inside parent solutions without inheriting conflicting properties or Central Package Management settings.

## Build & Test

Requires **.NET 10 SDK**:

```powershell
dotnet test Hypera.Core.slnx -c Release
```

## License

Copyright (c) 2026 JoyJ. All rights reserved. See [LICENSE](LICENSE).
