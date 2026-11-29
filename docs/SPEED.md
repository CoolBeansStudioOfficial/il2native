# Speed against NativeAOT-LLVM's WebAssembly build (claude/speed, from 2026-11-28)

SPEC 1: anything il2wasm compiles is faster than the same program under NativeAOT, measured against NativeAOT-LLVM's
WebAssembly build in the same engine, with no frame spikes. This file keeps every kernel's and scene's figures,
before and after each change of the speed work.

## How it is measured

- `tools/bench.mjs` and `tools/frames.mjs` now build il2wasm's side with the **IL front end** (tools/il-build.mjs:
  the sources plus a Main as one .cs, Roslyn to IL, then the IL tests' `framework` mode against a framework built by
  tools/build-corelib.mjs). Until 87a75e2 they built with the old C#-source front end, so their figures said nothing
  about the IL front end. frames builds one module and passes the scene as the program's argument.
- Run on the homelab through its heavy lock (`bash tools/homelab.sh claude/speed bash /c/Users/Levi/hl/speed-run.sh
  <label>`), against the NativeAOT-LLVM builds made on the desk (the homelab has no Emscripten SDK) in
  C:/Users/Levi/hl/speed-s1 (`--aot-dir`); `DOTNET_GCHeapHardLimit=0x200000000` and an 8 GB private-bytes watchdog.
- bench: best of five repetitions in a process, best of 3 runs. frames: 1,000 warm-up frames, 6,000 timed, the
  lowest of 3 runs per statistic, `--js-young 32`. The homelab is shared: another session's job can hold the other
  heavy slot, so NativeAOT's own figures move between runs too (compare ratios from one run).

## Baseline: main 9631e4b (run "base", 2026-11-28)

bench (ms; ratio = il2wasm / NativeAOT-LLVM wasm):

| kernel | NativeAOT | il2wasm | ratio |
|---|---|---|---|
| dictionary | 6.4 | 9.7 | 1.53x |
| word_count | 3.0 | 2.9 | 0.96x |
| strings | 2.8 | 4.2 | 1.48x |
| tree | 10.0 | 29.4 | 2.95x |
| list_sort | 47.2 | 35.9 | 0.76x |
| linq | 25.1 | 20.3 | 0.81x |
| nbody | 1.9 | 2.8 | 1.48x |
| shapes | 1.4 | 1.9 | 1.38x |
| linked_list | 3.5 | 12.6 | 3.62x |
| **geometric mean** | | | **1.46x** |

Peak memory 16.0 MB against 71.3; code 447.2 KB against 1,328.4 KB (+170 KB of JavaScript); build 14.8 s.

frames (ms):

| scene | side | median | p99 | p99.9 | worst | mean | peak MB |
|---|---|---|---|---|---|---|---|
| churn | NativeAOT | 0.063 | 0.128 | 1.580 | 1.758 | 0.078 | 59.3 |
| | il2wasm | 0.164 (2.61x) | 0.265 | 0.755 | **3.914** | 0.180 | 16.0 |
| collections | NativeAOT | 0.008 | 0.041 | 1.442 | 2.227 | 0.012 | 59.3 |
| | il2wasm | 0.012 (1.46x) | 0.160 | 1.006 | 1.177 | 0.018 | 16.0 |
| strings | NativeAOT | 0.015 | 0.051 | 0.260 | 4.548 | 0.018 | 59.3 |
| | il2wasm | 0.026 (1.75x) | 0.049 | **0.332** | 2.530 | 0.027 | 16.0 |
| tree | NativeAOT | 0.045 | 0.098 | 4.432 | 6.868 | 0.065 | 59.3 |
| | il2wasm | **0.695 (15.6x)** | 2.686 | **10.022** | **12.711** | 0.787 | 32.0 |
| bigdrop | NativeAOT | 0.005 | 0.023 | 8.890 | 15.456 | 0.043 | 71.1 |
| | il2wasm | 0.004 (0.81x) | 0.010 | 1.848 | 2.838 | 0.009 | 16.0 |

Mean frame, geometric mean over the five scenes: 1.70x NativeAOT's; medians 2.43x. bigdrop runs (the destroy depth
queue, claude/il-destroy-depth, is on main): S1-BARS' bug 4 is closed.

Since S1-BARS (2026-11-24, 2.69x) claude/il-codegen-speed's struct and box work brought nbody from 14.7x to 1.5x and
list_sort and linq below NativeAOT. tree (1.71x on that branch, now 2.95x) and the frames' tree scene (4.65x then,
15.6x now) went back with the cycle groups' run-time fallback (S2, main 9631e4b): Entity's Parent and Children make
it a cycle group, and the tree kernel pays too.

## The biggest measured cause: the cycle groups' run-time fallback (not this branch's to change)

The same main build with `IL2WASM_NO_GROUPS=1` (cycles leak: measurement only), run "nogroups":

| | main | IL2WASM_NO_GROUPS=1 |
|---|---|---|
| bench geometric mean | 1.46x | 1.21x |
| tree | 2.95x | 1.35x |
| linked_list | 3.62x | 1.60x |
| frames tree, median / p99.9 / worst | 15.6x / 2.26x / 1.85x | 5.28x / 0.42x / 0.88x |
| frames churn, worst frame | 3.914 ms (2.2x) | 0.469 ms (0.11x) |

TreeNode (Left, Right), ListNode (Next) and Entity (Parent and a List<Entity>) are cycle-capable, so they are made
with the arena prefix and their stores go through Rt.ArenaLink/ArenaUnlink. Profiles (V8 --cpu-prof, self time):
the tree kernel spends 12.6% in Rt.JoinOwned, 11.7% in AllocObjectArena, 5.8% ArenaVisit, 5.7% ArenaLinkJoined, 5.3%
ArenaFree; linked_list 12.9% ArenaDestroyPlain, 7.1% LinkMembers, 5.8% ArenaLink, 5.5% ArenaLinkCore, 4.6%
ArenaUnlinkOld (the reversal loop links and unlinks every node); the frames tree scene 8.4% ArenaRelease and 5.0%
ArenaRetain besides the counting. Reported to the coordinator for the groups work (Lower/Groups.cs, Memory/Groups.cs,
StoreKinds): this branch keeps out of those files.
