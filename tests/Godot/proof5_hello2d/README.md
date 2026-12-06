# Proof 5: hello2d, a stock Godot 4.7.2 .NET game compiled by il2wasm, played in the engine's web export

SPEC section 13, proof 5. The game is an ordinary Godot .NET project (this folder: `project.godot`, `main.tscn`,
`Character.cs`, `Hud.cs`, `Proof5.csproj` on `Godot.NET.Sdk/4.7.2`), made for the unmodified editor. Its C# is
compiled by il2wasm from the project as `dotnet build` builds it (the game assembly, stock GodotSharp from NuGet, Godot's
source generators), and the module is played in stock Godot 4.7.2's web export template through a JavaScript bridge.
The oracle is the same project run by the stock .NET editor: the engine-call log of a fixed input must be the same,
line for line.

**State (2026-12-05, work/proof5, IL front end): met for the module built by the .NET-hosted il2wasm.** In a Linux
container (4 cores, Node 24.23, Chromium 158 headless), with the editor and the template downloaded from Godot's
release and checked: the game played in the stock web template gives the oracle's log, 1,667 lines, and with the key
that throws 1,669. **Not met:** the build in the browser (the retired front end's self-hosted toolchain did it in 2026-11;
the IL front end has no browser toolchain yet), and the speed comparison with NativeAOT (see "What is still missing").

## Run it

One command does everything (CI-friendly: it exits non-zero if any step fails):

```bash
node tools/proof5.mjs ci            # add --oracle to also run stock Godot and compare its logs with the committed ones
```

Requirements: .NET SDK 11, Node 24, `dotnet build il2wasm.sln -c Release` and `node tools/build-corelib.mjs` done,
`unzip`, network access to github.com, and Chrome/Chromium (found under `/opt/pw-browsers`, the usual install paths, or
`IL2WASM_BROWSER`). The steps it runs, each also a command:

| Step | Command | What it does |
|---|---|---|
| stock engine | `node tools/proof5.mjs fetch` | downloads `Godot_v4.7.2-stable_mono_linux_x86_64.zip` (or `_win64`) from github.com/godotengine/godot release 4.7.2-stable, checks it against the release's `SHA512-SUMS.txt`, unpacks it into the cache (`$IL2WASM_CACHE` or `~/.local/share/il2wasm`, `godot-4.7.2/editor`); takes `templates/web_nothreads_release.zip` out of `Godot_v4.7.2-stable_export_templates.tpz` by HTTP range requests (the archive is 1.2 GB), checks it against the archive's CRC-32 and installs it where the editor keeps templates (`~/.local/share/godot/export_templates/4.7.2.stable.mono`); writes `extension_api.json` (`--dump-extension-api`) |
| oracle | `node tools/proof5.mjs oracle [dir]` | `dotnet build -c Debug`, then the stock editor runs the project headless (`--headless --fixed-fps 60 -- --proof5-drive [--proof5-panic]`) with `Oracle/CallLog.cs` logging: `oracle-calls.txt`, `oracle-calls-panic.txt` |
| compile + export | `node tools/proof5.mjs web [--module m.wasm]` | `il2wasm Proof5.csproj -p:Il2WasmGame=true -o tests/out/proof5/game-net.wasm` (about 5 to 6 minutes here), `tools/GodotAbi` on the build's GodotSharp.dll; the project's web variant exported by the stock editor (`--export-pack Web`) with the stock template's files beside the pack; the page and the browser host: `tests/out/proof5/site` |
| replayed engine | `node tools/proof5.mjs stub [--panic] [--module m.wasm]` | the module in Node on the bridge, each engine call answered from the oracle's log (checks the scripts, not an engine) |
| the real engine | `node tools/proof5.mjs check [--panic] [--module m.wasm] [--play shot.png]` | serves the site, opens it in headless Chromium, the stock engine plays the scene with the fixed input, the page's engine-call log is compared with the oracle's; reports the scripts' time per frame |
| by hand | `node tools/proof5.mjs serve`, then `?module=game.wasm` (keyboard) or `?module=game.wasm&drive=1` | the page compares the log itself and says so in its status line |

## Results (2026-12-05, this container)

| Check | Result |
|---|---|
| stock editor and template | editor zip SHA-512 equal to the release's; `web_nothreads_release.zip` 10,245,903 bytes, CRC-32 equal to the archive's; the page's engine reports `v4.7.2.stable.official.ed1daf0bf` (`index.wasm` 39,514,754 bytes) |
| oracle on Linux | `oracle-calls.txt` (1,667 lines) and `oracle-calls-panic.txt` (1,669) byte for byte the committed ones, which were recorded on Windows |
| the game's module | 24,435,379 to 24,435,382 bytes (the SDK writes the git commit into the game assembly's version: a commit between builds changes it), compiled in 5 min 15 s to 6 min 3 s (4 cores) |
| `stub`, `stub --panic` | pass: 1,667 and 1,669 lines equal (1,666 and 1,667 engine calls); 0.65 s for the 170 frames |
| `check`, `check --panic` (stock web template, headless Chromium) | pass: 1,667 and 1,669 lines equal; 1,673 round trips to the engine |
| the scripts' time per frame (`check`, 169 frames, two runs) | mean 0.77 to 0.88 ms, median 0.64 to 0.71, p99 2.7 to 4.7, worst 6.4 to 6.7 (frame 0); the module and the bridge's JavaScript alone (less the engine's answers): mean 0.39 to 0.43, median 0.34 to 0.37, worst 3.0 to 3.4 ms |
| the same, `check --panic` | mean 1.33 ms, median 0.77, p99 5.9, **worst 74.7 ms**: the frame whose script throws (the exception's stack trace, with file and line, is made then) |
| `node tools/proof5.mjs ci --oracle` | all seven steps pass (fetch, oracle equal to the committed logs, web, stub, stub --panic, check, check --panic) |

## How the module meets the engine

Stock Godot starts a NativeAOT game through the export `godotsharp_game_main_init`, which Godot's source generator
(`GodotPluginsInitializerGenerator`) writes into the game assembly as `[UnmanagedCallersOnly(EntryPoint = ...)]`. il2wasm
exports it like any such method, and the bridge plays the engine's part of `modules/mono/mono_gd/gd_mono.cpp`:

1. The module (no `Main`) exports its function table, with no greatest size, and the heap pair
   `il2wasm_native_alloc`/`il2wasm_native_free` (the compiler does this for every module with no Main: docs/PACKAGES.md).
2. `host/table.mjs` puts the bridge's JavaScript functions into that table, each wrapped by a generated module that
   gives it the exact wasm type a call through stock `NativeFuncs.UnmanagedCallbacks` expects. `tools/GodotAbi` reads
   the two tables (`UnmanagedCallbacks`, `Godot.Bridge.ManagedCallbacks`) from stock GodotSharp.dll's metadata: field
   order and il2wasm's wasm type of each function pointer (`tests/out/proof5/godot-abi.json`).
3. `godotsharp_game_main_init(0, &managedCallbacks, table, size)`: stock GodotSharp checks the size, keeps the table,
   fills in ManagedCallbacks (function-table indices the bridge calls) and looks up the game's scripts. Then
   `GD_OnCoreApiAssemblyLoaded(debug)` (debug as the oracle's editor run has it), the frame callback once a frame,
   `DisposablesTracker_OnGodotShuttingDown` at exit.

Stock GodotSharp makes script instances by reflection (`ScriptManagerBridge.CreateManagedForGodotObjectScriptInstance`).
Stock Godot's NativeAOT targets root the game assembly for that (`TrimmerRootAssembly`); the project says the same to
il2wasm with `<Il2WasmKeepMetadata>Proof5</Il2WasmKeepMetadata>` (SPEC 6.6). `-p:Il2WasmGame=true` leaves the oracle's
logger (`Oracle/`) out of the module's build: the module's host writes the same log.

`host/godot-bridge.mjs` implements the engine's functions for an engine outside the module's address space: strings,
string names and node paths live on the module's side; objects (numbers the engine side hands out), method calls,
singletons and printing go to a backend:

- `host/godot-replay.mjs`: no engine; each call must be the oracle's next line and is answered with its result.
- `host/web/godot-web.mjs`: the real engine in the page. A ptrcall becomes a call of a GDScript callback
  (`JavaScriptBridge.create_callback`) in the autoload `host/web/godot/il2wasm_bridge.gd`, which does `Object.callv`
  and hands the result back through `il2wasmEngine.ret(...)`. The other way, `il2wasm_node.gd` stands on each node
  where a C# script stood (the C# script's path and the scene's values of its properties in the node's metadata) and
  passes `_ready`, `_process` and `_physics_process` to the module. All synchronous on the page's thread (the template
  without threads).

Carried: `bool`, `int`, `float`, `String`, `StringName`, `NodePath`, objects, enums, `Vector2`, `Vector2i`, `Color`,
`Rect2`. Any other type, and every engine function the game does not reach (variants, arrays, dictionaries, callables,
signals, the vararg `method_bind_call`), stops with an error naming it.

The stock editor with .NET refuses a web export ("Exporting to Web is currently not supported in Godot 4 when using
C#/.NET"), so `web` has it write the pack (`--export-pack`) and puts the stock template's files beside it. At exit the
stock template prints `ERROR: Pages in use exist at exit in PagedAllocator: N16WorkerThreadPool5GroupE`: the template's
own message on `quit()` in the build without threads, after the last engine call.

## The game and the comparison

`Character.cs` and `Hud.cs` are Bazoodle's `samples/hello2d` against Godot's own C# API: a `CharacterBody2D` that runs
and jumps by the project's input actions, and a `Label` that reads the other script's instance through its node.
`driver.gd` (an autoload, the same file on the desktop and in the web export) is the fixed input: it presses the actions
at fixed physics ticks and quits at tick 170; both runs use `--fixed-fps 60`. With `--proof5-panic` it also presses the
key that makes `Character` throw.

`Oracle/CallLog.cs` wraps stock GodotSharp's ptrcall, method-bind lookup and print. A log line is one engine call with
its arguments and result (so `move_and_slide`'s result, the positions the physics gives and the HUD's text are in it),
or one `GD.Print`. One line is compared loosely (`comparable()` in `host/godot-bridge.mjs`):
`ProjectSettings.localize_path(...)`, whose argument is the path stock GodotSharp's `ExceptionUtils.cs` had on Godot's
build machine (panic log only).

## What is still missing for a full proof

- **The build in the browser** (SPEC: "built in the browser"). The retired front end's self-hosted compiler built the
  game's sources in the page (met 2026-11-21, git history before 2026-12-04: `check/toolchain.mjs`, `check/web.mjs`'s
  toolchain part). The IL front end compiles a project's assemblies, so the page would need `dotnet build` (MSBuild,
  Roslyn and Godot's generators) in the browser, then il2wasm self-hosted (docs/SELFHOST-IL.md). Neither exists here.
- **Speed against NativeAOT.** Godot 4 .NET cannot export to the web, so there is no NativeAOT-LLVM build of this game to
  compare with; the frame times above are il2wasm's alone, and most of a frame's script time is the bridge (each engine
  call crosses JavaScript and GDScript, far from SPEC 7.6's 3 to 5 ns). A fair comparison would put both builds behind
  the same bridge, or both in one engine build with a native call path.
- **A frame spike when a script throws**: 74.7 ms for the frame of the panic key (building the stack trace text the
  engine's error report gets). Not looked into: how much is the first read of the module's debug sections.
- **Error output differs from .NET's** (not in the compared log, which has the engine calls and prints): in the panic
  run the module's stack trace gives `List.get_Item` the caller's file and line (`Character.cs:line 78`, .NET: no file),
  has no file and line for GodotSharp's frames (.NET reads GodotSharp.pdb), and `GD.PushError`'s caller comes out as
  `at:  (...ExceptionUtils.cs:0)` where stock prints `at: void Godot.NativeInterop.ExceptionUtils.LogException(System.Exception) (...:113)`
  (`StackFrame.GetMethod()`/`GetFileLineNumber()` on that frame). Stock's "C# backtrace" lines come from the editor's
  debug build.
- **Size and build time**: the module is 24.4 MB (the retired front end's was 3.4 MB): keeping the game assembly's
  metadata and GodotSharp's reflection (the IL2W2001 warnings) keep a large part of GodotSharp. Not yet looked into.
- An exception escaping a ManagedCallbacks function (an `[UnmanagedCallersOnly]` method called through its function
  pointer) would cross into the host as a wasm exception; .NET would end the process. Stock GodotSharp catches in every
  callback, so the game does not reach it.
- Played by the keyboard (`check --play`) was not run in this container.

## Files

- `Character.cs`, `Hud.cs`, `main.tscn`, `project.godot`, `driver.gd`, `Proof5.csproj`, `Oracle/`: the Godot project.
- `oracle-calls.txt`, `oracle-calls-panic.txt`: stock Godot's logs.
- `check/`: the steps of `tools/proof5.mjs` (`fetch.mjs`, `stub.mjs`, `web.mjs`, `browser.mjs`, `common.mjs`); `self.mjs`,
  `trace-fs.mjs`, `raise-memory.mjs` are the retired toolchain's helpers.
- `web/`: the page. `repro/`: programs of the retired toolchain's gaps. `toolchain/Common.Constants.cs`: what Godot's
  build writes beside its source generators (compiled into the project too).
- `tools/GodotAbi`, `host/table.mjs`, `host/godot-bridge.mjs`, `host/godot-replay.mjs`, `host/web/godot-web.mjs`,
  `host/web/godot/*.gd`: the boundary.

Environment: `IL2WASM_GODOT_EDITOR` (the stock editor), `IL2WASM_GODOT_TEMPLATES` (the templates' directory),
`IL2WASM_GODOT_WEB_TEMPLATE` (another web template archive), `IL2WASM_CACHE`, `IL2WASM_BROWSER`.
