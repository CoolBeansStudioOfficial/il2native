using System;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// The hooks of shift 3's clone tokens (docs/design/SHIFT-3.md 2.2, piece tokens) that TypeSets.cs calls, as no-op stubs
// until piece tokens merges: its Memory/CloneTokens.cs and SiteTokens.cs define them, and shift 3's merge deletes this file.
public sealed partial class ProgramSolution
{
    sealed class CloneReadResult { public IdSet? Value; }

    bool CloneSlotHolds(int tok, MemKey k, out IdSet? set) { set = null; return false; }

    CloneReadResult? CloneRead(State st, MemKey k, Node? recv, Func<Node, IdSet?> of, MethodDesc reader) => null;

    bool CloneStore(State st, MethodDesc m, Node n, MemKey k, Node v, Node? recv, Func<Node, IdSet?> of, Action<MethodDesc> enqueue) => false;

    void CloneCall(State st, MethodDesc m, Node n, Func<Node, IdSet?> of, Action<MethodDesc> enqueue) { }

    int[] UnknownConeIds(TypeDesc t) => ConeIds(t);
}
