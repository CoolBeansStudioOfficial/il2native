# il2wasm

A compiler from a .NET project's IL to one core WebAssembly module, with no garbage collector and no .NET runtime
(formerly cs2wasm). The design is [docs/SPEC.md](docs/SPEC.md); the front end's map is
[docs/IL-FRONTEND.md](docs/IL-FRONTEND.md), the memory model [docs/MEMORY-IR.md](docs/MEMORY-IR.md).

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
| `tools` | The NetWasm suite (`netwasm-suite.mjs`), measurements against NativeAOT-LLVM (`bench.mjs`, `frames.mjs`), self-hosting (`selfhost-il.mjs`), determinism (`determinism.sh`). Each file's header says how to run it. |

## Use

```bash
dotnet build il2wasm.sln -c Release
node tools/build-corelib.mjs
```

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
tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests          # all; a name or prefix runs fewer (f161, cycles, threads, plugins)
IL2WASM_IL_CHECKED=1 tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests
```

## Requirements

.NET SDK 11, Node 24 (WASM exception handling with `exnref`, shared memory). The framework build fetches dotnet/runtime's
sources at `v11.0.0` with `git` into `%LOCALAPPDATA%/il2wasm` (or `IL2WASM_CACHE`) and the browser-wasm runtime pack
through NuGet. The measurements against NativeAOT need the Emscripten SDK (`EMSDK`).

Licence: MIT (`LICENSE`); the projects whose sources are built in are listed in `THIRD-PARTY-NOTICES.md`.
