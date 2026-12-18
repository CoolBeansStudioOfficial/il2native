# IL2Native rewrite milestones

**Snapshot taken 17 December 2026** on `codex/rewrite` at `8e968011`.

The rewrite is working toward **Milestone 3, practical language coverage**.
Work on reference lifetimes has also begun under Milestone 4. These six
milestones describe what the compiler can do. The [V1 implementation gates](V1-GATES.md)
give more detailed acceptance criteria under the [specification](../SPEC.md).

| # | Milestone | Agreed deliverable | Status at this snapshot |
|---|---|---|---|
| 1 | Execution foundation | Run one shared functional implementation correctly on scalar and GPU executors. | Core architecture demonstrated |
| 2 | First working compiler | Compile a meaningful C# program into an independently executable WASM artifact entirely through the rewritten architecture. | Achieved within the supported subset |
| 3 | Practical language coverage | Compile substantial real-world C# programs using generics, exceptions, collections and standard library functionality. | In progress |
| 4 | Memory model | Deliver the compile-time memory management system with its required correctness guarantees. | Foundations underway |
| 5 | Extensibility | Demonstrate the Invisible API through the plugin system. | Outstanding |
| 6 | Production compiler | Self-host, compile Stride and establish competitive performance. | Outstanding |

## Evidence and remaining work

### 1. Execution foundation

Scalar execution and WebGPU shader generation share the [same pipeline definition](../../src/Il2Native/Compiler/Resident/PeBatch.cs).
The GPU keeps intermediate results resident through module publication. The
hardware run executed 109 WASM modules and checked emitted bytes against scalar
output. This establishes correctness for the tested inputs. End-to-end speed
against the old scalar compiler remains unproven.

The design calls for one executor per compilation attempt. Automatic selection,
multicore SIMD and single-core SIMD remain open.

### 2. First working compiler

The resident compiler imports C# assemblies, builds SSA, follows reachable calls
and emits WASM. The [signed integer radix sorter](../../tests/Il2Native.Compiler.Tests/Managed/Radix.cs)
exercises loops, array allocation and multiple methods. The emitted module runs
in a separate WASM host with imported linear memory and matches the .NET result.

### 3. Practical language coverage

- In `3ade454a`, named `UnmanagedCallersOnly` methods became roots for executables
  and libraries. The resident tests compared 153 exported calls with .NET for
  each input, including a Unicode name and 64-bit values.
- In `8e968011`, a three-assembly program resolved overloaded, transitive calls.
  Its 5,589-byte module returned `1574274367`, matching .NET. Reversing the
  reference order preserved the bytes. A wrong-version reference prevented
  publication in its lane while neighboring compilations succeeded.

- By `83d51b51`, normal exits run one or two verified finally handlers, whether
  nested or separate, with distinct continuations and call-site effect checks.
  Exceptional unwinding and the CLI two-pass filter order remain unsupported.
- By `77f76b56`, the resident compiler imports a supported generic method
  definition once and keeps its closed primitive instances distinct. Fixtures
  exercise typed arguments, returns and locals, linked calls, and forwarded
  substitutions through recursive calls and later worker rounds. The focused
  run passed 174 scalar wasm32 modules, 64 wasm64 fixtures and 175 hardware
  WebGPU executions, with 666 PE/CLI rows checked.

Cross-assembly calls currently cover public static methods on supported types
in unsigned, neutral-culture assemblies, including the verified primitive
generic subset. General type identity and layout, generic types and nominal
constraints, objects, dispatch, full exceptions, collections and broader
library support remain open. These slices are not the Milestone 3 exit audit.

### 4. Memory model

Commits `6de35a2a`, `cc0fb51e` and `59e0e1e0` introduced reference liveness,
verification, last-use transfer across calls and returned arrays. The original
regression now returns 42 whether the two 5,000-element arrays are allocated
directly or through a helper. Thirteen lifetime cases passed at their exact
memory limits and reported exhaustion one byte below those limits.

The implementation uses bounded regions for `int[]`, runtime checks for storage
reuse and conservative retention beyond 32 registers. General ownership and
borrowing, reference-count fallback, cyclic object graphs, the full pairing
verifier and checked runtime remain open under §5.

### 5. Extensibility

The acceptance demonstration is Bazoodle's Invisible API working through the
compiler plugin system. That end-to-end demonstration remains outstanding.

### 6. Production compiler

The compiler must compile itself and the Stride game engine. Competitive
performance requires reproducible measurements. The planned Stride README
comparison remains a goal, with no speedup claimed at this snapshot.

## Verification scope

The evidence above comes from the [resident compiler checks](../../tests/Il2Native.Compiler.Tests/ResidentWasmChecks.cs)
and [hardware WebGPU harness](../../tests/Il2Native.Compiler.Tests/compaction-webgpu.mjs)
through `8e968011`. Results from the legacy `Compilation.CompileWasm` path are
excluded. Heavy benchmarks belong on the homelab.
