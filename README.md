# il2wasm

il2wasm compiles a .NET project to one WebAssembly module. It runs with no .NET runtime and no garbage collector.

- **Input:** whatever `dotnet build` produces, including NuGet packages. It compiles IL, not C# source, so any .NET
  language works, and packages compile like your own code.
- **Output:** one core WebAssembly module, a source map beside it, and nothing else to download: no `.dll` files and no
  runtime.
- **Memory:** reference counting decided at compile time. The compiler inserts each retain and release, and frees
  cycles through cycle groups it finds statically (docs/MEMORY-IR.md). Nothing pauses to collect, so there are no GC
  frame spikes. Finalizers run at the last release.
- **Framework:** the core library is dotnet/runtime's own source at v11.0.0, so behaviour is .NET's.
- **Threads:** shared memory and wasm atomics; `Thread`, `Task`, locks and PLINQ work.

> **Status: a source checkout only.** Nothing is published yet: there's no NuGet package, no dotnet tool and no
> `dotnet new` template. You build the compiler and its framework yourself (below). docs/PRODUCT.md lists what is
> missing for an ordinary .NET workflow and the plan to close it.

## What works today

All figures were measured on main and are quoted from [docs/STATUS.md](docs/STATUS.md), "State on main", which gives
each run.

| | |
|---|---|
| Test suites (Linux, 4 cores, 2026-12-06) | 989 programs pass against .NET's own output, shipped and with runtime checks (four large ones compile in up to 6.5 GB and run alone); cycles 362/362; threads 421/421 |
| .NET's own test programs ([NetWasm suite](tools/netwasm-suite.mjs)) | 445 of 470 stable cases pass |
| Speed vs NativeAOT-LLVM's WebAssembly build (`tools/bench.mjs`, 2026-12-05) | geometric mean 1.02x the time; peak memory 16.0 MB vs 71.3 MB; size 500.5 KB vs 1328.4 KB plus 170 KB of JavaScript |
| Frame times (`tools/frames.mjs`, same run) | worst frames 0.16x to 0.83x NativeAOT's: no spikes |
| Self-hosting | **Broken on main since 2026-12-06 (batch b2, 0f15c3dd):** il2wasm still compiles itself, but the self-hosted compiler hangs on hello; a bisect is running (docs/STATUS.md, open item 10). Before b2, its output matched the .NET build byte for byte (docs/SELFHOST-IL.md) |
| Self-hosted compiler's speed | the self-hosted compiler runs 22-25x slower than NativeAOT-LLVM's WebAssembly build of it, with 3-4x the memory |
| Determinism | the same module bytes on every run and machine (`tools/determinism.sh`) |

Beyond the numbers:

- stack traces in .NET's format, with file and line;
- MSBuild-format diagnostics with stable ids (IL2W1xxx–4xxx);
- `[WasmImportLinkage]` imports and `[UnmanagedCallersOnly]` exports;
- packages with native libraries and host imports (docs/PACKAGES.md);
- compiler plugins (docs/PLUGINS.md);
- a browser host and a Node host (host/README.md).

Open gaps, from docs/PRODUCT.md:

- no published package;
- the framework builds on your machine;
- no browser publish folder or loader;
- no `dotnet run` or watch;
- no breakpoints;
- CI on Windows only;
- large programs take minutes and up to 8 GB to compile.

## Try it

You need the .NET SDK 11 and Node 24 (for WebAssembly exception handling with `exnref`, and shared memory).
Building the framework fetches dotnet/runtime's source at `v11.0.0` with `git`, into `%LOCALAPPDATA%/il2wasm`
(`~/.local/share/il2wasm` on Linux) or `IL2WASM_CACHE`. If the SDK is not in the system location (for example
installed by `dotnet-install.sh` into `~/.dotnet`), set `DOTNET_ROOT` to it first: the test runner and `il2wasm` are
apphosts.

```bash
dotnet build il2wasm.sln -c Release
node tools/build-corelib.mjs
```

One test program, run under .NET and il2wasm with the outputs compared and the heap checked at exit, ends with
`2 passed, 0 failed`:

```bash
tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests 01_
```

A program:

```csharp
// Program.cs, in a console project (dotnet new console)
using System.Runtime.InteropServices;

static class Program
{
    static int Main()
    {
        var words = new List<string> { "il2wasm", "compiles", "IL" };
        Console.WriteLine(string.Join(' ', words.OrderBy(w => w.Length)));
        return 0;
    }

    // an export the host can call by name: add
    [UnmanagedCallersOnly(EntryPoint = "add")]
    static int Add(int a, int b) => a + b;
}
```

```bash
src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm path/to/project -o out/app.wasm
node host/run.mjs out/app.wasm
```

`il2wasm` builds the project (`dotnet build`, NuGet restore included) and compiles its output. You can also give it an
assembly. Run `il2wasm` with no arguments to list its options. To publish from MSBuild instead, import
`build/Il2Wasm.targets` and run `dotnet publish -p:Il2WasmPublish=true`.

- The source map is written beside the module (`app.wasm.map`).
- Diagnostics use MSBuild's form: `file(line,col): warning IL2W1001: ...`.
- To embed a module in another host: create the memory the module imports (`env.memory`), supply the `il2wasm.*`
  imports (`host/engine.mjs` lists them), call the start export, then the module's exports. host/README.md covers
  Node, the browser, a page's main thread and threads.

[docs/GETTING-STARTED.md](docs/GETTING-STARTED.md) goes step by step from a fresh clone to hello and a small project (a class library, a NuGet package).

## Documentation

| | |
|---|---|
| [docs/GETTING-STARTED.md](docs/GETTING-STARTED.md) | from a fresh clone to hello and a small project, step by step |
| [docs/PRODUCT.md](docs/PRODUCT.md) | where a new user stands, what users expect, the product plan |
| [docs/PACKAGES.md](docs/PACKAGES.md), [docs/PLUGINS.md](docs/PLUGINS.md), [docs/WEB-BINDINGS.md](docs/WEB-BINDINGS.md) | packages and host imports, compiler plugins, Web API bindings |
| [docs/MEMORY-IR.md](docs/MEMORY-IR.md) | how memory works: counts decided at compile time, cycle groups |
| [docs/SPEC.md](docs/SPEC.md) | the design and its goals |
| [docs/README.md](docs/README.md) | every other document |

## Contributing

Start with [docs/STATUS.md](docs/STATUS.md), the contributor handoff: what is open, how to build and check, the
owner's rules and the code map. The work now runs in shifts (docs/PLAN.md). Agents follow docs/AGENTS.md.

| Path | What |
|---|---|
| `src/Il2Wasm/IL` | The compiler: NativeAOT's type system, the IL importer to an SSA IR, reachability, the memory model, lowering, plugins. `Il2WasmCompiler.Compile(CompileOptions)` is the in-process API. |
| `src/Il2Wasm/Wasm` | The back end: WebAssembly instructions, passes, the encoder and validator. |
| `src/Il2Wasm/Upstream` | il2wasm's part of the core library (memory, counting, groups, exceptions, threads, host imports), built with dotnet/runtime's sources by `tools/BuildCoreLib`. |
| `src/Il2Wasm.Cli` | The `il2wasm` command line. |
| `host` | The JavaScript hosts: Node (`run.mjs`), the browser (`web/`), Godot. |
| `tests/Il2Wasm.IL.Tests` | The test runner: each program runs under .NET (the oracle) and through il2wasm, shipped and checked, with a heap check at exit. |
| `tools` | The NetWasm suite, measurements against NativeAOT-LLVM, self-hosting, determinism. Each file's header says how to run it. |

```bash
tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests          # all but cycles and threads; a name or prefix runs fewer
tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests cycles   # and threads: by name only
IL2WASM_IL_CHECKED=1 tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests
```

This repository was cs2wasm, a compiler from C# source. That compiler is retired for good: don't revive it or add a
second front end (`tools/retired-check.mjs` enforces this in CI).

Licence: MIT (`LICENSE`). The projects whose sources are built in are listed in `THIRD-PARTY-NOTICES.md`.
