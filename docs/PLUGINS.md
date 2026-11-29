# Plugin passes, interface version 8 (SPEC 11.1)

A plugin is a whole-program pass over the IL front end's IR and type model. It runs once per build, after the
whole-program analyses (reach, the solve: the call graph with devirtualized targets, type sets, ownership facts) and
before the program is planned, specialized, optimized and lowered. What it registers (hooks, generated sources,
exports, clones, sections) is part of the one compile that follows: every analysis of that compile sees a hook as a
call like any other, so the program is compiled once. With no plugin loaded none of this runs: the module is the same,
byte for byte, and the compile takes as long.

Versions 1 to 7 were the operation-tree front end's (Roslyn types: `Compilation`, `IOperation`, `ISymbol`). Version 8 is
in the terms of IL: `Internal.TypeSystem` (`MethodDesc`, `FieldDesc`, `TypeDesc`, the type system of NativeAOT),
the SSA IR (`Il2Wasm.IL.Ir`: `Body`, `Block`, `Node`, `Opc`), and the portable PDB for source positions. A plugin
written for an earlier version is refused at load (`InterfaceVersion` is checked).

Code: `src/Il2Wasm/IL/Plugins/` (the interface), `src/Il2Wasm/IL/Lower/PluginHooks.cs` (where the compile runs plugins
and applies what they registered). Sample and test: `samples/invisible-api`, `tests/Il2Wasm.IL.Tests/PluginChecks.cs`.

## Writing and loading a plugin

A plugin is a .NET library with a class implementing `Il2Wasm.IL.Plugins.IPlugin`:

```csharp
public interface IPlugin { int InterfaceVersion { get; } string Name { get; } void Run(PluginContext context); }
```

`InterfaceVersion` returns `PluginContext.InterfaceVersion` (8). The embedder adds plugins to `IlCompiler.Plugins`
(in process); they run in the order added. `il2wasm-il --plugin library.dll` (repeatable) loads a library into the compiler's
own load context through `PluginLoader.Load` (one instance of each public class that implements `IPlugin` and has a
parameterless constructor), so the plugin binds to the compiler's own `Il2Wasm.IL`. When the compiler is self-hosted,
plugins are compiled into the toolchain module instead. `IlCompiler.ProgramModules`
names modules besides the entry's that are the program's own (see below).

### What a plugin sees: the program as lowering would make it

The IR gives the methods a program calls and the objects it makes, but lowering adds some: the static constructors that
run when a type is first used, and the objects they make. A build with plugins therefore lowers the program once before
the plugins run, and the analysis they read is a second reach and solve started from what that found (the way each
compile round starts from the one before's). Only a build with plugins pays for the first pass. Without it a type made
only in a static constructor would not be constructed, and a virtual call's targets would miss it.

Errors a plugin reports (`Report(PluginSeverity.Error, ...)`) fail the build after every plugin has run; warnings join
the compile's warnings.

## What a plugin reads (`PluginContext`)

| Need | Members |
|---|---|
| the program | `Entry`, `ProgramModules`, `IsProgramMethod`, `FindType("Ns.Outer+Inner")`, `Exports` (the `[UnmanagedCallersOnly(EntryPoint)]` methods by name), `ReachableMethods`, `ProgramMethods`, `IsReachable`, `ConstructedTypes` |
| IR per method | `BodyOf(m)` (the IR as the compile imports it, after the constant propagation's facts), `ControlFlowOf(m)` (blocks in order, dominators, post-dominators, control dependences, natural loops, `ConditionsOf(block)`), `DefUseOf(m)` (uses of a value, stores, loads and address-takes of a variable, sources of a value) |
| call graph | `CallTargets(call)` (a virtual or interface call's targets as the solve found them), `Callees(m)`, `CallSites`, `CallersOf(m)`, `PathConditions(m, op)` (every path of calls from a method no program code calls, a delegate's target, a recursion or the cut, with the branch conditions along it), `DelegateTargets` |
| ownership, aliasing | `FactsOf(m)` (what it may write, parameter escapes, ownership signature, fresh result, may return or throw), `ExactTypes`, `AllocationSites(m, ref)`, `IsOwned(m, allocation)`, `MayAlias(m, a, b)` |
| threads | `Threads.Threaded`, `Threads.MayEscape(m, v)`, `Threads.IsSchedulingDependent(m, v)` (conservative until the IR's thread escape analysis is in) |
| members | `Accesses` / `AccessesOf(field)`: each read and write of a field and of the entries of the collection a field holds (`IsEntry`, `Key`, `Receiver`, `Instrumentable`), with the branch conditions in the method; `UnsureSites`: unknown delegates, reflection, addresses of members handed on, collections that leave, reinterpreted memory |
| loops | `LoopRules(m)`: loop-carried values updated affinely (`i += k`, `x *= k`, `x = k*x + c`) with their closed form; `Solve(tick)`: the closed form of a per-tick method over its fields (`ClosedForm`: pieces, guards, `Exact`), `GenerateAdvance(class)` for C# that advances the state n ticks in logarithmic time |

The analyses are read-only: a plugin that changes a node of a body it was given gets undefined results. What it wants
changed it registers (below).

### Back to IL and source

Every `Node` has `ILOffset` (-1 for an operation the compiler made, such as an inserted hook call) and the method it
belongs to (`MethodOf(node)`). `PositionOf(m, node)` gives the source position (file, line, column, end) from the
portable PDB (the sequence point at or before the offset; null without a PDB or at a hidden point); `ParameterName`,
`LocalName` give names; `ExpressionText(m, node, rename)` writes an expression in C#'s terms (parameters, members,
properties, operators; a value stored in a named local is the local's name), so a plugin reports in the developer's
terms.

## What a plugin changes

All of it is applied to the compile that follows the plugins.

- `InstrumentBefore / InstrumentAfter(m, op, hook, tag)`: a call of a static hook `()` or `(int tag)` around an
  operation.
- `InstrumentWrite(access | (m, op), hook, tag, point)`: at a field write, hook `()`, `(int)`, `(object receiver)`,
  `(object receiver, int tag)`.
- `InstrumentEntryWrite(access, hook, tag)`: after a write to a collection's entry (`set_Item`, `Add`, `Remove`,
  `Clear`, `stelem`...), hook up to `(object receiver, TKey key, bool keyed, int tag)`.
- `InterceptValue(m, value, hook, tag)`: the value (an argument, a load, a call's result) goes through
  `T Hook(T value[, int tag])`; its result is what every use reads.
- `AddSource(code, name)`: C# compiled with Roslyn against the program's assemblies with access checks off (it may
  name the program's private members, as il2wasm enforces no accessibility), into an assembly the build compiles with
  the program. Its `[UnmanagedCallersOnly(EntryPoint)]` methods are exports. Returns the module (`Method(module,
  "Type", "Name")` finds a hook). A compile error is a plugin error.
- `Export(method, name)`: exports an existing static method.
- `CloneWithSuppressedImports(method, imports, name)`: exports a copy of the method in which calls to the given host
  imports do nothing and return the default, wherever they are made while it runs (callees, delegates, the library).
  The export sets its bit in a word of the module's memory (so a snapshot carries it), calls the method, and puts the
  word back, also when it throws. At most 31 clones.
- `ExportState()`: the exports a host saves and restores an instance with (docs/SNAPSHOT.md).
- `AddCustomSection(name, bytes)`, `Report(severity, id, message, method, node)` (a diagnostic with the node's
  position).

A hook sees the program only as a call; the hook's own code is compiled with the program, so what it writes through
the program's fields is analysed like the program's own code (SPEC 11.1).

## Version 7 to 8: what changed for a plugin

| 7 (Roslyn) | 8 (IL) |
|---|---|
| `ICompilerPlugin.Run`, `ICompilerPluginBeforeCompile.RunBeforeCompile` (plugin may run after the compile) | `IPlugin.Run`, once, before the compile; nothing after it |
| `IMethodSymbol`, `ISymbol`, `IOperation`, syntax | `MethodDesc`, `FieldDesc`, `Node` (IR), source positions from the PDB |
| `PathConditions(op)` | `PathConditions(method, op)` |
| `Compilation.GetTypeByMetadataName` | `FindType` |
| `UnmanagedCallersOnly` found through attributes | `Exports` |
| `InterceptValue(IOperation)` on a parameter read | `InterceptValue(method, argNode)` once at the method's start |
| solver over Roslyn's operation tree | `Solve` over the IR's CFG: symbolic execution of the tick's acyclic body |

## The sample: the Invisible API

`samples/invisible-api` is a small game (`Game/Arena.cs`, plain C#, nothing in it knows about the plugin) and its
plugin (`Plugin/InvisiblePlugin.cs`). From the program alone the plugin:

1. classifies each write of the game's state (set up, tick only, from input, from input under a condition on the
   input's values, unknown) from the paths of calls that reach it and a taint of the input exports' parameters through
   the IR;
2. sees every input as it arrives (`InterceptValue` on the exports' parameters), and can replace it;
3. marks each write under input (`InstrumentWrite`, `InstrumentEntryWrite` with the key);
4. generates the gate for firing from the conditions `TryFire` itself checks, over the private fields (`AddSource`),
   exported with a view of a player's private state;
5. solves the wave timer in closed form (`Solve`, `GenerateAdvance`): the server predicts and advances n ticks at once.

`tests/Il2Wasm.IL.Tests/PluginChecks.cs` compiles it from IL against the framework, plays `script.txt` through the
driver and under .NET, and compares: the game's output, each gate answer against whether the fire happened, each view,
each prediction against running the ticks, the marks against what changed (but for the members the plugin calls
unknown), and the inputs seen. Run it: `dotnet run --project tests/Il2Wasm.IL.Tests -- plugins` (with
`IL2WASM_FRAMEWORK` naming a framework directory, `node tools/build-corelib.mjs`).

`IL2WASM_PLUGIN_DUMP=name` prints the IR a plugin is given of the methods whose name contains it (stderr), to see which nodes `BodyOf` returns and where a hook would go.
