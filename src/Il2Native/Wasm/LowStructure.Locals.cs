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
/// copied from or to first.</summary>
internal sealed partial class LowStructure
{
    readonly List<VK> _slotKind = [];
    /// <summary>A node's slot by its row (-1: none), and the nodes given one, in the order they were.</summary>
    readonly int[] _nodeSlot;
    readonly List<FNode> _slotted = [];
    int[] _varSlot = [];

    /// <summary>The value's slot, or -1 when it has no local (on the stack, written again, a parameter, never used).</summary>
    int SlotOf(FNode n) => _nodeSlot[n.Ix];

    void AllocateLocals()
    {
        // the slots
        _varSlot = new int[B.Vars.Count];
        for (int i = 0; i < _varSlot.Length; i++)
        {
            _varSlot[i] = -1;
            if (_varLocal[i] < 0) { _varSlot[i] = _slotKind.Count; _slotKind.Add(B.Vars[i].Kind); }
        }
        void NodeSlot(FNode n)
        {
            if (!n.HasValue || n.Op == Opc.Arg || Remat(n) || _onStack[n.Ix] || _nodeSlot[n.Ix] >= 0) return;
            if (!n.IsPhi && Uses(n) == 0) return;
            _nodeSlot[n.Ix] = _slotKind.Count; _slotted.Add(n);
            _slotKind.Add(n.Kind);
        }
        foreach (var b in B.Blocks)
        {
            foreach (var p in b.Phis) NodeSlot(p);
            foreach (var n in b.Code) NodeSlot(n);
        }
        int ns = _slotKind.Count;
        if (ns == 0)
        {
            Assign(Enumerable.Range(0, ns).Select(_ => -1).ToArray());
            return;
        }

        // each block's accesses, in order
        var events = new Dictionary<FBlock, List<(int slot, Access a)>>();
        var handlerOf = new Dictionary<FBlock, FRegion>();
        foreach (var r in B.Regions) if (r.Kind == RegionKind.Catch && !r.Entry.IsNull) handlerOf[r.Entry] = r;
        foreach (var b in B.Blocks) events[b] = Accesses(b, handlerOf.ContainsKey(b));

        // (a function of modest size: the same liveness and interference over bit rows, one per block (DenseInterference))
        // (each slot's neighbours, read as a set only (Greedy): the sets from the thread's pool, cleared and given back after)
        var inter = new HashSet<int>?[ns];
        var pool = t_interPool ??= new Stack<HashSet<int>>();
        int words = (ns + 63) >> 6;
        // (a function of modest size: the neighbours as a bit row per slot, in the thread's array, cleared; Greedy reads only which
        // they are)
        // (a large one too, in an array of its own up to 32 MB: its sets of neighbours were most of the back end's longest item, f449's
        // IlInterpreter.Execute)
        ulong[]? rows = null;
        if ((long)ns * words <= 1 << 16)
        {
            rows = t_interRows is { } tr && tr.Length >= ns * words ? tr : t_interRows = new ulong[Math.Max(ns * words, 1024)];
            Array.Clear(rows, 0, ns * words);
        }
        else if ((long)ns * words <= 1 << 22) rows = new ulong[ns * words];
        void Edge(int a, int c)
        {
            if (a == c) return;
            if (rows != null) { rows[a * words + (c >> 6)] |= 1UL << (c & 63); rows[c * words + (a >> 6)] |= 1UL << (a & 63); return; }
            (inter[a] ??= pool.Count > 0 ? pool.Pop() : []).Add(c);
            (inter[c] ??= pool.Count > 0 ? pool.Pop() : []).Add(a);
        }
        if ((long)B.Blocks.Count * words <= 1 << 18) DenseInterference(ns, words, events, handlerOf, Edge, rows);
        else SparseInterference(events, handlerOf, Edge);
        Greedy(ns, inter, rows, words);
        foreach (var set in inter)
            if (set != null && pool.Count < 4096 && set.EnsureCapacity(0) <= 1024) { set.Clear(); pool.Push(set); }
    }
    [ThreadStatic] static Stack<HashSet<int>>? t_interPool;
    [ThreadStatic] static ulong[]? t_interRows;

    /// <summary>The liveness and interference of the slots, over sets per block.</summary>
    void SparseInterference(Dictionary<FBlock, List<(int slot, Access a)>> events, Dictionary<FBlock, FRegion> handlerOf, Action<int, int> Edge)
    {
        // liveness, slot by slot from the blocks that read it first
        var liveIn = new Dictionary<FBlock, HashSet<int>>();
        var liveOut = new Dictionary<FBlock, HashSet<int>>();
        var throughout = new Dictionary<FBlock, HashSet<int>>();
        var defs = new Dictionary<FBlock, HashSet<int>>();
        // (the slots live at a block's end on an edge that does not set them: a phi of the target is set on its edge)
        var passOut = new Dictionary<FBlock, HashSet<int>>();
        HashSet<int> Set(Dictionary<FBlock, HashSet<int>> d, FBlock b) => d.TryGetValue(b, out var h) ? h : d[b] = [];
        var work = new Stack<(FBlock b, int slot)>();
        var phiOf = new Dictionary<int, FBlock>();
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
        // (one live set, refilled per block: only its members are read)
        var live = new HashSet<int>();
        foreach (var b in B.Blocks)
        {
            live.Clear();
            if (liveOut.TryGetValue(b, out var lo)) live.UnionWith(lo);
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
    }

    /// <summary>SparseInterference's liveness and interference over bit rows (a row of words per block, indexed by the block's place
    /// in the body): the same sets, so the same edges (only the edges' set matters).</summary>
    /// <remarks>With the neighbours as bit rows (<paramref name="rows"/>), a slot set takes the live row into its own row whole, and the rows
    /// are made symmetric after: the same edges as Edge's, a word at a time.</remarks>
    void DenseInterference(int ns, int w, Dictionary<FBlock, List<(int slot, Access a)>> events, Dictionary<FBlock, FRegion> handlerOf, Action<int, int> Edge, ulong[]? rows)
    {
        int nb = B.Blocks.Count;
        var bix = new Dictionary<FBlock, int>(nb);
        for (int i = 0; i < nb; i++) bix[B.Blocks[i]] = i;
        var liveIn = new ulong[nb * w]; var liveOut = new ulong[nb * w]; var throughout = new ulong[nb * w];
        var defs = new ulong[nb * w]; var passOut = new ulong[nb * w];
        static bool Has(ulong[] a, int row, int w, int x) => (a[row * w + (x >> 6)] & (1UL << (x & 63))) != 0;
        static bool Add(ulong[] a, int row, int w, int x) { ref ulong v = ref a[row * w + (x >> 6)]; ulong bit = 1UL << (x & 63); if ((v & bit) != 0) return false; v |= bit; return true; }
        // (the slots a block's phis set: phiOf as in the sparse walk, the last block with a phi of the slot)
        var phiOf = new Dictionary<int, FBlock>();
        foreach (var b in B.Blocks) foreach (var p in b.Phis) if (SlotOf(p) is int ps and >= 0) phiOf[ps] = b;
        var phis = new ulong[nb * w];
        foreach (var (ps, pb) in phiOf) Add(phis, bix[pb], w, ps);
        // (the slots new in a block's live-in not yet carried to its predecessors (and, a handler's entry, to its try's blocks): all of a
        // block's at once, a word at a time, where the sparse walk carried each slot alone; the same sets at the end, as each slot's
        // walk is the others' and only adds)
        var pending = new ulong[nb * w];
        var queued = new bool[nb];
        var queue = new Queue<int>();
        var preds = new int[nb][];
        var inside = new int[nb][];
        for (int i = 0; i < nb; i++)
        {
            var b = B.Blocks[i];
            var pr = preds[i] = new int[b.Preds.Count];
            for (int k = 0; k < pr.Length; k++) pr[k] = bix[b.Preds[k]];
            if (handlerOf.TryGetValue(b, out var h) && _inside.GetValueOrDefault(h.Try!) is { } xs)
            {
                var ins = inside[i] = new int[xs.Count];
                int n = 0;
                foreach (var x in xs) ins[n++] = bix[x];
            }
        }
        for (int i = 0; i < nb; i++)
        {
            var b = B.Blocks[i];
            foreach (var (slot, a) in events[b])
            {
                if (a == Access.Def) Add(defs, i, w, slot);
                else if (a == Access.Use && !Has(defs, i, w, slot) && Add(liveIn, i, w, slot)) Add(pending, i, w, slot);
            }
            if (!queued[i]) for (int k = 0; k < w; k++) if (pending[i * w + k] != 0) { queued[i] = true; queue.Enqueue(i); break; }
        }
        var d = new ulong[w];
        while (queue.Count > 0)
        {
            int bi = queue.Dequeue();
            queued[bi] = false;
            for (int k = 0; k < w; k++) { d[k] = pending[bi * w + k]; pending[bi * w + k] = 0; }
            foreach (int pi in preds[bi])
            {
                bool more = false;
                for (int k = 0; k < w; k++)
                {
                    ulong x = d[k];
                    if (x == 0) continue;
                    liveOut[pi * w + k] |= x;
                    x &= ~phis[bi * w + k];
                    passOut[pi * w + k] |= x;
                    ulong add = x & ~defs[pi * w + k] & ~liveIn[pi * w + k];
                    if (add == 0) continue;
                    liveIn[pi * w + k] |= add; pending[pi * w + k] |= add; more = true;
                }
                if (more && !queued[pi]) { queued[pi] = true; queue.Enqueue(pi); }
            }
            if (inside[bi] is { } ins)
                foreach (int xi in ins)
                {
                    bool more = false;
                    for (int k = 0; k < w; k++)
                    {
                        ulong x = d[k];
                        if (x == 0) continue;
                        liveOut[xi * w + k] |= x;
                        throughout[xi * w + k] |= x;
                        ulong add = x & ~liveIn[xi * w + k];
                        if (add == 0) continue;
                        liveIn[xi * w + k] |= add; pending[xi * w + k] |= add; more = true;
                    }
                    if (more && !queued[xi]) { queued[xi] = true; queue.Enqueue(xi); }
                }
        }
        var live = new ulong[w];
        for (int i = 0; i < nb; i++)
        {
            var b = B.Blocks[i];
            for (int k = 0; k < w; k++) live[k] = liveOut[i * w + k] | throughout[i * w + k];
            var ev = events[b];
            for (int e = ev.Count - 1; e >= 0; e--)
            {
                var (slot, a) = ev[e];
                if (a == Access.Use) { live[slot >> 6] |= 1UL << (slot & 63); continue; }
                if (rows != null) { int at = slot * w; for (int k = 0; k < w; k++) rows[at + k] |= live[k]; }
                else
                    for (int k = 0; k < w; k++)
                        for (ulong bits = live[k]; bits != 0; bits &= bits - 1)
                            Edge(slot, k * 64 + System.Numerics.BitOperations.TrailingZeroCount(bits));
                if (Has(throughout, i, w, slot) || a == Access.EdgeDef && Has(passOut, i, w, slot)) continue;
                live[slot >> 6] &= ~(1UL << (slot & 63));
            }
        }
        // (the slots live into the entry hold their zero from there: each is set there)
        for (int k = 0; k < w; k++)
            for (ulong bits = liveIn[k]; bits != 0; bits &= bits - 1)
            {
                int a = k * 64 + System.Numerics.BitOperations.TrailingZeroCount(bits);
                if (rows != null) { int at = a * w; for (int k2 = 0; k2 < w; k2++) rows[at + k2] |= liveIn[k2]; continue; }
                for (int k2 = 0; k2 < w; k2++)
                    for (ulong b2 = liveIn[k2]; b2 != 0; b2 &= b2 - 1) Edge(a, k2 * 64 + System.Numerics.BitOperations.TrailingZeroCount(b2));
            }
        if (rows == null) return;
        // (symmetric, and no slot its own neighbour: Edge's rows)
        for (int a = 0; a < ns; a++)
        {
            rows[a * w + (a >> 6)] &= ~(1UL << (a & 63));
            for (int k = 0; k < w; k++)
                for (ulong bits = rows[a * w + k]; bits != 0; bits &= bits - 1)
                {
                    int c = k * 64 + System.Numerics.BitOperations.TrailingZeroCount(bits);
                    rows[c * w + (a >> 6)] |= 1UL << (a & 63);
                }
        }
    }

    /// <summary>The slots' locals from their interference and copies.</summary>
    void Greedy(int ns, HashSet<int>?[] inter, ulong[]? rows, int words)
    {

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
                if (n.Op == Opc.VarSt && !_skip[n.Ix]) Affine(_varSlot[n.I], SlotOf(n.A[0]));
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
            if (rows != null)
            {
                for (int k = 0; k < words; k++)
                    for (ulong bits = rows[x * words + k]; bits != 0; bits &= bits - 1)
                    {
                        int y = k * 64 + System.Numerics.BitOperations.TrailingZeroCount(bits);
                        if (local[y] >= 0) taken.Add(local[y]);
                    }
            }
            else if (inter[x] != null) foreach (var y in inter[x]!) if (local[y] >= 0) taken.Add(local[y]);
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
        foreach (var n in _slotted) _local[n.Ix] = Local(_nodeSlot[n.Ix]);
    }

    enum Access : byte { Use, Def, EdgeDef }

    /// <summary>A block's reads and writes of slots, in the order its translation makes them (a phi's write on an edge
    /// apart: it is made on that edge only).</summary>
    List<(int slot, Access a)> Accesses(FBlock b, bool handlerEntry)
    {
        var ev = new List<(int, Access)>();
        void Use(FNode v) { if (SlotOf(v) is int s and >= 0) ev.Add((s, Access.Use)); }
        void Def(int s) { if (s >= 0) ev.Add((s, Access.Def)); }
        if (handlerEntry)
            foreach (var n in b.Code.Where(n => n.Op == Opc.CatchVal).Reverse()) Def(SlotOf(n));
        foreach (var n in b.Code)
        {
            if (_skip[n.Ix] || n.Op == Opc.CatchVal || Remat(n)) continue;
            if (PreOf(n) is { } pre) foreach (var (v, _) in pre) Use(v);
            if (n.IsTerminator)
            {
                if (n.Op == Opc.Switch) Use(n.A[0]);
                // (each edge's phis: their values read, then the phis set; a branch's values were pushed as its operands)
                var edges = new List<List<(FNode phi, FNode value)>>();
                var seen = new Dictionary<FBlock, int>();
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
