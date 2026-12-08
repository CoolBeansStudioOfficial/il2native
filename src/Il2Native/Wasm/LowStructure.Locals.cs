#nullable enable
using Il2Native.IL.Ir;

namespace Il2Native.Wasm;

/// <summary>The locals of a translated body: the variables and the values that are not left on the operand stack
/// ("slots") share locals of their kind where their lives do not overlap. Each block's accesses are listed as the
/// translation writes them (a value pushed before an operation around it is read there; a phi is set at the end of each
/// predecessor, after its values are read; a catch's values are set before its entry). A slot is live into a block
/// whose first access to it reads it, and from there back through the predecessors that do not set it; one live into a
/// catch's entry is live all through every block of the catch's try (an exception may leave any instruction), and one
/// live into the body's entry holds its zero from there. Two slots interfere when one is set where the other is live;
/// each slot in turn takes the first local of its kind that no slot it interferes with has, the local of a slot it is
/// copied from or to first. IL2NATIVE_NO_SHARE_LOCALS=1: a local per slot.</summary>
internal sealed partial class LowStructure
{
    static readonly bool s_noShareLocals = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SHARE_LOCALS") == "1";
    /// <summary>IL2NATIVE_SHARE_LOCALS_BREAK=1 (SPEC 7 twin, the rule broken): no two slots interfere, so slots live at once
    /// share a local (f1003 fails).</summary>
    static readonly bool s_shareLocalsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_SHARE_LOCALS_BREAK") == "1";

    readonly List<VK> _slotKind = [];
    readonly Dictionary<Node, int> _nodeSlot = [];
    int[] _varSlot = [];

    /// <summary>The value's slot, or -1 when it has no local (on the stack, written again, a parameter, never used).</summary>
    int SlotOf(Node n) => _nodeSlot.TryGetValue(n, out int s) ? s : -1;

    void AllocateLocals()
    {
        // the slots
        _varSlot = new int[B.Vars.Count];
        for (int i = 0; i < _varSlot.Length; i++)
        {
            _varSlot[i] = -1;
            if (_varLocal[i] < 0) { _varSlot[i] = _slotKind.Count; _slotKind.Add(B.Vars[i].Kind); }
        }
        void NodeSlot(Node n)
        {
            if (!n.HasValue || n.Op == Opc.Arg || Remat(n) || _onStack.Contains(n) || _nodeSlot.ContainsKey(n)) return;
            if (!n.IsPhi && Uses(n) == 0) return;
            _nodeSlot[n] = _slotKind.Count;
            _slotKind.Add(n.Kind);
        }
        foreach (var b in B.Blocks)
        {
            foreach (var p in b.Phis) NodeSlot(p);
            foreach (var n in b.Code) NodeSlot(n);
        }
        int ns = _slotKind.Count;
        if (s_noShareLocals || ns == 0)
        {
            Assign(Enumerable.Range(0, ns).Select(_ => -1).ToArray());
            return;
        }

        // each block's accesses, in order
        var events = new Dictionary<Block, List<(int slot, Access a)>>();
        var handlerOf = new Dictionary<Block, Region>();
        foreach (var r in B.Regions) if (r.Kind == RegionKind.Catch && r.Entry != null) handlerOf[r.Entry] = r;
        foreach (var b in B.Blocks) events[b] = Accesses(b, handlerOf.ContainsKey(b));

        // liveness, slot by slot from the blocks that read it first
        var liveIn = new Dictionary<Block, HashSet<int>>();
        var liveOut = new Dictionary<Block, HashSet<int>>();
        var throughout = new Dictionary<Block, HashSet<int>>();
        var defs = new Dictionary<Block, HashSet<int>>();
        // (the slots live at a block's end on an edge that does not set them: a phi of the target is set on its edge)
        var passOut = new Dictionary<Block, HashSet<int>>();
        HashSet<int> Set(Dictionary<Block, HashSet<int>> d, Block b) => d.TryGetValue(b, out var h) ? h : d[b] = [];
        var work = new Stack<(Block b, int slot)>();
        var phiOf = new Dictionary<int, Block>();
        foreach (var b in B.Blocks) foreach (var p in b.Phis) if (SlotOf(p) is int ps and >= 0) phiOf[ps] = b;
        foreach (var b in B.Blocks)
        {
            var d = Set(defs, b);
            foreach (var (slot, a) in events[b])
            {
                if (a == Access.Def) d.Add(slot);
                else if (a == Access.Use && !d.Contains(slot) && Set(liveIn, b).Add(slot)) work.Push((b, slot));
            }
        }
        while (work.Count > 0)
        {
            var (b, slot) = work.Pop();
            bool phi = phiOf.TryGetValue(slot, out var pb) && pb == b;
            foreach (var p in b.Preds)
            {
                Set(liveOut, p).Add(slot);
                if (phi) continue;
                Set(passOut, p).Add(slot);
                if (!defs[p].Contains(slot) && Set(liveIn, p).Add(slot)) work.Push((p, slot));
            }
            if (handlerOf.TryGetValue(b, out var h))
                foreach (var x in _inside.GetValueOrDefault(h.Try!) ?? [])
                {
                    Set(liveOut, x).Add(slot);
                    Set(throughout, x).Add(slot);
                    if (Set(liveIn, x).Add(slot)) work.Push((x, slot));
                }
        }

        // interference: a slot set where another is live
        var inter = new HashSet<int>?[ns];
        void Edge(int a, int c)
        {
            if (a == c || s_shareLocalsBreak) return;
            (inter[a] ??= []).Add(c);
            (inter[c] ??= []).Add(a);
        }
        foreach (var b in B.Blocks)
        {
            var live = new HashSet<int>(liveOut.GetValueOrDefault(b) ?? []);
            var through = throughout.GetValueOrDefault(b);
            var pass = passOut.GetValueOrDefault(b);
            if (through != null) live.UnionWith(through);
            var ev = events[b];
            for (int i = ev.Count - 1; i >= 0; i--)
            {
                var (slot, a) = ev[i];
                if (a == Access.Use) { live.Add(slot); continue; }
                foreach (var l in live) Edge(slot, l);
                // (set on one edge, a slot another edge needs as it was stays live before)
                if (through != null && through.Contains(slot) || a == Access.EdgeDef && pass != null && pass.Contains(slot)) continue;
                live.Remove(slot);
            }
        }
        // (the slots live into the entry hold their zero from there: each is set there)
        var atEntry = liveIn.GetValueOrDefault(B.Blocks[0]);
        if (atEntry != null) foreach (var a in atEntry) foreach (var c in atEntry) Edge(a, c);

        // copies: a slot takes the local of one it is copied from or to, when it can
        var affinity = new Dictionary<int, List<int>>();
        void Affine(int a, int c)
        {
            if (a < 0 || c < 0 || a == c) return;
            if (!affinity.TryGetValue(a, out var la)) affinity[a] = la = [];
            la.Add(c);
            if (!affinity.TryGetValue(c, out var lc)) affinity[c] = lc = [];
            lc.Add(a);
        }
        foreach (var b in B.Blocks)
        {
            foreach (var p in b.Phis) foreach (var v in p.A) Affine(SlotOf(p), SlotOf(v));
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.VarSt && !_skip.Contains(n)) Affine(_varSlot[n.I], SlotOf(n.A[0]));
                else if (n.Op == Opc.VarLd) Affine(_varSlot[n.I], SlotOf(n));
            }
        }

        // greedy: each slot the first local of its kind none of its neighbours has
        var local = new int[ns];
        Array.Fill(local, -1);
        var kindOf = new List<VK>();
        var taken = new HashSet<int>();
        for (int x = 0; x < ns; x++)
        {
            taken.Clear();
            if (inter[x] != null) foreach (var y in inter[x]!) if (local[y] >= 0) taken.Add(local[y]);
            int pick = -1;
            if (affinity.TryGetValue(x, out var aff))
                foreach (var y in aff)
                    if (local[y] >= 0 && !taken.Contains(local[y]) && kindOf[local[y]] == _slotKind[x]) { pick = local[y]; break; }
            if (pick < 0)
                for (int l = 0; l < kindOf.Count; l++)
                    if (kindOf[l] == _slotKind[x] && !taken.Contains(l)) { pick = l; break; }
            if (pick < 0) { pick = kindOf.Count; kindOf.Add(_slotKind[x]); }
            local[x] = pick;
        }
        // (the shared locals, in order of their first slot)
        var index = kindOf.Select(NewLocal).ToArray();
        Assign(local.Select(l => index[l]).ToArray());
    }

    /// <summary>The slots their locals: a shared local's index each, or (-1) a local of its own.</summary>
    void Assign(int[] locals)
    {
        int Local(int slot) => locals[slot] >= 0 ? locals[slot] : NewLocal(_slotKind[slot]);
        for (int i = 0; i < _varSlot.Length; i++) if (_varSlot[i] >= 0) _varLocal[i] = Local(_varSlot[i]);
        foreach (var (n, s) in _nodeSlot) _local[n] = Local(s);
    }

    enum Access : byte { Use, Def, EdgeDef }

    /// <summary>A block's reads and writes of slots, in the order its translation makes them (a phi's write on an edge
    /// apart: it is made on that edge only).</summary>
    List<(int slot, Access a)> Accesses(Block b, bool handlerEntry)
    {
        var ev = new List<(int, Access)>();
        void Use(Node v) { if (SlotOf(v) is int s and >= 0) ev.Add((s, Access.Use)); }
        void Def(int s) { if (s >= 0) ev.Add((s, Access.Def)); }
        if (handlerEntry)
            foreach (var n in b.Code.Where(n => n.Op == Opc.CatchVal).Reverse()) Def(SlotOf(n));
        foreach (var n in b.Code)
        {
            if (_skip.Contains(n) || n.Op == Opc.CatchVal || Remat(n)) continue;
            if (_pre.TryGetValue(n, out var pre)) foreach (var (v, _) in pre) Use(v);
            if (n.IsTerminator)
            {
                if (n.Op == Opc.Switch) Use(n.A[0]);
                // (each edge's phis: their values read, then the phis set; a branch's values were pushed as its operands)
                var edges = new List<List<(Node phi, Node value)>>();
                var seen = new Dictionary<Block, int>();
                foreach (var s in b.Succs)
                {
                    int rank = seen.GetValueOrDefault(s);
                    seen[s] = rank + 1;
                    edges.Add(EdgeCopies(s, PredIndex(b, s, rank)));
                }
                if (n.Op != Opc.Br) foreach (var e in edges) foreach (var (_, v) in e) Use(v);
                // (the last phi set first, as the copies set them)
                foreach (var e in edges) for (int i = e.Count - 1; i >= 0; i--) if (SlotOf(e[i].phi) is int ps and >= 0) ev.Add((ps, Access.EdgeDef));
                break;
            }
            if (n.Op == Opc.VarLd && _varSlot[n.I] >= 0) ev.Add((_varSlot[n.I], Access.Use));
            else if (n.Op == Opc.VarSt) Def(_varSlot[n.I]);
            Def(SlotOf(n));
        }
        return ev;
    }
}
