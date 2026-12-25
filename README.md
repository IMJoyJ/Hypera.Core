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
- **Files from before v6**: `.sav` files load, and saves written by v6 without plugins hold the same values. Save states (`.hss`) of format 1, and replays that start from one, are refused with a message.
- **Built-in variables**: the `Scope` of a stored variable, never its name, says whether it is the engine's or the game's own.
- **Sample corpus**: every sample under `tests/Hypera.Core.Tests/Fixtures/HebCorpus` must load, print and look the same forever, and every game under `Fixtures/HebGames` must have a sample. `HYPERA_HEB_CORPUS_BUILD=1 dotnet test tests/Hypera.Core.Tests --filter HebCorpusTests.BuildTheSamples` makes the missing ones, and `HYPERA_HEB_CORPUS_ADD=<game folder>` makes one of another folder. An existing sample is never written again.

## Plugins (`.hpx`)

A plugin is ERB code that runs instructions which a game declares and the engine does not have. It contains no native code, so the same file works on every host. Plugins and games keep separate variables, functions, canvases, sprites, maps, XML documents and data tables.

**The game** declares what it uses in a header, for example `ERB/EXTENSIONS.ERH`:

```erh
#HPR_INSTR SCREEN_FLASH(INT color, INT ms?)
#HPR_FUNCS MOOD_NAME(INT level)
```

It asks before it uses one, because the player decides which plugins are on. An instruction that no plugin serves stops the game with an error when it runs. `ERB/MAIN.ERB`:

```erb
@SYSTEM_TITLE
IF HPR_HASINSTR("SCREEN_FLASH")
    SCREEN_FLASH 0xFFD080, 300
ENDIF
IF HPR_HASINSTR("MOOD_NAME")
    PRINTFORML The guest feels %MOOD_NAME(1)%.
ENDIF
QUIT
```

**The plugin** is a folder with a `plugin.json`:

```json
{
  "schema": 1,
  "id": "alice.lantern",
  "version": "1.0.0",
  "name": "Lantern",
  "author": "Alice",
  "engine": "6.0",
  "priority": 10,
  "instructions": [
    { "name": "SCREEN_FLASH", "params": ["INT color", "INT ms?"], "handler": "LANTERN_FLASH" },
    { "name": "MOOD_NAME", "params": ["INT level"], "returns": "STR", "handler": "LANTERN_MOOD" }
  ]
}
```

and the ERB functions it names as handlers, `ERB/LANTERN.ERB`:

```erb
@LANTERN_FLASH(ARG, ARG:1)
IF HPR_ARGCOUNT() < 2
    ARG:1 = 500
ENDIF
HPR_OVERLAY ARG, 160, 0
HPR_OVERLAY ARG, 0, ARG:1

@LANTERN_MOOD(ARG)
#FUNCTIONS
RETURNF ARG > 0 ? "at ease" # "gloomy"
```

| Written | Meaning |
| --- | --- |
| `#HPR_INSTR NAME(...)` | An instruction |
| `#HPR_FUNC NAME(...)`, `#HPR_FUNCS NAME(...)` | An expression function that returns an integer or a string (`"returns": "INT"` or `"STR"`) |
| `INT`, `STR` | A value |
| `REF`, `REFS` | An integer or string variable that the handler may change |
| `FORM` | The rest of the line as formatted text; last parameter of an instruction |
| `name?` | An optional parameter; `HPR_ARGCOUNT()` tells the handler how many were given |
| `INT... name`, `STR... name` | Any number of values; last parameter |
| `"group"` | Instructions with the same group are served by the same plugin or not at all |
| `#HPR_EXPORT` in a game function | Keeps the function in the compiled game although only plugins call it by its name. Without it, plugins do not find a function that the game itself never calls |

Names that start with `HPR_` belong to the engine. When several enabled plugins offer one instruction, the first in the player's order serves it; `priority` only decides where a new plugin enters that order. A plugin that cannot be used is left out alone, and the game still starts.

**The host** finds the plugins, applies the player's order, and passes them to the engine:

```csharp
PluginCatalog catalog = PluginCatalog.Scan(
[
    PluginSource.FromDirectory(installedPlugins),
    PluginSource.FromPackage(vfs),
]);
PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, settings, PluginPolicy.Default);
using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
{
    AutoStartSystemFlow = true,
    Plugins = resolution.Packages,
    HostEnvironment = new HyperaEnvironment("desktop", PluginsAllowed: true),
});
```

Store `resolution.Settings` with `PluginSettings.ToUtf8Json()` when it differs from `settings`, so that the order stays fixed. `catalog.Broken`, `resolution.LeftOut` and `host.Binding` say what was not used and why. A server that must not run code from game packages sets `PluginPolicy.AllowShipped` to `false`. Authors ship a plugin inside a game as `plugins/<folder>`, which `PluginPackageWriter.PackShipped` checks and compiles.

## Plugins That Build on Others (interface 6.1)

With `"engine": "6.1"` a plugin can put its own code around instructions and game functions, need or replace another plugin, and share the data of one. This one changes the lantern above, `bob.candle/plugin.json`:

```json
{
  "schema": 1,
  "id": "bob.candle",
  "version": "1.0.0",
  "engine": "6.1",
  "requires": { "alice.lantern": "1.0" },
  "wraps": [
    { "target": "MOOD_NAME", "handler": "CANDLE_MOOD" },
    { "target": "PRINTL", "handler": "CANDLE_PRINT" }
  ]
}
```

and `ERB/CANDLE.ERB`:

```erb
@CANDLE_MOOD(LEVEL)
#FUNCTIONS
#DIM LEVEL
HPR_CALL_BASE LEVEL + 1
RETURNF RESULTS + " by candlelight"

@CANDLE_PRINT
HPR_CALL_BASE
PRINTL (A candle flickers.)
```

The game now prints `The guest feels at ease by candlelight.` and then `(A candle flickers.)`.

### Wrapping

| Written | Meaning |
| --- | --- |
| `"target": "PRINTL"` | A built-in action such as printing, colors, sound, pictures and `TRYCALLFORM`, or an instruction that a plugin serves. `PRINTFORML` and `PRINTVL` run as `PRINTL`, and an error names the right target for such a form |
| `"target": "@SHOP_OPEN"` | A function or event of the game |
| `"optional": true` | Leaves the wrap out when the game does not have the target. Without it the whole plugin is left out |
| `HPR_CALL_BASE` | Runs what is wrapped, with the values that the caller gave |
| `HPR_CALL_BASE a, b` | Runs it with other values |
| `HPR_CALL_BASE_AS name` | For `CALLFORM`, `TRYCALLFORM` and `TRYCCALLFORM`: calls another function, with the arguments of the caller. The name means the same as anywhere else in the plugin: its own function first, then the game's |

- Several plugins can wrap one target. The first in the player's order is the outermost, and each `HPR_CALL_BASE` runs the next one inside.
- The parameters of a handler receive the values of the call, for `TRYCALLFORM` the name of the function. A handler without parameters is fine.
- A wrap of `TRYCALLFORM` also gets `TRYCALL` and `TRYCALLLIST`, one of `TRYCCALLFORM` also `TRYCCALL`. When such a call has a fixed name that the game does not have, the name is empty. A `CALLFORM` with a fixed name is a plain `CALL` and is not wrapped.
- While `SKIPDISP` hides what is printed, wrappers of printing do not run either.
- `RESULT` and `RESULTS` stay as the game expects them, whatever a handler does. A handler of an expression function is itself a `#FUNCTION` or `#FUNCTIONS`, finds the value of the base in `RESULT` or `RESULTS`, and returns the final one.
- What a handler does itself goes through the wrappers below it, never through its own.
- `IF`, `FOR`, `SELECTCASE`, `GOTO`, `RETURN`, `JUMP`, calculations and variables cannot be wrapped.
- A game without a wrapped target runs exactly the code it runs without plugins.

### Other plugins

| Field | Meaning |
| --- | --- |
| `"requires": {"alice.lantern": "1.2"}` | Needs version 1.2 or a later 1.x, and comes above it, so that its instructions and wraps go first. `{"version": "1.2", "order": "any"}` leaves the order to the player |
| `"after": ["carol.sound"]` | Comes above it when it is there |
| `"replaces": {"alice.lantern": "1.4"}` | Stands in for that version: plugins that need `alice.lantern` accept it, and it continues with the saved data. When that plugin has a `state` of its own or replaces another one itself, name the same `state` as it does. Only one of the two can be on |
| `"state": "alice.lantern"` | Uses the global variables, saves, canvases, sprites, maps, XML documents and data tables of that plugin. The default is the first plugin in `replaces`, else the plugin itself. What an earlier version saved without it stays in the save files, but is not read |

A plugin that shares a state declares the variables that it uses in a header, exactly like their owner. When kind, size, `SAVEDATA` or `GLOBAL` differ, it is left out and the reason shows both declarations. Constants, functions and the variables inside functions are never shared. A patch may serve one instruction of a `group` when it shares the state of the plugin that has the group.

### For hosts

| `PluginPolicy` | Meaning |
| --- | --- |
| `AutoEnableNewPlugins = false` | A plugin seen for the first time stays off. `PluginResolution.NewPlugins` lists them |
| `Conflicts = PluginConflictPolicy.Refuse` | Leaves out a plugin that would keep another one from running, unless its manifest names that plugin. The default lets the first in the order win |
| `Trust`, `RequireVerified` | Who may publish what, see below |

Pass the same policy to `PluginSelection.Resolve` and to `HyperaGameLoadOptions.PluginPolicy`. Where the order of plugins matters, the topmost one always comes first. `PluginResolution.Packages` is the list that `HyperaGameLoadOptions.Plugins` takes. `PluginSettings` keeps only the order that the player chose; what `requires` and `after` add is worked out again each time. `BindingReport.Conflicts`, `.Wraps` and `.CrossStateAccess` tell what takes what from whom, and `BindingReport.ToText` prints all of it.

`PluginPackageWriter.ToSignedBytes` signs a `.hpx`, `PluginPackage.VerifySignature` checks one without a network, and `PluginTrustBundle` reads the signed list of authors, keys and revoked plugins. With it in the policy, `PluginResolution.Trust` says for each plugin who signed it and, in `ForeignIds`, whose data or place it takes without belonging to them. Revoked and changed plugins never run. [docs/plugin-trust-api-contract.md](docs/plugin-trust-api-contract.md) describes the formats and the service behind them. The engine contains no keys and no addresses.

## Commands of Modified Engines

Some games come with a changed Emuera and use commands of their own without declaring them. A plugin can provide those. The host turns this on with `DeclarePluginInstructions = true` in `HyperaGameLoadOptions`, beside `Plugins`. When the game is then compiled from source, it may use every instruction and expression function of those plugins as if it had declared it with `#HPR_INSTR`, `#HPR_FUNC` or `#HPR_FUNCS`.

- A name that the engine has, or that the game uses for a function, variable or macro, keeps that meaning.
- Where two plugins provide one name, the first in the player's order decides how it is written.
- Only names that stand in the game's scripts are taken over. A plugin that the game does not use changes nothing, and save states stay valid.
- The compiled `.heb` is a normal v5 file that lists these names in its import table, so the same plugins serve it without the option.
- Bytecode that was compiled before, a `SharedPackage` or a `game.heb` in the package, stays as it is.

[`ProvidedPlugin`](tests/Hypera.Core.Tests/Fixtures/ProvidedPlugin) is an example: a game that uses `TEXT_BGC_ON`, `TEXT_BGC_OFF`, `UNCHECKED_ADD` and `UNCHECKED_MUL` without a declaration, and the plugin that provides them. A plugin is ERB, so it can provide what ERB and the `HPR_*` effects can do. A command that needs something else from the engine or the host, such as new layout, the state of the audio or input devices, or a call by a whole expression in a string, cannot be done this way. DLL plugins that a game calls with `CALLSHARP` are host code too.

## Screen and Audio Effects (`HPR_*`)

Games and plugins can use these without a plugin. Colors are `0xRRGGBB`, opacity is 0 to 255, times are milliseconds. Every argument is required, and a value out of range is an error at that line.

| Instruction | Effect |
| --- | --- |
| `HPR_OVERLAY color, opacity, ms` | Fades a mask over the whole screen from what is visible now to this color and opacity |
| `HPR_TEXT_OUTLINE color, width` | Outlines the text printed from now on, 0 to 16 pixels wide; 0 turns it off |
| `HPR_TEXT_BGCOLOR color, opacity` | Paints behind the text printed from now on; opacity 0 turns it off |
| `HPR_LAYER_TRANSFORM depth, x, y, scale, degrees, opacity` | Moves, scales (percent, 0 to 10000), turns and fades the background images at this depth |
| `HPR_AUDIO_FADE channel, volume, ms` | Fades a channel to a volume of 0 to 100; channel 0 is the music, 1 to 10 are the sound effects, so channel 0 of `PLAYSOUND` is 1 here |

| Read | Value |
| --- | --- |
| `HPR_AUDIO_STATE(channel)` | 1 while the channel plays, else 0; channels are numbered as in `HPR_AUDIO_FADE` |
| `HPR_HASINSTR("NAME")` | 1 when the engine or an enabled plugin runs this instruction, else 0 |
| `HPR_ENV_HOST` | `desktop`, `server`, `browser`, `libretro`, `mobile`, `cli`, `tool`, or empty |
| `HPR_ENV_PLUGINS`, `HPR_ENV_NETWORK` | 1 when the host allows plugins or network access, else 0 |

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

## Compile Cache

A loose game folder is compiled at every start. A host can keep the result:

```csharp
var options = new HyperaGameLoadOptions { CompileCache = new DirectoryCompileCache(cacheDirectory) };
using var host = HyperaGameHost.LoadFromDirectory(gameDirectory, options);
```

The next start loads the compiled game while the engine build, the compiler options and configuration, the language
and every file that the loader and the compiler read are unchanged. `LoadedFromCompileCache` says which happened, and
`CompilationDiagnostics` holds the same warnings both times. An entry that is damaged or cannot be read is compiled
again, and a cache that cannot be written is ignored. Implement `ICompileCache` to store entries elsewhere.
`DirectoryCompileCache` never deletes old entries, so the host decides when to clear its directory. Entries hold
compiled game text and are not authenticated: use a directory that only the player can write.

## Build & Test

Requires **.NET 10 SDK**:

```powershell
dotnet test Hypera.Core.slnx -c Release
```

## License

Copyright (c) 2026 JoyJ. All rights reserved. See [LICENSE](LICENSE).
