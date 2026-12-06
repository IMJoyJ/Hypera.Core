# Hypera.Core

Cross-platform, 100% instance-isolated `.NET 10` compiler, register virtual machine, Skia/HarfBuzz compositor (with `ConsoleButtonNavigator` spatial focus traversal), two-tier `.hss` save states, copy-on-write undo, virtual filesystem (`.hep` v1/v2 / `.zip` / directory / overlay), audio mixer, database provider, and legacy `CALLSHARP` plugin shim for Emuera-compatible scripts.

> [!NOTE]
> **Neutral Engine Notice**: This repository contains only the neutral runtime libraries and tests. It does not include, bundle, or distribute any third-party game scripts or game assets.

## Projects (`Hypera.Core.slnx`)

| Project | Target | Responsibility |
| --- | --- | --- |
| `src/Hypera.Core` | `net10.0` | Static 4-pass ERB/ERH compiler, 16-byte register VM, two-tier `.hss` save states (`EngineSaveState` / Zstd `SaveStateCodec`), CoW undo, CSV/Config/Save persistence (STJ source-gen for NativeAOT), `.hep` v1/v2 (Zstd/dict, SHA-512, optional ML-DSA-87) / `.zip` / overlay VFS, Skia/HarfBuzz rendering (HTML `<div>` border parity + `ConsoleButtonNavigator`), and `HyperaGameHost` |
| `src/Hypera.Audio` | `net10.0` | Cross-platform 10-channel SE + 1-channel looping BGM software audio mixer |
| `src/Hypera.LegacyPluginShim` | `net10.0` (`Emuera.dll`) | Isolated `AssemblyLoadContext` + `AsyncLocal` compatibility shim for legacy `CALLSHARP` plugins |
| `src/Hypera.Database.Sqlite` | `net10.0` | Hardened SQLite database backend plugin for EE `SQL_*` runtime extensions |
| `tests/Hypera.Core.Tests` | `net10.0` (xUnit) | Compiler, VM runtime, `.hss` save states, rendering, HTML `<div>` borders, `ConsoleButtonNavigator`, VFS, `.hep`/`.heb` binary formats, audio, plugin isolation, and integration tests |
| `tests/Hypera.Database.Sqlite.Tests` | `net10.0` (xUnit) | SQLite database backend, sandboxing, and writable storage persistence tests |

## Submodule MSBuild Isolation

`Directory.Build.props` and `Directory.Packages.props` are intentionally standalone and do not import parent directory files. This allows `Hypera.Core` to be embedded directly as a git submodule inside parent solutions without inheriting conflicting properties or Central Package Management settings.

## Build & Test

Requires **.NET 10 SDK**:

```powershell
dotnet test Hypera.Core.slnx -c Release
```

## License

Copyright (c) 2026 JoyJ. All rights reserved. See [LICENSE](LICENSE).
