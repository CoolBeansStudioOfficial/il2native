# Idiom rules

An idiom rule rewrites a shape of IL whose meaning under a tracing collector would be lost under counting. It is
matched on the operations and types of the IL, never on the name of a library method, and it never changes a library's
IL: the same rule serves any language that compiles to IL. Rules live in `Memory/Idioms.cs`; each has a switch that
turns it off (`IL2WASM_NO_<RULE>`) and a break twin that makes the behaviour it prevents come back, so a test can see
it fail. A rule runs as the importer ends (`Importer.Run` calls `Idioms.Apply`), so the solver, the plan and the
inliner see ordinary code: a variable, a store, a call.

## Weak targets (`IL2WASM_NO_WEAK_IDIOM`, `IL2WASM_WEAK_IDIOM_BREAK`)

**Shape.** A fresh object (a `newobj` of a class in this method) whose last strong use is the weak-handle
constructor or setter that takes it: `WeakReference(T)`, `WeakReference<T>(T)`, `SetTarget`, `GCHandle.Alloc` with
`Weak` or `WeakTrackResurrection`.

**Why.** Under a collector the object lives until the next collection, and code is written to that. System.Xml.Linq's
`XNamespace.EnsureNamespace` is

    while (true) {
        old = r;
        if (old != null && old.TryGetTarget(out ns)) return ns;
        Interlocked.CompareExchange(ref r, new WeakReference<XNamespace>(new XNamespace(name)), old);
    }

It reads the object back in the next iteration. Under counting the object dies at its last strong use, the
constructor, the read never succeeds, and the loop allocates until memory is gone (`XName n = "a"` alone did).

**Lowering.** One extra count is kept in a new variable of the method (a `Var`, held by the plan like an IL local
in a protected region), stored right after the weak-handle operation. It is let go (read, kept to a `GC.KeepAlive`
call, set to null) at the first of, on each path:

1. the next weak-target read of the method (`TryGetTarget`, `Target`: `WeakReference`, `WeakReference<T>`,
   `GCHandle`), right after the read, which has taken what it reads;
2. the end of an iteration of the innermost enclosing loop whose body has no such read (each latch);
3. the method's exit, exceptional exits included (the plan releases the method's variables there).

A method with several sites has one variable for each: the object of an earlier site is never let go by a later one.
Memory stays bounded in a long-running method: the variable holds one object per site, and is overwritten, and so
released, at its next store.

**What it does not do.** It does not match an object with another use after the weak-handle operation (the rule is
for the last strong use), an object that is not fresh in the method (its owner keeps it), or a weak handle made in
another method from a value passed in. It does not delay a free past the method's exit.

**Tests.** `tests/Il2Wasm.IL.Tests/FrameworkPrograms/f69_weak_idiom.cs`: the XNamespace shape in plain C# (with a
cap, so a build without the rule prints "spun"), the loop with no read (bounded: the finalizers of the earlier
iterations have run when the loop is half done), the exception path, and System.Xml.Linq's `XName`, `XNamespace`,
`XElement` and `XDocument.Parse`, all against .NET. With `IL2WASM_NO_WEAK_IDIOM=1` or `IL2WASM_WEAK_IDIOM_BREAK=1`
the test fails.

**Touched outside the rule's file.** `Ir/Importer.cs` (one line at the end of `Run`). Nothing in `Memory/Plan.cs`
or `Memory/Borrows.cs`: the plan already counts a `Var` and honours `GC.KeepAlive`.
