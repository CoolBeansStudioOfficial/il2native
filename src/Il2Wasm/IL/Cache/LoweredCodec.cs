#nullable enable
using System;
using System.Collections.Generic;
using Il2Wasm.Wasm;

namespace Il2Wasm.IL.Cache;

/// <summary>What a lowered body refers to beyond its own instructions, as the writer knows it: every object an
/// instruction or a field of the function holds (a WasmFunction, WasmGlobal, WasmTag, IAddress, FieldTag, ...) by its
/// symbol key, and the module-wide numbers a body holds (source positions, inlined-call scopes) by their stable parts.
/// Filled by whoever made the requests (piece 3's SymbolLog). An object with no key makes the body uncacheable
/// (<see cref="CacheUnsupportedException"/>).</summary>
internal sealed class SymbolMap
{
    readonly Dictionary<object, SymbolKey> _keys = new(ReferenceEqualityComparer.Instance);
    public void Add(object o, SymbolKey k) => _keys[o] = k;
    public bool TryGet(object o, out SymbolKey k) => _keys.TryGetValue(o, out k);
    public int Count => _keys.Count;
    /// <summary>Instr.Pos (an index into the compile's position list) to its source file and line.</summary>
    public Func<int, (string File, int Line)>? Position;
    /// <summary>Instr.Inl (an index into WasmModule.InlineScopes) to its parent scope, inlined function and position.</summary>
    public Func<int, (int Parent, WasmFunction Fn, int Pos)>? InlineScope;
}

/// <summary>The reading side's counterpart of <see cref="SymbolMap"/> for what <see cref="ISymbols"/> has no request
/// for: objects by key (globals, tags, field tags, addresses of compiler tables) and the module-wide numbers.
/// Implemented by the same object as ISymbols where a body needs them.</summary>
internal interface ISymbolObjects
{
    object Resolve(SymbolKey key);
    int Position(string file, int line);
    int InlineScope(int parent, WasmFunction fn, int pos);
}

/// <summary>Symbolic lowered bodies (docs/design/SHIFT-1.md 4.2): a WasmFunction's body and attributes with every
/// reference by its symbol key, read back through an ISymbols of another compile. STUB: the milestone's signature.
/// Internal (not public as 4.2 writes it) because WasmFunction is internal to the back end.</summary>
internal static class LoweredCodec
{
    public static void Write(ref CacheWriter w, SymbolCodec s, WasmFunction f, SymbolMap map) => throw new NotImplementedException();
    public static void Read(ref CacheReader r, SymbolCodec s, ISymbols into, WasmFunction f) => throw new NotImplementedException();
}
