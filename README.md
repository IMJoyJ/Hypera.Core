# Hypera.Core

Cross-platform, 100% instance-isolated `.NET 10` compiler, register virtual machine (`.heb` v5 bytecode), Skia/HarfBuzz compositor (with `ConsoleButtonNavigator` spatial focus traversal), two-tier `.hss` save states, copy-on-write undo, streaming hardened virtual filesystem (`.hep` v1/v2 / `.zip` / directory / overlay), audio mixer, database provider, and legacy `CALLSHARP` plugin shim for Emuera-compatible scripts.

> [!NOTE]
> **Neutral Engine Notice**: This repository contains only the neutral runtime libraries and tests. It does not include, bundle, or distribute any third-party game scripts or game assets.

## Projects (`Hypera.Core.slnx`)

| Project | Target | Responsibility |
| --- | --- | --- |
| `src/Hypera.Core` | `net10.0` | Static 4-pass ERB/ERH compiler (`.heb` v5 with 3-tier `BytecodeOptimizationProfile`), 16-byte register VM, two-tier `.hss` save states (`EngineSaveState` / Zstd `SaveStateCodec`), CoW undo, CSV/Config/Save persistence (STJ source-gen for NativeAOT), streaming `.hep` v1/v2 (atomic `HepPackageWriter`, Zstd/dict, SHA-512, optional ML-DSA-87) / `.zip` / overlay VFS with decoupled soft/hard resource limits, Skia/HarfBuzz rendering (HTML `<div>` border parity + `ConsoleButtonNavigator`), and `HyperaGameHost` |
| `src/Hypera.Audio` | `net10.0` | Cross-platform 10-channel SE + 1-channel looping BGM software audio mixer |
| `src/Hypera.Network` | `net10.0` | HTTP, server-sent events and WebSockets for plugins, with the address guard for servers |
| `src/Hypera.LegacyPluginShim` | `net10.0` (`Emuera.dll`) | Isolated `AssemblyLoadContext` + `AsyncLocal` compatibility shim for legacy `CALLSHARP` plugins |
| `src/Hypera.Database.Sqlite` | `net10.0` | Hardened SQLite database backend plugin for EE `SQL_*` runtime extensions |
| `tests/Hypera.Core.Tests` | `net10.0` (xUnit) | Compiler, VM runtime, `.hss` save states, rendering, HTML `<div>` borders, `ConsoleButtonNavigator`, VFS, `.hep`/`.heb` binary formats, audio, plugin isolation, and integration tests |
| `tests/Hypera.Network.Tests` | `net10.0` (xUnit) | Requests, sockets, redirects, certificates and the address guard against a local server |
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

## Plugins That Reach Outside (interface 6.1)

With `"engine": "6.1"` a plugin can also have settings, send requests, keep texts between games and print an answer while it arrives. It says in `plugin.json` what it needs, and it gets only what the host offers. This one lets a language model speak, `carol.companion/plugin.json`:

```json
{
  "schema": 1,
  "id": "carol.companion",
  "version": "1.0.0",
  "engine": "6.1",
  "capabilities": { "network": ["config:endpoint"], "storage": true },
  "config": [
    { "key": "endpoint", "type": "string", "label": { "en": "Service", "de": "Dienst" }, "default": "https://api.example.com/v1" },
    { "key": "apiKey", "type": "secret", "label": "API key" },
    { "key": "model", "type": "string", "default": "small" }
  ],
  "instructions": [
    { "name": "COMPANION_SAY", "params": ["STR line"], "handler": "COMPANION_SAY" }
  ]
}
```

and `ERB/COMPANION.ERB`:

```erb
@COMPANION_SAY(LINE)
#DIMS LINE
#DIMS DYNAMIC TALK
#DIMS DYNAMIC BODY
#DIMS DYNAMIC ANSWER
#DIM T
HPR_STORE_LOAD "talk"
TALK '= RESULT == 1 ? RESULTS # "[]"
TALK '= HPR_JSON_PUT(TALK, "/-", COMPANION_LINE("user", LINE))
BODY '= HPR_JSON_SET("", "/model", HPR_CFG_GETS("model"))
BODY '= HPR_JSON_PUT(BODY, "/stream", "true")
BODY '= HPR_JSON_PUT(BODY, "/messages", TALK)

T = HPR_HTTP("POST", HPR_CFG_GETS("endpoint") + "/chat/completions")
HPR_HTTP_SECRET T, "Authorization", "Bearer ", "apiKey"
HPR_HTTP_BODY T, BODY
HPR_HTTP_SEND T, 2
HPR_TASK_NEXT T
WHILE RESULT
    BODY '= HPR_JSON_GETS(RESULTS, "/choices/0/delta/content")
    HPR_PRINT_STREAM BODY
    ANSWER += BODY
    HPR_TASK_NEXT T
WEND
HPR_PRINT_STREAM_END

IF HPR_TASK_STATE(T) == 3 && HPR_HTTP_STATUS(T) == 200
    HPR_STORE_SAVE "talk", HPR_JSON_PUT(TALK, "/-", COMPANION_LINE("assistant", ANSWER))
ELSE
    PRINTFORML (No answer. {HPR_HTTP_STATUS(T)} %HPR_TASK_ERROR(T)%)
ENDIF

@COMPANION_LINE(ROLE, WORDS)
#FUNCTIONS
#DIMS ROLE
#DIMS WORDS
RETURNF HPR_JSON_SET(HPR_JSON_SET("", "/role", ROLE), "/content", WORDS)
```

A game that declares `#HPR_INSTR COMPANION_SAY(STR line)` calls it with `COMPANION_SAY "Good evening."`.

### Settings

| `"type"` | The player enters | Own fields |
| --- | --- | --- |
| `int` | A whole number | `default`, `min`, `max`, `step` |
| `bool` | On or off | `default` |
| `string` | A text | `default`, `maxLength` (at most 32768, which is also the default) |
| `color` | A color, as text `"#RRGGBB"` | `default`, required |
| `enum` | One of `"values": [{"value": "short", "label": "Short"}]` | `default`, required |
| `secret` | A text that stays with the host | `hosts`, where it may be sent. Without it, everywhere in `capabilities.network` |

Every setting has a `key`, and may have a `label` and a `description`, each one text or one for every language. `HPR_CFG_GET("key")` reads numbers, switches (1 or 0), colors and the position of an `enum` value. `HPR_CFG_GETS("key")` reads strings and the `enum` value itself. For a secret `HPR_CFG_GET` only says whether it is set; no script can read it. What the player changes before the game starts counts at once, and while it runs after the next input.

### Requests

| In `capabilities.network` or `hosts` | Reaches |
| --- | --- |
| `"api.example.com"` | This host over `https` and `wss` on the usual port |
| `"*.example.com"` | Every host below it, but not `example.com` itself |
| `"http://127.0.0.1:11434"` | Exactly this scheme, host and port. Without a scheme an entry means `https`, also with a port, so a model on the player's computer needs the `http://` |
| `"config:endpoint"` | The address that the player entered in this `string` setting |

| Written | Meaning |
| --- | --- |
| `T = HPR_HTTP("POST", address)` | Prepares a request and gives the number of its task. An address with `wss://` or `ws://` opens a socket |
| `HPR_HTTP_HEADER T, name, value` | Adds a header |
| `HPR_HTTP_SECRET T, name, prefix, key` | Adds a header with a secret setting behind `prefix` |
| `HPR_HTTP_BODY T, text{, type}` | Sets the body, JSON unless `type` names something else |
| `HPR_HTTP_SEND T{, mode{, ms}}` | Sends it. The answer comes as one text (mode 0), in pieces as they arrive (1), as server-sent events (2) or as bytes in Base64 (3). When the answer to mode 2 is no event stream, such as an error in JSON, `HPR_TASK_NEXT` gives 0 and `HPR_TASK_TEXT(T)` has it. `ms` limits the time of the whole call |
| `HPR_WS_SEND T, data{, kind}` | Sends a message on a socket. `kind` is `text`, or `binary` for `data` in Base64 |
| `HPR_TASK_WAIT T{, ms{, skip}}` | Waits for the end. `RESULT` is the state. `RESULT:1` is 1 when `ms` was over first and 2 when the player went on, which `skip` = 1 allows |
| `HPR_TASK_NEXT T{, ms{, skip}}` | Waits for the next piece, event or message. `RESULT` is 1 and `RESULTS` the text. `RESULT` is 0 when there is nothing to take, and then `RESULT:1` tells why: 0 nothing more comes, 1 `ms` was over first, 2 the player went on. After 1 and 2 the call is still running. `RESULTS:1` and `RESULTS:2` are the name and id of an event. For a socket `RESULTS:1` is `text` or `binary`, and binary messages come in Base64 |
| `HPR_TASK_WAITANY ms, T, U, ...` | Waits until one of them has something or has ended. `RESULT` is its number, 0 when `ms` was over first. Leave out a call that you have finished reading, or it is given again at once |
| `HPR_TASK_CANCEL T` | Ends the call |
| `HPR_TASK_STATE(T)`, `HPR_TASK_ERROR(T)` | The state, and what went wrong as a text |
| `HPR_TASK_TEXT(T)` | What has arrived and `HPR_TASK_NEXT` has not taken yet |
| `HPR_HTTP_STATUS(T)`, `HPR_HTTP_GETHEADER(T, name)` | The status of the answer, such as 200, and its headers |

- A state is 3 when an answer came, also one such as `404`, 2 while the call runs, and 1 before it is sent. Below 0 there is no complete answer: -1 failed, -2 not allowed, -3 too slow, -4 canceled, -5 interrupted by loading a save state, -6 too large.
- A script that waits does not stop the program: the host keeps drawing and other calls go on. `ms` = -1 waits without a limit, 0 only looks.
- A plugin runs only when the game calls it. While the game waits for input, answers and messages are kept, but nothing is printed or played until the game calls the plugin again.
- An expression function cannot wait, which is an error when the plugin is built. It may start calls and look at them.
- Text that runs as code, such as in `STRFORM`, cannot use any of this. An answer from outside can therefore not send requests of its own.

### Storage and the text library

| Written | Meaning |
| --- | --- |
| `HPR_STORE_SAVE key, text` | Keeps a text outside of the save files. Plugins with the same `state` share it |
| `HPR_STORE_LOAD key` | `RESULT` is 1 and `RESULTS` the text, or `RESULT` is 0 when there is none |
| `HPR_STORE_DELETE key`, `HPR_STORE_LIST {prefix}` | Deletes one; counts the keys that begin with `prefix` in `RESULT` and gives them in `RESULTS` |

After a failure `RESULT` is a state below 0 as above, with the reason in `RESULTS`.

Games can use the following without a plugin. A path names a place in JSON as in `"/choices/0/text"`, and `/-` is the place behind the last item of a list.

| Written | Meaning |
| --- | --- |
| `HPR_JSON_GET(json, path{, otherwise})`, `HPR_JSON_GETS(json, path{, otherwise})` | The number or text at a place; anything but a text comes as JSON. `otherwise` when there is none, also when `json` is damaged |
| `HPR_JSON_TYPE(json{, path})` | -1 not JSON, 0 nothing there, 1 `null`, 2 `true` or `false`, 3 number, 4 text, 5 list, 6 object |
| `HPR_JSON_COUNT(json{, path})`, `HPR_JSON_KEY(json, path, index)` | The number of items, and the name of a member |
| `HPR_JSON_SET(json, path, value)` | The JSON with a number or text at a place. Creates what is missing; an empty `json` becomes an object |
| `HPR_JSON_PUT(json, path, part)`, `HPR_JSON_REMOVE(json, path)` | The JSON with other JSON at a place, or without the place |
| `HPR_BASE64(text{, form})`, `HPR_UNBASE64(text)`, `HPR_URLENCODE(text)`, `HPR_URLDECODE(text)` | Encodes and decodes UTF-8 text. `HPR_UNBASE64` reads both alphabets, also without padding |
| `HPR_HASH(name, text{, form})`, `HPR_HMAC(name, key, text{, form})` | `name` is `sha1`, `sha256`, `sha384` or `sha512` |

`form` is `hex`, `base64` or `base64url`. It is `base64` for `HPR_BASE64` and `hex` for the others when it is left out.

### What the host offers

`Hypera.Network` sends requests on desktops, phones and servers, and `PluginFileStorage` keeps the texts of plugins beside the save files:

```csharp
using var network = new PluginNetwork(new PluginNetworkOptions { Guard = NetworkGuard.Desktop });
using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
{
    AutoStartSystemFlow = true,
    Plugins = resolution.Packages,
    PluginConfig = values,
    WritableStorage = saves,
    Capabilities = new PluginCapabilities
    {
        Network = network.For((plugin, key) => secrets.GetValueOrDefault((plugin, key))),
        Storage = new PluginFileStorage(saves),
    },
});
while (host.Engine.Status is not (EngineStepStatus.WaitingInput or EngineStepStatus.Completed or EngineStepStatus.Faulted))
{
    if (host.Engine.Step() == EngineStepStatus.WaitingAsync)
    {
        await host.Engine.WhenAsyncReady(cancellationToken);
    }
}
```

`saves` is the `IWritableUserStorage` that also takes the save files, and `secrets` stands for the key store of the platform, asked for one plugin and one key. `values` are all other settings. A settings page reads, shows and changes them like this:

```csharp
if (!PluginConfigValues.TryParse(file, "plugin-settings.json", out PluginConfigValues values, out Diagnostic? problem))
{
    report(problem);
}

foreach (PluginConfigField field in manifest.Config)
{
    show(field.Label?.For("en") ?? field.Key, field.Kind, values.Read(manifest, field));
}

values = values.With(manifest, "endpoint", entered);
file = values.ToUtf8Json();
```

- **Waiting.** `Step` returns `WaitingAsync` while a plugin waits, and never blocks. `WhenAsyncReady` completes when it is worth calling `Step` again. `AsyncWait` says which plugin waits and whether `SkipAsyncWait` may end it, which a host may call while it awaits `WhenAsyncReady`. A server that runs many games on few threads also gives way when `Step` returns `Yielded`, with `await Task.Yield()`.
- **Settings.** `PluginManifest.Config` lists what a settings page shows. `With` throws an `ArgumentException` for a value that does not fit, and `null` goes back to the default. Secrets never belong in that file. Assign `EmueraEngine.PluginConfig` after a setting or a secret has changed.
- **Consent.** `PluginManifest.Needs` tells what a plugin asks for, so a host can show it before the player turns the plugin on. `PluginCapabilities.MayUseNetwork` decides for each plugin. A plugin that names the `state` of another one can read what that one stores.
- **Guard.** `NetworkGuard.PublicOnly`, the default of `PluginNetwork`, is for servers: it refuses every address that is not public, after the name was looked up and again for each redirect. `NetworkGuard.Desktop` also allows the player's own computer and home network, for models that run there. Neither reaches the metadata services of cloud providers.
- **Limits.** `PluginCapabilities.Limits` bounds the number of calls, their size and their time. By default each plugin may have 16 calls open with answers of 8 MB each, which a server should lower.
- **Secrets.** The engine asks for one when a request is sent and keeps none. It adds the text only when the address is one that `hosts` allows, no longer after a redirect has led to another host, and replaces it by `***` where an answer repeats it.
- **Your own network.** An `IPluginNetwork` that does not come from `Hypera.Network` turns automatic redirects off and calls `PluginExchange.TryRedirect` for each one, because only this checks the new address and drops the secret. It passes the bytes on as they arrive, with `HttpCompletionOption.ResponseHeadersRead` for an `HttpClient`, and connects only where `NetworkGuard.MayConnect` allows it.
- **Save states and undo** keep the answers that a plugin has received. A call that was running when the state was saved is not sent again.
- **Replays** need no network: they contain what came in from outside. They therefore also contain the texts that plugins received and all settings except secrets. Tell players before they share one.
- **Browsers.** `Hypera.Network` does not run there. Implement `IPluginNetwork` with `fetch`: a `PluginExchange` gives the address, headers and body, and takes the status, headers and bytes. Let `fetch` refuse redirects, because a page cannot see where they lead. A page can also not see IP addresses, set the headers of a socket, or read services that do not allow it (CORS). A relay on your server that uses `PluginNetwork` can.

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
| `HPR_AUDIO_PLAY channel, audio` | Plays a sound file given as Base64 once on a channel from 1 to 10, for example speech from a service. What cannot be played stays silent |
| `HPR_PRINT_STREAM text` | Prints text that later pieces continue in the same line, wrapped like any other line. It ends with `HPR_PRINT_STREAM_END` or when something else is printed. Its text never becomes a button |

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
