# il2wasm

A compiler from a .NET project's IL to one core WebAssembly module, with no garbage collector and no .NET runtime.

**New here? Read [docs/STATUS.md](docs/STATUS.md) first**: what works, what is open, how to build and check, the
owner's rules and the code map. The design is [docs/SPEC.md](docs/SPEC.md); the other documents are listed in
[docs/README.md](docs/README.md).

This repository was cs2wasm, a compiler from C# source. That compiler is retired for good: do not revive it or add a
second front end (docs/STATUS.md, "The retired compiler"; `tools/retired-check.mjs` enforces it in CI).

## Layout

| Path | What |
|---|---|
| `src/Il2Wasm/IL` | The compiler: NativeAOT's type system (`TypeSystem/`), the IL importer to the SSA IR (`Ir/`), reachability (`Reach/`), the memory model (`Memory/`), lowering (`Lower/`), plugins (`Plugins/`). `Il2WasmCompiler.Compile(CompileOptions)` is the in-process API: module bytes, diagnostics, source map, the files a host needs beside the module. |
| `src/Il2Wasm/Wasm` | The back end: WASM instructions, their passes, the encoder and validator. |
| `src/Il2Wasm/Upstream` | il2wasm's own part of the core library (the runtime boundary: memory, counting, groups, exceptions, threads, host imports), built with dotnet/runtime's sources into the framework by `tools/BuildCoreLib`. |
| `src/Il2Wasm.Cli` | `il2wasm`, the command line: builds a project (or takes an assembly) and calls the API. |
| `build/Il2Wasm.targets` | `dotnet publish -p:Il2WasmPublish=true` for a project that imports it. |
| `host` | The reference host in JavaScript: `engine.mjs` (the `il2wasm.*` imports), `run.mjs` (runs a module in Node), `natives.mjs` (native libraries and package host imports), `web/` (the browser). |
| `tests/Il2Wasm.IL.Tests` | The test runner: programs run under .NET (the oracle) and through il2wasm, shipped and checked, with a heap check at exit. |
| `tests/Packages` | Projects with NuGet packages, a native library and package host imports (`tools/packages.mjs`, `tools/host-imports-check.mjs`). |
| `tests/Godot`, `tests/Conformance` | The Godot proofs; the old suite's programs, still to be ported into the IL tests (`tests/Conformance/README.md`). |
| `tools` | The NetWasm suite (`netwasm-suite.mjs`), measurements against NativeAOT-LLVM (`bench.mjs`, `frames.mjs`), self-hosting (`selfhost-il.mjs`), determinism (`determinism.sh`). Each file's header says how to run it. |

## Quick start

Needs .NET SDK 11, Node 24 and git (see Requirements). From a fresh clone:

```bash
dotnet build il2wasm.sln -c Release
```

```bash
node tools/build-corelib.mjs
```

The second step fetches dotnet/runtime's sources (a sparse clone, once) and the browser-wasm runtime pack, and builds
the framework into `artifacts/framework` (about a minute after the fetch). Then one test program, under .NET and
il2wasm, outputs compared and the heap checked at exit:

```bash
tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests 01_
```

It ends with `2 passed, 0 failed`. If the SDK is not in the system location (for example installed by
`dotnet-install.sh` into `~/.dotnet`), set `DOTNET_ROOT` to it first: the test runner and `il2wasm` are apphosts.

## Use

```bash
src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm path/to/project -o out/app.wasm
node host/run.mjs out/app.wasm
```

The command line builds the project (`dotnet build`, NuGet restore included) and compiles its output; an assembly may
be given instead. The source map is written beside the module (`app.wasm.map`). Diagnostics are MSBuild's form:
`file(line,col): warning IL2W1001: ...`. Options: `il2wasm` with no arguments lists them.

An export is a static method marked `[UnmanagedCallersOnly(EntryPoint = "name")]`. A package gives code something of
its host with `[DllImport("module"), WasmImportLinkage]` P/Invokes and a `module.imports.mjs` beside its assembly
(docs/PACKAGES.md). The host creates the shared memory (`env.memory`), supplies the imports, calls the start export,
then the module's exports.

## Tests

```bash
tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests          # all but cycles and threads; a name or prefix runs fewer (f161, plugins)
tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests cycles   # (and threads): by name only
IL2WASM_IL_CHECKED=1 tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests
```

## Requirements

.NET SDK 11, Node 24 (WASM exception handling with `exnref`, shared memory). The framework build fetches dotnet/runtime's
sources at `v11.0.0` with `git` into `%LOCALAPPDATA%/il2wasm` (`~/.local/share/il2wasm` on Linux; or `IL2WASM_CACHE`) and the browser-wasm runtime pack
through NuGet. The measurements against NativeAOT need the Emscripten SDK (`EMSDK`).

Licence: MIT (`LICENSE`); the projects whose sources are built in are listed in `THIRD-PARTY-NOTICES.md`.
