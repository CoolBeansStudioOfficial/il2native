#nullable enable
using System;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// The roots of Top memory type sets that shift 5 replaces with proven sets (docs/design/SHIFT-5.md 2.2b, 3.2): span element
// addresses, reflection invoke results, external parameters reached only through delegates or interfaces. Each method
// answers a set it can prove, or null (Top, as today). IL2WASM_NO_TYPE_ROOTS=1: every one null. STUB (shift 5 piece
// `roots` replaces the bodies, never the signatures): every one null.
public sealed partial class ProgramSolution
{
    /// <summary>The address a span accessor (ReadOnlySpan/Span get_Item, GetPinnableReference, ...) returns: the keys it may
    /// name, or null (unknown, as today).</summary>
    internal IdSet? SpanElementAddress(MethodDesc callee, Node call, Func<Node, IdSet?> addrOf) => null;

    /// <summary>The types a reflection invoke may return (TypeInfo.Invoke, Rt.Borrow&lt;object&gt; in Meta.ArgsFrom, field
    /// GetValue), from the member records; null: Top.</summary>
    internal IdSet? ReflectionInvokeResult(MethodDesc callee, Node call) => null;

    /// <summary>The set of an external parameter that is external only because a delegate or interface call reaches the
    /// method; null: Top, as today.</summary>
    internal IdSet? ExternalParameter(MethodDesc m, int index) => null;
}
