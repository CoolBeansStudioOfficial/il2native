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

## Spans over arrays made in a loop (`IL2WASM_NO_SPAN_KEEPERS`)

**Shape.** A span variable stored from an array made in a loop body, as `Number.NumberToStringFormat` grows its buffer:
`d = stackalloc int[4]; ... var bigger = new int[2 * d.Length]; d.CopyTo(bigger); d = bigger;`.

**Why.** A span holds no count; its array's count is the creating node's, and in a loop that node is one value for
every iteration. The array of the iteration before would be let go at the node, before the copy that still reads it
through the span variable.

**Lowering.** Each such array is kept in a variable of its own; a counted store releases the one it held, so the old
array lives until the span variable names the new one.

## Bulk copies (`IL2WASM_NO_BULK_IDIOM`)

**Shape.** The runtime's whole-object copy between `Rt.BulkEnter` and `Rt.BulkExit` (`MemberwiseClone`): the bytes go
through `Rt.AddressOf(o)`, then `Rt.RetainContents` counts the references the copy now holds.

**Why.** Until the count is taken the copy's references are the original's alone. The original's last use as an object
is the `AddressOf`, so an owned entry would release it there, and its contents with it, and `RetainContents` would count
freed objects.

**Lowering.** Each object whose address the region takes is kept alive to the region's end with the call
`GC.KeepAlive` makes.

## The UTF-8 encoder (`IL2WASM_NO_CONSOLE_IDIOM`)

A pattern rule in `Lower/ConsoleIdiom.cs`, not in `Idioms.cs`, and a size rule rather than a counting one. A call of
`Encoder.GetBytes(ReadOnlySpan<char>, Span<byte>, bool)` becomes a call of `Il2Wasm.Runtime.Utf8Encoder.GetBytes`, which
writes the same bytes, when the round's facts prove the program constructs only the stock UTF-8 encodings with their
replacement fallback and sets no fallback. `Console.Out` and `Console.Error` are writers of that shape, as is any other.
A program with another encoding takes the stock path. The rule matches the signature, not a library method by name, and
the library's IL stays as it is. The tests are f100 to f107.

## The UTF-8 decoder (`IL2WASM_NO_UTF8_DECODER_IDIOM`)

The encoder's rule the other way, in the same file. `UTF8Encoding`'s two byte-to-char workhorses (`GetCharCountCommon`,
`GetCharsCommon`) become `Il2Wasm.Runtime.Utf8Decoder`'s when the round's facts prove that every encoding constructed is
UTF-8's, none throws on invalid input, and nothing sets a `DecoderFallback`. The helper counts and writes the same chars
(each invalid subsequence one U+FFFD) and throws the same overflow, without `DecoderFallbackBuffer` and its error paths.
Test f792.

## Typed format holes (`IL2WASM_NO_TYPED_HOLES`, `IL2WASM_NO_EXACT_BOX`)

A rule of the importer's format lowering (`Importer.LowerFormat`), a size rule too. `string.Format` and a library SR's
`SR.Format` with a constant format of plain holes already become `string.Concat` of the pieces when every argument is a
string or null. A hole whose argument is a box of an integer primitive or char, either in the IL there or by the
constant propagation's value of the argument (null or exactly such a box: a field only ever stored one), becomes
`Il2Wasm.Runtime.FormatHole.Of<T>`, the value's `ToString()` or null. With no provider and no item format, the formatter
writes such a value through `ISpanFormattable.TryFormat` with an empty format and a null provider, which is what
`ToString()` writes, the current culture's negative sign included. Enums, other types and holes with an alignment or
item format stay calls of the formatter. For the facts, the constant propagation gives a box of a value type its exact
type (`IL2WASM_NO_EXACT_BOX=1`: only not null) and records a format call's argument values for the second import
(`ImportFacts.FormatArgs`). The test is f790.
