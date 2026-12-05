# Self-hosting the IL front end (SPEC 10, 13)

il2wasm (`src/Il2Wasm.Cli`, with its compiler assemblies) compiled by itself to WebAssembly, and run on a
program. Its output module is compared with the .NET build's byte for byte (`tools/selfhost-il.mjs`).

## Recipe (the numbers are from a Windows desk machine, 24 cores, one heavy job at a time)

1. `dotnet build -c Release src/Il2Wasm.Cli tools/selfhost-il/Csc`
2. `node tools/build-corelib.mjs` (the framework: `artifacts/framework`; rebuilt whenever
   `Upstream/System.Private.CoreLib` changes, a stale one fails with "CoreLib has no ...")
3. The self-hosted compiler, by the .NET build:

       DOTNET_GCHeapHardLimit=0x300000000  (12 GB: the compiler's own heap on this program)
       il2wasm src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll -o il2wasm.self.wasm --max-pages 65536
       (IL2WASM_FRAMEWORK=artifacts/framework, or --framework)

   - `--max-pages 65536`: the module's largest memory, 4 GiB (the default is 1 GiB, and the compiler's own
     working set on a real program needs more: "OutOfMemoryException" after 25 s with the default).
   - Output: 12.96 MB. Built in 393 to 503 s (633 s on a loaded machine), peak 7.9 to 8.5 GB of private bytes with the
     12 GB heap cap, six rounds (`IL2WASM_MEM_TRACE=1` reports each phase).
   - `IL2WASM_NAMES=1` adds the function names to the module (traps then name the compiler's method); it changes
     the module, not the programs it compiles.
4. Run it (node; the module sees the host's files under one root, `IL2WASM_FS_ROOT`, else the current directory; on
   Windows `IL2WASM_FS_ROOT=C:/` and paths are given without the drive):

       IL2WASM_FS_ROOT=/ node --stack-size=4000 host/run.mjs il2wasm.self.wasm main -- \
           /path/prog.dll -o /path/prog.wasm --framework /path/artifacts/framework

   Do not set `IL2WASM_MEM_TRACE` for this run: the trace reads `Process`, which is not available in the module.
5. The comparison, for several programs at once: `node tools/selfhost-il.mjs --il2wasm il2wasm.self.wasm
   --times a.cs b.cs` (Roslyn builds each DLL, the .NET build and the self-hosted build each make the module, the
   modules must be equal; `--csc il2wasm-csc.wasm` compares Roslyn's own DLL the same way). The programs are plain
   `static int Main`; the conformance programs with `[UnmanagedCallersOnly]` entries are not entry points for csc.

The self-hosted module is run with `IL2WASM_PROCESSORS=1` (tools/selfhost-il.mjs sets it): it has no threads yet, and the back end's
`Parallel.For` over the functions (`WasmModule.EachFunction`) would otherwise ask the host for a thread the module cannot make
(`__thread_entry is not a function`). The passes then run in order, to the same module.

Limits for any of these: the heap cap above, and a timeout and a cap on private bytes (`node tools/watch-run.mjs --gb N
--timeout S -- command...`; the memory cap works on Windows only, elsewhere only the timeout applies).

## Roslyn (the C# compiler) as a second program

`tools/selfhost-il/Csc` is Roslyn's C# compiler as a program (`il2wasm-csc`). `bash tools/selfhost-roslyn.sh [timeout]`
compiles it to `tests/out/roslyn/il2wasm-csc.wasm` under the heap cap, a timeout and a watchdog on private bytes
(`IL2WASM_IL_PHASES=1` and `IL2WASM_IL_ROUNDS_TRACE=1` trace the phases and rounds). It is a heavy job: the module is
about twice the size of il2wasm's, and the build takes several times as long.

- `bash tools/csc-wasm.sh prog.cs [out.dll]` runs that module on one file.
- `bash tools/csc-cmp.sh a.cs b.cs ...` compiles each file by the .NET build and by the module and compares the DLLs.
  They may differ only in the bytes derived from a hash (the PE timestamp, the MVID, the PDB id and checksum) when the
  PDB differs. The PDB records the runtime's version string, which is the framework's CoreLib: the stock pack's
  informational version, set by tools/BuildCoreLib.
- `node tools/selfhost-il.mjs --csc il2wasm-csc.wasm` compares Roslyn's own DLL the same way.

## Known limits

- **The memory of a large compile.** The self-hosted compiler keeps its rounds' objects until it exits. On a program
  that reaches a lot (the f69 leak in docs/STATUS.md: System.Xml.Linq reached) it runs out of the 4 GiB that a wasm32
  memory can have, while the .NET build's live heap on the same program falls at each round. Small programs give the
  same module as the .NET build.
- **Why.** The compiler's rounds and its type system (`EcmaModule`, `MethodDesc` and the rest of the type-system
  library) sit in one cycle group, because they hold a few of the same long-lived objects: `IlContext`, `MetadataReader`
  and `EcmaModule._peReader` (a minimum cut of 3 edges), plus imprecision in the type flow. A base constructor's store
  of a parameter is analysed once for every subclass, so `Exception._innerException` holds every exception type, and the
  elements of `MethodDesc[]` include `ReflectionThunk`, which the compiler makes. Immortal roots (`Memory/Immortals.cs`)
  would take the shared objects out of the search, but they must be provably held to the end of Main, and strict
  liveness refuses that on the CLI's error path, where `Console.Error.WriteLine` runs after the compiler's last use.
  The owner ruled that strict liveness stands.
- **In place and kept**, each with a switch that turns it off for a bisect: one dependent hub per
  `ConditionalWeakTable` instantiation; the delegate model (per-type target and list hubs, `IL2WASM_NO_DELEGATE_MODEL=1`);
  constructor contexts (a field that only constructors store is split by the holder's exact type,
  `IL2WASM_NO_CTOR_INIT=1`); ref-field address sets (`IL2WASM_NO_REF_FIELDS=1`); the reflection and boxing
  `Borrow<object>` rules (`IL2WASM_NO_REFLECT_RULES=1`); immortal roots (`IL2WASM_IMMORTAL_ROOTS=0`).
- **One processor.** The self-hosted module has no threads yet (above).

## Diagnostics

- `IL2WASM_MEM_TRACE=1`: the compiler's phase and memory report (not in the self-hosted run).
- `IL2WASM_NAMES=1`: function names in the module. `node tools/wasm-stack.mjs` and `node tools/selfstack.mjs` show where
  a module that hangs or traps is; `node tools/wasm-sections.mjs` gives its section sizes.
- `IL2WASM_MEMSTATS=1` (set when compiling; the module exports `il2wasm_memstats`, which `host/run.mjs` calls at the
  end): a heap walk at each growth of the memory, and at the end the holders of each `IlCompiler` (`MsRefs`) and each drop check that walked 2,000 members or more (`MsDropNote`).
- The group analysis (`Memory/Groups.cs`): `IL2WASM_GROUPS_MINCUT=1` prints the minimum edge cut between the type system
  and the round, and `IL2WASM_GROUPS_LASTHOPS=1` the last hubs of the paths between them. `IL2WASM_SITE_GROUPS=1` (with
  `IL2WASM_SITE_HEAP=N`, `IL2WASM_SITE_GROUPS_REPORT` and `IL2WASM_SITE_TOKENS_TRACE`) builds an allocation-site graph.
  `IL2WASM_TYPESETS_WHYTOP` names the store that made a field's type set unknown, and `IL2WASM_LOCAL_KEYS=1` tracks
  address-taken frame locals.
