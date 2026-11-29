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
