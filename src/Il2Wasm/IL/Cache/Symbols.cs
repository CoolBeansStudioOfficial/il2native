#nullable enable
using System;
using Il2Wasm.Wasm;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Cache;

// PIECE 3'S FILE (shift-1-lowered), pushed by piece 1 (store) as the declarations of docs/design/SHIFT-1.md 4.3 only,
// because LoweredCodec (piece 1) compiles against ISymbols and SymbolKey. Piece 3 takes it over unchanged and owns it
// from its first commit; piece 1 does not edit it again. Internal (not public as 4.3 writes it) because WasmFunction
// and IAddress are internal to the back end.

/// <summary>Lowering's symbol requests (docs/design/SHIFT-1.md 4.3).</summary>
internal interface ISymbols
{
    WasmFunction Function(MethodDesc m);          // IlCompiler.FunctionFor
    WasmFunction Dispatch(MethodDesc slot);        // DispatchFor
    WasmFunction Generated(SymbolKey key);         // IsInst/Cast/Unbox/Init/GuardFallback/thunks/runtime parts
    int TypeId(TypeDesc t);
    void Constructed(TypeDesc t);
    IAddress Literal(string s);
    IAddress StaticAddress(TypeDesc owner, int block);
    void Warn(string id, string message, MethodDesc? at, int ilOffset);
}

/// <summary>The kinds of symbol (piece 3 adds the generated ones it needs; the codecs write the number as is).</summary>
internal enum SymbolKind : byte
{
    Function = 1, Dispatch, TypeId, Literal, StaticAddress,
    /// <summary>A function lowering made by name (runtime parts, helpers): Extra is the name.</summary>
    Generated,
    /// <summary>Objects with no ISymbols request (ISymbolObjects.Resolve): Extra names them.</summary>
    Global, Tag, FieldTag, Address,
}

internal readonly record struct SymbolKey(SymbolKind Kind, TypeDesc? Type, MethodDesc? Method, string? Extra);

/// <summary>A method's requests in order (distinct), for the lowering cache (replayed on a hit) and for parallel lowering
/// (applied at the wave's end in queue order). STUB until piece 3.</summary>
internal sealed class SymbolLog(ISymbols inner, bool buffer) : ISymbols
{
    readonly ISymbols _inner = inner;
    readonly bool _buffer = buffer;
    public void ApplyTo(ISymbols target) => throw new NotImplementedException();
    public WasmFunction Function(MethodDesc m) => _inner.Function(m);
    public WasmFunction Dispatch(MethodDesc slot) => _inner.Dispatch(slot);
    public WasmFunction Generated(SymbolKey key) => _inner.Generated(key);
    public int TypeId(TypeDesc t) => _inner.TypeId(t);
    public void Constructed(TypeDesc t) => _inner.Constructed(t);
    public IAddress Literal(string s) => _inner.Literal(s);
    public IAddress StaticAddress(TypeDesc owner, int block) => _inner.StaticAddress(owner, block);
    public void Warn(string id, string message, MethodDesc? at, int ilOffset) => _inner.Warn(id, message, at, ilOffset);
}
