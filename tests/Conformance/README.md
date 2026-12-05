# The old conformance suite (programs only)

233 C# programs written for cs2wasm, the retired C#-source compiler (docs/STATUS.md, "The retired compiler"). Each enters
at an `[UnmanagedCallersOnly(EntryPoint = "main")]` method, and its output under .NET is the expected output (SPEC 12
keeps this suite as an oracle for the IL front
end). `http-server.mjs` is the local echo server the networking programs talk to.

No runner runs this directory today: the runner that did was part of cs2wasm and is gone. 25 of the programs have been
ported into `tests/Il2Wasm.IL.Tests` (CyclePrograms, ThreadPrograms: each says "Ported from tests/Conformance/..."),
and the IL tests' FrameworkPrograms cover much of the rest by feature. Porting the remainder is open work
(docs/STATUS.md, "Open"): copy a program into the right IL test directory with the next free number, make its entry a
plain `static void Main()` (as the ported ones do), and it runs
under .NET and il2wasm and is compared like the others. Do not bring back a runner from git history.

`tests/Load` holds the load and stress variants of some of these programs, and `tests/selfhost/csc` the programs the
self-hosted Roslyn was checked on (tools/selfhost-roslyn.sh, tools/csc-cmp.sh); the same applies to both.
