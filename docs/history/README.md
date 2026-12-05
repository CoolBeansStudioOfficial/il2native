# History

Dated working notes from the build-up to il2wasm, kept for the evidence and the reasoning they record. None of them
describes the compiler as it is now: for that, read docs/STATUS.md first, then docs/SPEC.md, docs/IL-FRONTEND.md and
docs/MEMORY-IR.md. Names in these files (cs2wasm, the operation-tree front end, the homelab, `tests/out/heavy.sh`,
scripts under `tools/` that no longer exist) are as they were when written; the scripts are in git history.

| File | What it was |
|---|---|
| `AUDIT.md` | The audit of cs2wasm and the plan that became il2wasm (Part B was the work order from 2026-11-18). |
| `FINISH.md` | The finishing plan from 2026-11-20 and the log of every branch merged after it, to 2026-12-04. Its last entries are the most recent measured state before docs/STATUS.md. |
| `REPORT-2026-11-23.md` | Where cs2wasm stood on the morning of the rename. |
| `S1-BARS.md` | The first memory-model slice on the IR measured against its bars (2026-11-24). |
| `netwasm-survey.md` | Why NetWasm changed the upstream library, and what cs2wasm could do instead. |

docs/netwasm-design.md and docs/research/ are history of the same kind but stay where they are, because docs/SPEC.md
links to them.
