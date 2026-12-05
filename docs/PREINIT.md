# Static constructor preinitialization, static-field facts, and non-null returns

The model is NativeAOT's
`src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/TypePreinit.cs` (MIT, Copyright (c) .NET Foundation): a type's static
constructor is interpreted at compile time when that is safe, and its statics become data. The code is
`src/Il2Wasm/IL/Lower/Preinit/` (Values.cs, Interp.cs, Manager.cs, Emit.cs) and is attributed in each file.

## 1. What it does

- **Interpreter** (`Interp.cs`). The cctor's IL is run over a model of the heap: ints, floats, references to objects the
  interpreter allocated (`PCls`, `PArr`, `PBox`, `PStr`), structs (`PStruct`, copied on assignment), managed pointers
  (`PRef` over a local, an argument, a field, an element). Calls are interpreted (static, instance, virtual on the
  object's exact type, constrained, static virtual) with a depth of 64 and 200,000 instructions per type. `try/finally`
  is run (a `leave` runs the finally blocks it leaves). A few members are answered by name (`String.get_Length`,
  `get_Chars`, `op_Equality`, `Concat`, `ToCharArray`, `RuntimeHelpers.InitializeArray`, `Type.GetTypeFromHandle`, `Type.op_Equality`,
  `Object.GetType`, `Unsafe.As`); the importer's folded constants (`Constants`, ILLink substitutions) are honoured.
- **Where it fails, the constructor stays lazy exactly as before** (the check at each access, `TypeInitializationException`
  from the run-time constructor): a `throw` (so a constructor that throws is never preinitialized), a call to a native or
  intrinsic method, a delegate or any code pointer, a store into another type's statics or a read of its non-readonly ones,
  an object of another type's constructor that it would change or whose mutable fields it would read, a class with a
  finalizer, an object of a type in `Il2Wasm.Runtime` (the runtime's own static constructors are interpreted like
  any other's unless `IL2WASM_NO_RUNTIME_PREINIT=1`), explicit layout or inline arrays, a type whose own constructor is not
  preinitializable (nested constructors must be), a constructor longer than the limits, a `Type` object left in the data
  (RuntimeType objects are made at run time), a NaN in the data (the float store's canonicalization, SPEC 7.3, stays the
  store's), spans (not modelled), a reference static that lowered code writes (the round before's facts,
  `RoundFacts.Written`).
- **Emission** (`Emit.cs`). A preinitialized type's static blocks are initial data in the data segment (no zeroed block, no
  init flag), each object a data blob with the runtime's header `{count -1, type id, hash 0}` and its fields or elements at
  the layout's offsets, strings the module's literals (one per text) or blobs of their own. Types are `Constructed` (so
  dispatch covers them). The type has no run-time constructor, no `static init` function and no check at its accesses
  (`CctorCheck`), and its static loads may be hoisted without the flag (`NoteStableStatic`).
- **Immortal**. The objects are `Persistent` in the sense of MEMORY-IR 2.5 and owner ruling Q11: count -1, never freed,
  no finalizer ever (a class with one is refused). `rt.retain` and `rt.release` leave a count of 0 or below alone,
  `ArenaLinkCore` returns at once for a container or value of count -1, so they join no group; a store into one counts the
  stored value as into any object, and the old value is released as usual. An object of a **cycle-capable** type
  (`Groups.SccOf != 0`) is refused (its arena prefix is not made in data): the type stays lazy, sticky for every round.
  The tests' leak check counts the objects in the data as live (`il2wasm.live`, `il2wasm.live_types` start with them), as the
  objects the constructor made were.

## 2. Facts

- `ProgramFacts.StaticField`: a static the compile-time run set, that no lowered code writes (`RoundFacts.Written`), has
  that value for the constant propagation: an int or long constant, null, a string literal (its text), or non-null of an
  exact class or array type. `x ?? Default` folds when `Default` is such a static; a virtual call on it is direct.
  The read is logged for the import cache (`'p'`), and the answer is the compilation's manager's, so every round reads
  the same.
- `ProgramFacts.NotePreinitStore`: each instance field of each object the compile-time run left in the data meets its value
  into the round's field facts, as a store in code that ran would (a field only the interpreted constructors stored is not
  read as its default).
- **Non-null returns** (`Reach/NonNullReturns.cs`): a method that returns a
  reference parameter (or `this`) after dereferencing it on every path to the return returns non-null; handler entries assume nothing.
  `ConsoleEncoding.RemovePreamble(encoding)` reads `encoding.Preamble` before `return encoding`, so the console's writer
  never takes `UTF8NoBOM` and the throwing UTF-8 encoding is not constructed: the console idiom's proof
  (`UTF8Encoding._isThrowException` is 0 in every object) holds.

## 3. Switches

| switch | meaning |
|---|---|
| `IL2WASM_NO_PREINIT=1` | nothing is preinitialized (every cctor lazy, no facts from it) |
| `IL2WASM_NO_PREINIT_FACTS=1` | preinitialize, give the constant propagation no static or field facts from it |
| `IL2WASM_NO_NONNULL_RETURNS=1` | no non-null return inference |
| `IL2WASM_NO_RUNTIME_PREINIT=1` | the runtime's own classes (`Il2Wasm.Runtime`) keep their static constructors lazy |
| `IL2WASM_NO_PREINIT_WRITTEN_CHECK=1` | preinitialize a type even when lowered code writes one of its reference statics |
| `IL2WASM_NO_PREINIT_INLINE=1` | the IR inliner does not treat a preinitialized type's static constructor as already run |
| `IL2WASM_PREINIT_ONLY=text` | only types whose name contains the text (bisecting) |
| `IL2WASM_PREINIT_TRACE=file` | each type's outcome and the reason for each one left lazy (with the first frames of the interpretation) |
| `IL2WASM_PREINIT_STATS=1` | the count of static constructors preinitialized and left lazy, objects and blocks in the data |

## 4. Tests

`tests/Il2Wasm.IL.Tests/FrameworkPrograms`: f110_preinit_data (values, identity, mutation afterwards, virtual and interface
calls on data objects, generics, order), f111_preinit_lazy (a throwing constructor and its `TypeInitializationException` twice,
an effect seen in order, state that changes before the constructor would run, the instruction limit, a finalizer, a cycle-capable
type), f112_preinit_facts (what the facts may and may not say, statics written, fields changed and by reference),
f113_preinit_memory (immortal objects shared, stored, replaced, copied, weak, locked), f114_nonnull_returns.

## 5. Not done, and why

- Spans (`Span<T>`, `ReadOnlySpan<T>` over arrays and strings) are not modelled, so a constructor that splits or slices a
  string stays lazy (`string.Split`, `AsSpan`, `Join`, a `StringBuilder`); nor are `Dictionary` with string keys (the hash),
  `Array.Copy`, delegates, `Type` objects in statics.
- A cycle-capable type's objects could be data with the arena prefix; they are lazy.
- Facts are static values and fields, not per-object facts: a field of an object in the data that code changes afterwards
  is `Bottom` as soon as one store differs.
