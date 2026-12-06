# The trust boundary

The memory model (docs/MEMORY-IR.md) solves every method's body, apart from a few in the runtime boundary
(`src/Il2Wasm/Upstream/System.Private.CoreLib/Boundary`). For those, it takes a declared contract instead. Each
contract below was checked by hand against the code it covers. Change one of these methods, or the code that calls
it, and you must check its contract again.

## `[Il2Wasm.Runtime.DeclaredEffects]`: effects taken as declared

The solver does not solve the body. It takes these effects instead:
- writes only its own type's private memory: the heap's blocks, pages and records, a table of its own, or a dead or
  fresh object's words, and no program key;
- may throw a fresh exception (out of memory, an overflow);
- runs no program code and releases nothing.

| Method | File | Why the contract holds |
|---|---|---|
| `Rt.Alloc`, `Rt.AllocFirst`, `Rt.AllocObject`, `Rt.AllocArray`, `Rt.AllocArrayWithHeader`, `Rt.AllocString` | Runtime.cs | The allocator. It touches only the heap's own structures and the new block. |
| `Rt.Free`, `Rt.FreeObject`, `Rt.FreeFixed` | Runtime.cs | They give a dead block back to the heap. |
| `RuntimeType.FromId`, `RuntimeType.ByRefOf` | Type.Il2Wasm.cs | They fill only `s_byId`, `s_byRef` and `s_retired`, the type's tables of immortal type objects. No code outside that file names these tables. A table replaced by a bigger one is kept, and an entry once set is never replaced. |

## `[Il2Wasm.Runtime.RawStores(into)]`: where raw reference stores land

Some stores of a reference go through an address the memory model cannot place, such as one made from an integer
(`Unsafe.AsRef<object>((void*)address) = value`). Such a store makes the type sets (Memory/TypeSets.cs) put the value
into Slot(its type), which every reference the solve cannot place reads. The contract says where the store really
lands. `IL2WASM_NO_RAW_STORES=1` ignores the contracts.

| Method | Contract | Why it holds |
|---|---|---|
| `Il2WasmArrays.SetBoxed` (Arrays.cs, Array.SetValue's element store) | `modeled` | The type sets model the call themselves (`TypeSets.ModelSetBoxed`): the value goes into the element key of each array type the array can be, kept to what the element admits. The store is checked at run time with `TypeInfo.IsAssignable`. |
| `Meta.CopyBack` (Meta.cs, after a reflective call) | `elements` | `args[i]` are references into the invoker's span `copyOfArgs`. Its storage is a local or `stackalloc` memory, never a field or a static. The invoker reads them back through the span, a Slot read, which sees Elem(object). |
| `TypeInfo.Set` (TypeInfo.cs, a QCall's result) | `frame` | The slot is an `ObjectHandleOnStack`. Every `ObjectHandleOnStack.Create(ref x)` in CoreLib names a local or a parameter of the QCall's caller: a frame variable whose address is taken, which the type sets already read as unknown. |
| `MethodBaseInvoker.CheckArguments` (dotnet/runtime's own file, so the contract is given by name in `TypeSets.RawStoresOf`) | `elements` | Its store `copyOfParameters[i] = arg` goes through `Span<object?>`'s indexer. In every caller, the span is over a local, a local struct or `stackalloc` memory, never a field. |

Only `modeled`, `elements` and `frame` are read (`TypeSets.RawStoresOf`). `Marshal.ValueFromNative` and
`Marshal.FromNative` (Marshal.Mono.cs) carry `[RawStores("fields")]`, which is not one of them: the solve treats them as
methods with no contract.

The aliasing rule all of this relies on: an element store (Elem(T)) also reaches reads through references the solve
cannot place (Slot(T), such as a span over an array). Field and static reads never see an element store.

## Contracts by name in the compiler

| Method | Where | Contract |
|---|---|---|
| `SpanHelpers.ClearWithoutReferences` | `IntrinsicSignatures` (`IntrinsicWrites.NoReferences`) | Writes no key that a borrow, a persistent static or a type set reads. Its callers (Array.Clear, Span<T>.Clear, Buffer) reach it only when `RuntimeHelpers.IsReferenceOrContainsReferences<T>()` is false (lowering answers it with `Kinds.Counted`) or `ObjectHasReferences` says the array holds none. So the memory it zeroes holds no counted reference. `IL2WASM_NO_CLEAR_NO_REFS=1` treats it as Wild. |
| `Array.Clear(Array)`, `Array.Clear(Array, int, int)`, `Il2WasmArrays.ClearCounted` | `Solver.ClearsElements` | On the runs that return, each writes only the elements of the array it is given: zeros over them, after releasing their old values (Array.Mono.cs, Boundary/Arrays.cs). |

Tests: tests/Il2Wasm.IL.Tests/SolverChecks.cs covers the raw-store and clear contracts.
