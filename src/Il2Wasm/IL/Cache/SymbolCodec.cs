#nullable enable
using System;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Cache;

/// <summary>The invalidation tier of a cached computation (docs/design/SHIFT-1.md 2): keyed by the framework's content
/// hash, or by the program's.</summary>
public enum Tier : byte { Framework, Program }

/// <summary>A type-system entity as bytes that mean the same in another compile of the same inputs: module MVID +
/// metadata token for definitions; the definition plus encoded instantiation for instances; a tag plus stable parts
/// for compiler-made methods (ArrayMethod, reflection thunks, P/Invoke targets). STUB: the milestone's signature.</summary>
public sealed class SymbolCodec
{
    readonly Il2Wasm.IL.Types.IlContext _ctx;
    public SymbolCodec(Il2Wasm.IL.Types.IlContext ctx) { _ctx = ctx; }

    public void Write(ref CacheWriter w, TypeDesc t) => throw new NotImplementedException();
    public void Write(ref CacheWriter w, MethodDesc m) => throw new NotImplementedException();
    public void Write(ref CacheWriter w, FieldDesc f) => throw new NotImplementedException();
    public TypeDesc ReadType(ref CacheReader r) => throw new NotImplementedException();
    public MethodDesc ReadMethod(ref CacheReader r) => throw new NotImplementedException();
    public FieldDesc ReadField(ref CacheReader r) => throw new NotImplementedException();
    /// <summary>Framework when its module and every instantiation argument are the framework's.</summary>
    public Tier TierOf(MethodDesc m) => throw new NotImplementedException();
}
