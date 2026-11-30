# Self-hosting the IL front end (SPEC 10, 13)

il2wasm-il (`src/Il2Wasm.IL.Cli`, with its compiler assemblies) compiled by itself to WebAssembly, and run on a
program. Its output module is compared with the .NET build's byte for byte (`tools/selfhost-il.mjs`).

## Recipe (Windows, Git Bash; the numbers are from the desk machine, 24 cores, one heavy job at a time)

1. `dotnet build -c Release src/Il2Wasm.IL.Cli tools/selfhost-il/Csc`
2. `node tools/build-corelib.mjs` (the framework: `artifacts/framework`; rebuilt whenever
   `Upstream/System.Private.CoreLib` changes, a stale one fails with "CoreLib has no ...")
3. The self-hosted compiler, by the .NET build:

       DOTNET_GCHeapHardLimit=0x300000000  (12 GB: the compiler's own heap on this program)
       il2wasm-il src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll -o il2wasm-il.self.wasm --max-pages 65536
       (IL2WASM_FRAMEWORK=artifacts/framework, or --framework)

   - `--max-pages 65536`: the module's largest memory, 4 GiB (the default is 1 GiB, and the compiler's own
     working set on a real program needs more: "OutOfMemoryException" after 25 s with the default).
   - Output: 12.96 MB. Built in 393 to 503 s (633 s on a loaded machine), peak 7.9 to 8.5 GB of private bytes with the
     12 GB heap cap, six rounds (`IL2WASM_MEM_TRACE=1` reports each phase).
   - `IL2WASM_NAMES=1` adds the function names to the module (traps then name the compiler's method); it changes
     the module, not the programs it compiles.
4. Run it (node; the module sees the host's files under one root, `IL2WASM_FS_ROOT=C:/`, so paths are given without the
   drive):

       IL2WASM_FS_ROOT=C:/ node --stack-size=4000 host/run.mjs il2wasm-il.self.wasm main -- \
           /path/prog.dll -o /path/prog.wasm --framework /path/artifacts/framework

   Do not set `IL2WASM_MEM_TRACE` for this run: the trace reads `Process`, which is not available in the module.
5. The comparison, for several programs at once: `node tools/selfhost-il.mjs --il2wasm il2wasm-il.self.wasm
   --times a.cs b.cs` (Roslyn builds each DLL, the .NET build and the self-hosted build each make the module, the
   modules must be equal; `--csc il2wasm-csc.wasm` compares Roslyn's own DLL the same way). The programs are plain
   `static int Main`; the conformance programs with `[UnmanagedCallersOnly]` entries are not entry points for csc.

The self-hosted module is run with `IL2WASM_PROCESSORS=1` (tools/selfhost-il.mjs sets it): it has no threads yet, and the back end's
`Parallel.For` over the functions (`WasmModule.EachFunction`) would otherwise ask the host for a thread the module cannot make
(`__thread_entry is not a function`). The passes then run in order, to the same module.

Limits for any of these on the desk: the heap cap above, a timeout, a watchdog on private bytes, and the heavy-job lock
(`bash tests/out/heavy.sh`).

## Measured

| program | .NET build | self-hosted | same module |
|---|---|---|---|
| hello world (237,876 B) | 6.5 s | 40.3 s, 0.56 GB | yes |
| f01 generic virtual (383,578 B) | 10.9 s | 71.8 s | yes |
| f10, f16, f22 (239,655 / 297,131 / 246,287 B) | 7.5 to 9.1 s | 45.7 to 53.7 s | yes |
| f30 loop phi root (247,366 B) | - | 60 s, 0.54 GB | yes |
| XName, XNamespace, XElement (722,761 B) | - | 161 s, 1.2 GB | yes |
| f69, System.Xml.Linq reached (native 56 s, 1.5 GB) | 56.5 s | OutOfMemory at 785 s: the 4 GiB of a wasm32 memory | no |

## Found on the way

- A module's declared memory maximum (`--max-pages`).
- The weak-target idiom (docs/IDIOMS.md): System.Xml.Linq's `XNamespace` read its own weakly held object back in a
  loop; under counting the object was gone, and the compiler's ILLink-substitutions XML load (`XDocument.Load`) ran
  into freed objects (a dispatch on a type id 0, shown as `unreachable` in `Decoder.Convert`).

## Round 3 (2026-11-29): Roslyn built, the Defer bug, the round leak

**Roslyn (tools/selfhost-roslyn.sh, tools/hl-detach.sh, homelab).** il2wasm-csc compiles to a 27.4 MB module (41.7 MB with
names) in 2,241 s (1,964 s on a quiet machine), peak 10.65 GB private (8.7 GB without the first round's extra), nine rounds,
133,728 to 118,090 methods. Per round (seconds): reach 42-53, type sets 13-15, groups 5-6, signatures 5-7, lower 132-184 (lower
is 65% of the build, reach 19%, type sets 5.5%); generate late 62, encode 44. NativeAOT-LLVM builds the same compiler in
80 s and 8.7 GB. The module compiles 20 small programs (LINQ, records, patterns, iterators, async, try/when, generics,
tuples, formatting; tools/csc-cmp.sh) to the .NET build's DLL, byte for byte except the bytes derived from the PDB hash;
the PDB differed only by CoreLib's informational version, now the stock pack's (tools/BuildCoreLib).

**Rt.Defer (found by Roslyn's `new[]{1.5,2}.Sum(s => s*2)`, and the self-hosted compiler's hang under S2's defaults).** Defer took
its queue slot, then ran FinPrepare, whose Retain can end another group's destruction (S2's drop check): that destruction was
deferred into the same slot, or grew the queue under the held pointer. The entry was overwritten: RunDeferredDestroys spun in
Rt.FinNext (a list that never ends) or read a garbage entry ("memory access out of bounds"). Fixed: FinPrepare first. Found with
the inspector stack of the spinning module (tools/wasm-stack.mjs, a names build) and the checked build's ring of the last 32
deferrals (entry address, read back). Main's cd7e24ad and de794b2d hang the self-hosted compiler on hello without it
(tools/selfhost-bisect.sh is the gate: 142 s with the fix, module byte-identical to the .NET build's).

**The round leak (SPEC 4.3, the self-hosted compiler's memory).** tools/selfhost-hello2.sh (phase level 2 names the tracked
objects still alive at each mark): every round's IlCompiler and signatures object (c0..c7, s0..s7) stay alive to the end, on
hello (heap in use 52 MB at r0, 259 MB at r7) and on f69 (1,156 MB after r1's reach, +410 MB a round, 4 GiB at r7: OOM at 2,149 s;
the .NET build's live heap on f69 falls at each round, 136-340 MB). Before S2 the same (a3f2565b: 59 to 529 MB on hello). MEMSTATS
at the end of hello (MsRefs): all eight IlCompiler objects are members of ONE arena (identical record words, 290 outside
references in all; seven with count -2: no outside reference). Rounds merge into one arena through the objects they carry over
(`_dispatchDefs`, `_impl`, RoundFacts.Previous and what Close() keeps of the old round's dictionaries, the import cache, the pure
calls' memo) and because the group analysis puts nearly all of the compiler's types in one component. Switching off the three
switchable shares (IL2WASM_NO_SHARED_IMPL, NO_IMPORT_CACHE, NO_SHARED_PURE) changes nothing; clearing the old round's function
tables at Advance (an experiment, not landed) changes the heap 259 to 251 MB. The drop check (S2) on the round's solver closure
(`Solver+<>c__DisplayClass49_0`) walks 70,173 to 109,222 members and fails each time with 8,693 to 17,429 references from outside
the walked set and 5 to 7 held members (PlanContext: 2,034 to 3,358 walked, 720 to 1,276 outside). Classification: (b), one
large cycle group; not a counted leak (every holder found is a member of the same arena), not fragmentation (small blocks
held free 34 MB of 2.9 GB at the OOM). The type histogram at the f69 OOM (31.2 M objects, 15.9 M members, 970 k arenas):
Wasm.Instr[] 142 k arrays 800 MB, Ir.Node 2.87 M 336 MB, Node[] 2.56 M 175 MB, List<Node> 1.3 M, List<Block> 1.26 M, strings
594 k 95 MB. MEMSTATS' heap walk (tools/selfhost-memstats.sh, IL2WASM_MEMSTATS=1) printed at each doubling of the memory
works in threaded builds since the Defer fix; its end report names the holders of every IlCompiler (MsRefs) and each drop
check that walked 2,000 members or more (MsDropNote).

**Size of the self-hosted module.** 13.79 MB at 456b8a70, 13.99 MB at 77c2b0df (preinit merge), 13.5 MB at cd7e24ad, 17.3 MB at
the branch tip's own build and 20.1-20.3 MB at de794b2d / tip + main (code 10.9 MB and data 2.1 MB at 456b8a70: tools/selfhost-size.sh,
tools/wasm-sections.mjs); the commits between 77c2b0df and de794b2d are not bisected yet.
