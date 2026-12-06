# Where the size of `Console.WriteLine(42)` goes

`class P { static void Main() { System.Console.WriteLine(42); } }` (tools/hello42.cs) compiles to **220,088 B** with the
default settings (measured 2026-12-05, `Console.WriteLine(42)` prints 42). NetWasm's goal for the same program is 28,383
B (SPEC 9 names the comparison). The owner stopped the size work on 2026-11-28: System.Console stays the stock IL, and
no multi-day size lever or compile-time loss is worth a few KB. This file says where hello's size goes, which rules
landed, and which were rejected or left unbuilt. The base for the numbers below is the module of 2026-11-28 before any
of this work, 1,157,045 B.

## 1. How it was measured

- Framework: `node tools/build-corelib.mjs` (artifacts/framework). Compile:
  `dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework artifacts/framework hello.cs
  out.wasm` (about 12 s). Run: `node host/run.mjs out.wasm`.
- `IL2WASM_NAMES=1 IL2WASM_IL_REACH=reach.txt IL2WASM_SIZES_FILE=sizes.txt` gives the first-reach chains and each
  function's size, read with `tools/il-reach.mjs` (`--tree N` for the first-reach tree, `--literals` for the data by
  what asked for it) and `tools/size-report.mjs`. The first-reach tree is a spanning tree, not a dominator tree, so a
  subtree's size is only an upper bound on what cutting it removes.
- `IL2WASM_SIZE_CUT=text|text...` is a measurement aid that **changes behaviour**: a method whose name contains one of
  the texts gets no body, so it traps, and nothing that only it reached is imported (`Lower/Phases.cs`,
  `ImportMethod`; source paths in this file are under `src/Il2Wasm/IL/`). It measures what a rule that makes a path unreachable would remove.

## 2. Where the bytes went, and where they go now

The base module (1,157,045 B) was 675 KB of code (3,487 bodies), 425 KB of data (one unpacked segment), 52 KB of
frames and about 5 KB of the rest. Library methods were 411 KB of the code, generic instantiations 148 KB, `rt.*`
runtime helpers 55 KB. The data held 167 KB of type names, 90 KB of per-type-id tables and 75 KB of literals.

The module was big because a few leaks each pulled in a general-purpose part of the library through an error path that
hello world never runs: the stock libraries' resource lookup (`ResourceManager`, `Activator`, the binder, attribute
and assembly-name parsing, satellite lookup, `Task` and `Lock`), `string.Format` over every formattable type, number
formatting with a format string (culture data, `ArrayPool`, the environment-variable parser), and reflection's
`Type.FullName`. The resource lookup alone was 799 KB.

What is left at 206 to 220 KB is mostly one web of shared paths. At the 199 KB floor of 2026-11-28 (code 152 KB, data
30 KB packed, frames 15 KB) the nine error paths into `string.Format(object)` (the negative-count throw from
`UTF8Encoding.GetMaxByteCount` in `StreamWriter.Flush`, the duplicate-key throw in the environment block's parse, the
encoders' and decoders' overflow and fallback throws) accounted for 96 KB, and the encoder and decoder fallback paths
for 14 KB more. Under the stock Console, the rest is .NET's real path for `Console.WriteLine(42)`: `StreamWriter`, the
UTF-8 encoder with its fallback buffers, culture lookup in `int.ToString`, il2wasm's runtime (about 18 KB), the
natives' errno tables and the frames section.

## 3. Causes and the rules that landed

Each rule keeps .NET's behaviour exactly, has its own switch and a FrameworkPrograms test (f61 to f68) that runs
against .NET in default and naive mode, with the rule on and off. Hello world after each, from the base:

| Cause | Rule | Switch | Hello after |
|---|---|---|---:|
| 1 | Compile-time SR folding | IL2WASM_NO_SR_FOLD | 357,522 |
| 4 | Format lowering | IL2WASM_NO_FORMAT_LOWERING | 358,386 |
| | IsReferenceOrContainsReferences / IsBitwiseEquatable folded at import | IL2WASM_NO_TYPE_QUERY_FOLD | 354,327 |
| 3 | Console bytes to the host as UTF-8 (`write_utf8`) | IL2WASM_NO_UTF8_WRITE | 354,253 |
| 8 | Data segment LZ-packed | IL2WASM_NO_DATA_PACKING | 231,220 |
| | Exact receivers; GetType and Type names folded | IL2WASM_NO_EXACT_THIS, IL2WASM_NO_TYPE_OBJECTS | 199,011 (with the opt-in analyses below) |

**Cause 1: resource lookup.** `SR.GetResourceString(k)` in a stock library with a constant `k` folds to the string the
assembly's `FxResources.<Assembly>.SR.resources` holds for `k` (and the two-argument form). It is exact because the IL
CoreLib is invariant (`System.Globalization.Invariant=true`), browser-wasm has no satellite assemblies, and
`UseSystemResourceKeys` is false; the fold applies only under that value, as ILLink's substitution does. A non-constant
key, a key the `.resources` lacks, and user code using `ResourceManager` keep the call. This is the IL form of what
`tools/BuildCoreLib` does for CoreLib (`Generated/SR.g.cs`). Alone it took the base to 357,779 B.

**Cause 3: console output.** `SystemNative_Write` hands the console's UTF-8 to the host as it is, through a write
import that takes UTF-8 (the host decodes it with `TextDecoder`, which replaces ill-formed input with U+FFFD per
maximal subpart, as UTF8Encoding does). That removes the decode and its `char[]` from every console write. The other
half of cause 3, specializing format calls on constant arguments, was not built (section 4).

**Cause 4: message formatting.** `string.Format` and `SR.Format` with a constant format string whose arguments are all
`string` (or null) lower to `string.Concat` of the pieces: exact, because a string formats as itself and null as "".
Alone it made the module larger, until the type-query fold and the analyses below took the formatter's other entries
out of the path.

**Cause 8: data packing.** The whole data segment is packed with `DataCompression` when that is smaller with the
expander (SPEC 5, packing data); resources and frames already were. 354,253 to 231,220 B.

**Analyses that landed.** Exact-receiver devirtualization, `GetType()` and `FullName` of an exact type folded, and the
rule that a type is reflectable only if a Type object of it can reach code that reads the tables, took the module to
about 199 KB. Integer ranges, branch refinement, variable values and native facts (IL2WASM_NO_RANGES / IL2WASM_RANGES,
IL2WASM_NO_BRANCH_REFINE, IL2WASM_NO_VAR_VALUES, IL2WASM_NO_NATIVE_FACTS / IL2WASM_NATIVE_FACTS) together close the
console write's `bytesWritten < 0` error path, which needs about nine rounds of facts to chain. At the default of six
rounds then (8 now: `Reach/RoundFacts.cs`) each saves under 50 B of hello, so ranges and native facts are opt-in. `IL2WASM_RANGES=1 IL2WASM_NATIVE_FACTS=1
IL2WASM_IL_ROUNDS=12` gave 199,011 B against 206,006 B by default (2026-11-28).

Already in and measured on the base: the ownership planner -89 KB (`IL2WASM_MEM_NAIVE=1` is the naive plan), the final
WebAssembly pass -453 KB (`IL2WASM_IL_NO_OPT=1` turns it off).

## 4. Rejected, dropped and not built

- **Call-site constant-argument specialization (rest of cause 3), integer holes, hex holes, typed holes, arguments
  through dispatch (levers L1 to L3, L5).** Built on a side branch, they took the module to 73,938 B (the three holes
  from 194,599 to 78,842 B). The owner stopped the size work, so they were never merged and the branch is gone. The
  switches named IL2WASM_NO_INT_HOLES, NO_HEX_HOLES, NO_HOLE_FACTS and NO_SLOT_ARGS do not exist on main.
- **Relational (difference-bounds) analysis (L4).** Would prove `StreamWriter._charPos >= 0` (a relation between two
  values that interval analysis cannot hold). Not built: a week or more, with an estimated 10 to 30% more reach time,
  for one entry that format lowering with integer holes closes more cheaply.
- **Removing the encoders' and decoders' fallback paths (L6).** 14 KB, but that is real .NET behaviour for unpaired
  surrogates, so no proof removes it.
- **An il2wasm Console boundary (decision D2).** A TextWriter that writes UTF-16 to the host with no StreamWriter,
  encoder or SafeFileHandle is how NetWasm reaches 28 KB. The owner ruled that System.Console
  stays the stock IL (SPEC 9); its write path is shortened only by the IL pattern rule of section 8. With the stock
  Console the 28,383 B goal is out of reach by analysis alone.
- **12 rounds by default.** Hello world compiles in 11.7 s with 12 rounds against 10.1 s with 6, and the large
  library program (section 7) takes 273 s longer: the default went back to 6 (since raised to 8, `Reach/RoundFacts.cs`).
- **Packing the data segment by deflate.** Deflate-raw level 9 of the base payload was estimated at 59,841 B; the
  module's own LZ is slightly worse and is the one used.

## 5. What NetWasm's 28 KB module does not reach

Read from NetWasm's sources for its mechanics only (nothing copied; docs/netwasm-design.md). NetWasm's CoreLib has its
own Console: a TextWriter that writes to the host's standard streams. There is no StreamWriter, Encoder, Encoding
object or SafeFileHandle in it; it turns text to UTF-8 with `Utf8.FromUtf16` (an unpaired surrogate becomes U+FFFD),
and its `WriteLine(int)` is `value.ToString()` with a null provider, so no culture data is reachable from console
output, and no ArrayPool or environment parse. That is a different console path, a smaller encoder and no culture
data at once.

## 7. Rounds and compile time

(Section numbers 6 and 7.1 to 7.7 of earlier versions of this file are folded into this section; sources that cite
"SIZE-HELLO.md 7.7" mean this one.)

The program's facts are reached in rounds (docs/IL-FRONTEND.md). Measured on the desk, 2026-11-28, throttled and
shared: the large program's times vary by about 40 s from one run to the next.

| Build | hello (fastest of 3, ms) | library-System.ComponentModel.Tests (ms) | its module (B) |
|---|---:|---:|---:|
| before this work | 23,945 | 258,585 | 7,442,009 |
| 12 rounds | 12,764 | 430,937 | 5,335,674 |
| 6 rounds | 10,047 | 158,245 | 5,379,494 |
| 6 rounds, every new analysis off | 7,013 to 8,756 | 140,552 to 195,758 | 5,396,721 |

- 12 rounds cost far more than the 0.5 s the large program could spare, so six became the default (8 now).
- At six rounds, ranges, branch refinement, variable values and native facts save under 50 B of hello each, so they are
  opt-in. Exact receivers and the Type-object folds save 23 KB of hello and cost nothing measurable, so they stay on.
- The rules made hello world faster to compile (10.0 s against 23.9 s) and the large program's module 28% smaller,
  because SR folding and format lowering remove most of the code.
- Checks at the time: IL tests default 253/0, naive 222/0, verify 253/0; the NetWasm suite lost and gained no case
  (314 passed on both main and the branch; the two extra compile failures were the suite's 600 s timeout with 12
  rounds).

## 8. The console idiom

The stock Console's write path (`StreamWriter.Flush` encoding its buffer, then writing the bytes to the stream) is
lowered by an IL pattern rule, `Lower/ConsoleIdiom.cs` (docs/IDIOMS.md), not by a modified library: the owner approved
this for Console too. The rule rewrites a call of `Encoder.GetBytes(ReadOnlySpan<char>, Span<byte>, bool)` on an
encoder into `Il2Wasm.Runtime.Utf8Encoder.GetBytes` when the whole program's facts prove that the only encoder class
constructed is `EncoderNLS`, that every encoding constructed is of the UTF-8 family with the replacement fallback (no
throwing UTF-8, no UTF-16, Latin-1, ASCII or user encoding), and that nothing sets an `EncoderFallback`. The helper
writes the same bytes (one U+FFFD for each lone surrogate, a trailing high surrogate kept in
`EncoderNLS._charLeftOver`, the stock ArgumentException when the destination is too small) and does not reach the
stock encoder, its fallback buffers or their error messages. Any program with another encoding takes the stock path.
`IL2WASM_NO_CONSOLE_IDIOM=1` turns it off; tests f100 to f107 cover it.
