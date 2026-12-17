# V1 implementation gates

These acceptance criteria follow [SPEC.md](../SPEC.md). Git history and executable checks form the evidence ledger under §17. Keep progress reports out of this document. Each gate applies first to the operations reachable in the vertical slice, then again to the complete V1 surface.

## Execution blueprint

An attempt owns immutable input bytes, resolved capabilities, numbered arenas and a publication buffer.
Select one executor before parsing any assembly. The only host inputs to scheduling on GPU are immutable
configuration and capacity bounds. A fixed dispatch may cover capacity with inactive lanes. Variable work
uses device-written counts and indirect dispatches. Never read a count back to schedule the next stage.
Keep dependencies between dispatches explicit. Workgroup barriers alone cannot publish a global join.

Use typed ranges with checked offsets and immutable source rows. Keep definition, template, instance,
storage and origin identities distinct. Mark active rows, scan counts into offsets and scatter in stable
source order. Retain the origin index through compaction. Use the same pattern to place variable-length
encoding fragments after size calculation. A fixed point needs separate current and next facts, exact
joins, subscriber edges, and a termination proof. Sparse cycles require work proportional to affected
dependencies. Stable ties use semantic identity, never arrival order.

The first complete build takes a real PE containing a constant-returning entry method. Both executors
must find the CLI header and metadata, resolve the root, decode the body and derive its return value.
Freeze the reached rows, establish effects and ownership obligations, demand the root, lower, encode
fragments and link. Vary constants, metadata layout and invalid inputs. Compare diagnostics and bytes,
then instantiate the published WASM and compare results with .NET. A host-decoded method, preselected
root, prebuilt module or host link invalidates this test.

Instrument uploads, dispatches, maps and publication. A kernel test may publish its result for comparison.
Inside a build that same result stays resident and feeds the next operation. On device loss or capacity
failure discard private buffers and retry from immutable inputs on another eligible executor. Treat
invalid kernels and cross-executor disagreement as compiler defects. Keep the regression fixtures and
semantic oracles for import, scan, solve and emission. Retire each old implementation as its replacement
takes over, without introducing a second production compilation route.

## Dependency order and acceptance evidence

| Gate | Depends on | Scope | Evidence required to pass |
|---|---|---|---|
| 0. Executor feasibility | None | Define a common dataflow for GPU, multicore SIMD, single-core SIMD and scalar and identify eligible subsets, setup and transfer costs, and device failure behavior. | Reproducible experiments and measurements. GPU-resident intermediates through completion. No host pass, worklist decision or convergence check. Written primitive and storage contracts. See §§2.2, 8, 9, 15. |
| 1. Shared execution substrate | 0 | Define executor-neutral typed operations, stable identities, buffers, allocators, dependencies, joins, deterministic conflict resolution, work queues, reductions, scans, sorting/partitioning, compaction and fixed-point execution. Implement each operation together on GPU and the scalar reference using one dispatch plan. | Operation-level differential tests. Deterministic outputs under different schedules. Device-residency audit. Resource-exhaustion and device-loss tests. Every operation required by the first slice is available on both executors. §§2.2, 16. |
| 2. Immutable input and IL facts | 1 | Import metadata, IL, PDB/source facts, references and target-independent identities into the shared representation. Reject malformed or unsupported input explicitly. | Pinned assembly fixtures and malformed-input suite. Equivalent canonical facts on scalar and GPU. Input transferred once. No runtime assembly loading or host inspection of intermediate GPU facts. §§2.1, 2.2, 3, 16. |
| 3. Scan, reachability and freeze | 2 | Compute the joint reachability/type/receiver/generic fixed point. Derive guarded dependencies and transfer rules. Freeze the whole program and plugin-visible facts. | Late receiver and order-independent call-arrival tests. Recursive and cyclic graphs. Library without Main. Frozen-state mutation rejection. Executor-equivalent fixed point and structural counters. §§2.1.2–2.1.3, 16. |
| 4. Complete first vertical slice | 3 | Compile a minimal real C# executable from assemblies through scan, freeze, solve, validate, plan, lower, encode and link under one selected executor. | Scalar and GPU complete-build artifact and diagnostic equivalence. Execute artifact against .NET oracle. No host-side intermediate inspection or compilation stage. Reproducible whole-build measurement. This is the first production-architecture proof. §§2.2, 11, 16. |
| 5. Type system and semantic coverage | 4 | Integrate the specified NativeAOT type system. Implement IL/type/layout, generics, dispatch, exceptions, reflection and runtime semantics to the full coverage requirement. | Pinned upstream conformance suites against .NET oracle. Differential executor tests. Specified type, dispatch, layout and exception cases. Unsupported IL only where SPEC permits. §§2.1, 3, 4, 16. |
| 6. Ownership, lifetime and memory model | 5 | Solve ownership and lifetime whole-program. Prove allocation, transfer, borrowing, sharing, cycles, finalizers and exceptional paths. Implement deterministic reference counting and the defined runtime. | **Every invariant and case in §5.3** has a named test/proof obligation. Adversarial alias, cycle, recursion, finalizer, exception, thread-publication and cross-boundary tests. No tracing/deferred reclamation. Scalar/GPU identical proof outcomes. Proof records independently validated. §§2.1.4, 5–7, 16. |
| 7. Plugins | 3, 6 | Implement validated plugin registration, declared operations/families, immutable snapshot facts, dependency ordering, target integration and selected-executor execution. | Plugin API conformance tests. Malicious/invalid input and determinism checks. Plugin operations execute on selected executor. Freeze and solve facts cannot be invalidated. §§2.1, 2.2, 12. |
| 8. Target-neutral lower and back ends | 5, 6, 7 | Lower solved program once to specified target-neutral IR. Implement configurable in-house WASM and V1 LLVM targets, ABIs, platform layer, libraries and linking. | Backend oracle/conformance tests. Wasm32/wasm64 and address round trips above 4 GiB. Configurable feature required/permitted/forbidden tests. Target-independent middle-end equivalence. A host-only LLVM invocation makes GPU ineligible for the whole build. §§2.1.5, 10–11, 16. |
| 9. Alternate executors and automatic selection | 1–8 | Complete multicore SIMD and single-core SIMD implementations of the same end-to-end pipeline. Select one executor before import using whole-build estimates and eligibility. | Complete compile equivalence across every eligible executor. Selection tests for eligibility, costs, memory pressure and fallback. No mixed pipeline or public placement switch. GPU residency audit. §§2.2, 8, 16. |
| 10. Runtime, hosting, package and tooling | 8–9 | Implement platform/runtime layers, CLI and build integration, host runner, distribution, snapshots/restore, browser worker and headless WASM hosting. | Install/publish/run tests from clean environments. Host ABI and memory tests. Browser whole-pipeline executor tests including communication overhead. Snapshots match fresh compilation. §§2, 10, 12–14. |
| 11. Self-host and flagship release proof | 10 | Compile IL2Native and its required toolchain to WASM, run the self-hosted compiler, and validate the Stride demonstration and complete V1 release. | Self-hosted compiler correctness against native/reference build. Clean rebuild and snapshot checks. Stride NativeAOT comparison on the same target/engine. Speed, size, compile time, peak memory and frame-spike evidence. All §16 evidence and release gates pass. §§1, 14–17. |

## Global acceptance rules

- One executor is chosen before import and executes the entire build. GPU intermediates, proof records and output fragments stay device-resident until publication. Scalar is the reference implementation of the same dataflow. (§2.2)
- For every eligible executor, compare complete builds from identical immutable inputs, including diagnostics, metadata and artifacts. Test determinism across schedules and supported operating systems. (§§2.2, 16)
- Run .NET as the semantic oracle. Keep tests and benchmarks. Do not weaken or delete tests. Heavy suites, full benchmarks and self-host runs belong on the owner's homelab. (§§15–17)
- Track measured compile time, peak memory, output size and runtime performance. Compare against NativeAOT on the same target and engine. No unmeasured performance claims. (§§1, 15–16)
- Release acceptance includes all supported targets, configurable WASM feature constraints, packaging, documentation, source/release integrity, self-hosting and Stride evidence. (§§11, 13–16)
