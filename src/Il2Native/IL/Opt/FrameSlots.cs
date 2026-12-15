#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Struct values in variables (section 5). A struct local or temporary lives in the function's frame on the shadow
/// stack, so that its address can be taken; most never have it taken by anything but the code that reads and writes
/// their fields. This pass finds the frame slots (lowering records each variable's place: LowFunction.FrameSlots) whose
/// address goes nowhere but into loads, stores and copies of constant size, and gives each field of such a slot a
/// variable of its own: the loads and stores become reads and writes of it, a copy between two such slots becomes moves
/// of variables, a copy to or from memory becomes the loads or stores of the fields. A call that takes such an address
/// and is small and cannot throw is inlined first (Inliner.Expand), so that the address stays here. When no slot is left
/// in memory the frame goes: no stack pointer traffic, no clearing.
///
/// What is followed: the frame base (the prologue's `sp - size`, stored once), the base plus or minus constants, and the
/// variables lowering keeps those in (stored once, before every read: Graph.SingleStores; a variable stored twice is an
/// address that got away). An address that reaches anything else (a call, a store as a value, arithmetic with a
/// variable, a phi) takes its slot out; one outside every slot takes the whole frame out.
/// </summary>
public static class FrameSlots
{
    /// <summary>The nodes of a callee given a frame's address that is inlined for it (the back end's instructions were
    /// counted; a node is about one).</summary>
    const int MaxInlinedBody = 64;

    sealed class Cell { public int Off, Width, Var = -1; public bool Flt, Int; }

    /// <summary>What the frame's addresses go into: accesses (offset in the frame, width, float), copies (a side not in
    /// the frame -1), fills of zero, the offsets that got away and the calls to inline.</summary>
    sealed class Scan
    {
        public bool Bail;
        public readonly List<(Node n, int off, int width, bool flt)> Acc = [];
        public readonly List<(Node n, int dst, int src, int len)> Copies = [];
        public readonly List<(Node n, int dst, int len)> Fills = [];
        public readonly HashSet<int> Escaped = [];
        public readonly List<(Node call, LowFunction g)> InlineSites = [];
    }

    /// <summary>The prologue lowering writes: `g = sp; entry = g; base = g - size; sp = base; fill(base, 0, size)`.</summary>
    sealed record Prologue(Node Get, Node Base, Node SetSp, Node? Fill, int Size);

    /// <summary>Every function's frame. Returns the functions it changed.</summary>
    public static HashSet<LowFunction> Run(LowModule m, HashSet<LowFunction> mayThrow)
    {
        var changed = new HashSet<LowFunction>();
        if (m.StackPointer == null) return changed;
        // (a function inlines callees given its frame's address, and what they call in turn, as this pass leaves them: by
        // levels of the call graph, callees first, each level on every core; a recursion's functions in rounds, below)
        var fns = Graph.Scans(m);
        var fs = new List<LowFunction>(fns.Count);
        foreach (var f in fns) if (!(f.Body == null || f.ForwardTo != null || f.IsImport || f.Dead)) fs.Add(f);
        var at = new Dictionary<LowFunction, int>(fs.Count);
        for (int i = 0; i < fs.Count; i++) at[fs[i]] = i;
        var deps = new List<int>[fs.Count];
        for (int i = 0; i < fs.Count; i++)
        {
            var l = new List<int>();
            foreach (var g in fs[i].CallScan!.Calls) if (at.TryGetValue(g, out int k) && !l.Contains(k)) l.Add(k);
            deps[i] = l;
        }
        var did = new bool[fs.Count];
        var logs = new LowModule.ScopeLog?[fs.Count];
        var busy = new HashSet<LowFunction>();
        var run = new List<int>();
        var pending = new List<int>();
        var waiting = new HashSet<int>();
        Il2Native.IL.Probe.Count("fs runs");
        foreach (var level in Graph.Levels(fs.Count, i => deps[i]))
        {
            // A level's functions on every core, in rounds: each alone (a unit of one) in the first, and the members of its
            // recursions that have a frame (the others this pass leaves as they are) each in the first round after every
            // fellow with a frame it calls has run: it reads them as they leave this pass, as it would after them one after
            // the other. Where such fellows call each other round, the first of them in list order runs alone and reads the
            // others as they are (with their frames: none can be inlined), as it did when it ran first. In a round no member
            // reads one running in it (busy); the others do not change in it. Every round's inline scopes are made the
            // module's in list order after it.
            run.Clear();
            pending.Clear();
            waiting.Clear();
            foreach (var u in level) if (u.Length == 1) run.Add(u[0]);
            foreach (var u in level)
                if (u.Length > 1)
                    foreach (int i in u) if (Framed(m, fs[i])) { pending.Add(i); waiting.Add(i); }
            while (true)
            {
                busy.Clear();
                int before = run.Count;
                foreach (int i in pending)
                {
                    bool ready = true;
                    foreach (int k in deps[i]) if (k != i && waiting.Contains(k)) { ready = false; break; }
                    if (ready) run.Add(i);
                }
                if (run.Count == before && pending.Count > 0) run.Add(pending[0]);
                for (int k = before; k < run.Count; k++) { busy.Add(fs[run[k]]); waiting.Remove(run[k]); }
                pending.RemoveAll(i => !waiting.Contains(i));
                if (run.Count == 0) break;
                Round(m, fs, run, busy, did, logs, mayThrow);
                run.Clear();
            }
        }
        for (int i = 0; i < fs.Count; i++) if (did[i]) changed.Add(fs[i]);
        return changed;
    }

    /// <summary>A function this pass may change: one with frame slots to promote.</summary>
    static bool Framed(LowModule m, LowFunction f) => !f.NoFramePromotion && f.FrameSlots is { Count: > 0 } && m.StackPointer != null;

    static bool CanInline(LowFunction g, HashSet<LowFunction> mayThrow) =>
        !g.IsImport && g.ForwardTo == null && g.Body != null && Inliner.Size(g.Body) <= MaxInlinedBody
        && (!mayThrow.Contains(g) && Inliner.Inlinable(g, mayThrow) || g.InlineHint && Inliner.InlinableHinted(g));

    /// <summary>One round: the functions of run, each against the bodies as the round starts (none of busy read), on every
    /// core; their new inline scopes made the module's in run's order after.</summary>
    static void Round(LowModule m, List<LowFunction> fs, List<int> run, HashSet<LowFunction> busy, bool[] did, LowModule.ScopeLog?[] logs, HashSet<LowFunction> mayThrow)
    {
        bool Job(int i)
        {
            var f = fs[i];
            try { return Promote(m, f, mayThrow, busy); }
            catch (Exception e) when (e is not InvalidOperationException) { throw new InvalidOperationException($"frame slots of {f.Name}: {e.Message}", e); }
        }
        long _p = Il2Native.IL.Probe.T0();
        if (run.Count == 1) { int i = run[0]; did[i] |= Job(i); Il2Native.IL.Probe.A("fs round 1", _p); return; }
        try {
        Work.Each(run.Count, k => { int i = run[k]; logs[i] = LowModule.WithLocalScopes(() => { if (Job(i)) did[i] = true; }); }, 1);
        foreach (int i in run)
            if (logs[i] is { } log) { m.ResolveScopes(fs[i].Body!, log); logs[i] = null; }
        } finally { Il2Native.IL.Probe.A(run.Count < 16 ? "fs round <16" : "fs round", _p); }
    }

    /// <summary>One function's frame: its callees given a frame address inlined (three rounds at most), then its slots
    /// promoted. Returns whether the function changed.</summary>
    public static bool Promote(LowModule m, LowFunction f, HashSet<LowFunction> mayThrow, HashSet<LowFunction>? busy = null)
    {
        if (f.NoFramePromotion || f.FrameSlots == null || f.FrameSlots.Count == 0 || m.StackPointer == null) return false;
        var body = f.Body!;
        Inliner.HandlerUses.Clear();
        bool any = false;
        for (int round = 0; round < 4; round++)
        {
            if (FindPrologue(body, m.StackPointer) is not { } pro) return any;
            // (the frame's addresses as values: the variables lowering keeps them in read as what they hold)
            if (Graph.ForwardStores(body) | Graph.SingleStores(body)) { Graph.RemoveDead(body); any = true; }
            var scan = ScanFrame(f, pro, mayThrow, busy);
            if (scan.Bail) return any;
            if (scan.InlineSites.Count > 0 && round < 3)
            {
                bool inlined = false;
                foreach (var (call, g) in scan.InlineSites)
                    if (call.Block != null && call.Block.Code.Contains(call) && Inliner.Expand(m, f, call, g)) inlined = true;
                if (!inlined) return Rewrite(f, body, scan, pro, m.StackPointer) || any;
                Inliner.Tidy(body);
                any = true;
                continue;
            }
            return Rewrite(f, body, scan, pro, m.StackPointer) || any;
        }
        return any;
    }

    static bool Plain(Node n, out int v)
    {
        v = 0;
        if (n is not { Op: Opc.Const, X: null, Kind: VK.I32 }) return false;
        v = (int)n.I;
        return true;
    }

    static Prologue? FindPrologue(Body body, LowGlobal sp)
    {
        var entry = body.Blocks[0];
        Node? get = null, bas = null, set = null, fill = null;
        int size = 0;
        foreach (var n in entry.Code)
        {
            if (get == null) { if (n is { Op: Opc.Lo, L: LOp.GlobalGet } && n.X == sp) get = n; continue; }
            if (bas == null) { if (n is { Op: Opc.Lo, L: LOp.I32Sub } && n.A[0] == get && Plain(n.A[1], out size) && size > 0) bas = n; continue; }
            if (set == null) { if (n is { Op: Opc.Lo, L: LOp.GlobalSet } && n.X == sp) { if (n.A[0] != bas) return null; set = n; } continue; }
            if (n is { Op: Opc.Lo, L: LOp.MemoryFill } && Plain(n.A[1], out int z) && z == 0 && Plain(n.A[2], out int len) && len == size && IsBase(n.A[0])) { fill = n; break; }
        }
        bool IsBase(Node a) => a == bas || a.Op == Opc.VarLd && entry.Code.Any(s => s.Op == Opc.VarSt && s.I == a.I && s.A[0] == bas);
        if (get == null || bas == null || set == null) return null;
        return new Prologue(get, bas, set, fill, size);
    }

    static (int width, bool flt) AccessOf(LOp op) => op switch
    {
        LOp.I32Load or LOp.I32Store => (4, false),
        LOp.F32Load or LOp.F32Store => (4, true),
        LOp.I64Load or LOp.I64Store => (8, false),
        LOp.F64Load or LOp.F64Store => (8, true),
        LOp.I32Load8S or LOp.I32Load8U or LOp.I32Store8 => (1, false),
        LOp.I32Load16S or LOp.I32Load16U or LOp.I32Store16 => (2, false),
        _ => (0, false), // (a 64-bit access of part of a word, an atomic: the slot stays in memory)
    };

    static Scan ScanFrame(LowFunction f, Prologue pro, HashSet<LowFunction> mayThrow, HashSet<LowFunction>? busy)
    {
        var body = f.Body!;
        var scan = new Scan();
        // the frame offset of each address node: the base, and the base plus or minus constants (in definition order:
        // an operand's block dominates its use's, and the blocks' list puts a loop's body after its header)
        var addr = new Dictionary<Node, int> { [pro.Base] = 0 };
        for (bool grew = true; grew && !scan.Bail;)
        {
            grew = false;
            foreach (var n in body.Nodes())
            {
                if (n.Op != Opc.Lo || addr.ContainsKey(n) || n.A.Length != 2) continue;
                int k;
                if (n.L == LOp.I32Add && addr.TryGetValue(n.A[0], out int a) && Plain(n.A[1], out int c)) k = a + c;
                else if (n.L == LOp.I32Add && addr.TryGetValue(n.A[1], out a) && Plain(n.A[0], out c)) k = a + c;
                else if (n.L == LOp.I32Sub && addr.TryGetValue(n.A[0], out a) && Plain(n.A[1], out c)) k = a - c;
                else continue;
                if (k < 0 || k >= pro.Size) { scan.Bail = true; break; }
                addr[n] = k;
                grew = true;
            }
        }
        if (scan.Bail) return scan;
        var sites = new HashSet<Node>();
        foreach (var b in body.Blocks)
            foreach (var n in b.PhisThenCode())
            {
                if (n == pro.SetSp || n == pro.Fill) continue;
                for (int i = 0; i < n.A.Length; i++)
                {
                    if (!addr.TryGetValue(n.A[i], out int k)) continue;
                    if (addr.ContainsKey(n)) continue; // (an address made of it: followed itself)
                    if (n.Op == Opc.Lo && LOps.IsLoad(n.L) && i == 0 && !LOps.IsAtomicRmw(n.L))
                    {
                        var (w, flt) = AccessOf(n.L);
                        scan.Acc.Add((n, k + (int)n.I, w, flt));
                        continue;
                    }
                    if (n.Op == Opc.Lo && LOps.IsStore(n.L) && i == 0)
                    {
                        var (w, flt) = AccessOf(n.L);
                        scan.Acc.Add((n, k + (int)n.I, w, flt));
                        continue;
                    }
                    if (n.Op == Opc.Lo && n.L == LOp.MemoryCopy && i < 2 && Plain(n.A[2], out int len) && len > 0)
                    {
                        // (recorded once, from its first frame operand)
                        if (i == 0 || !addr.ContainsKey(n.A[0]))
                            scan.Copies.Add((n, addr.TryGetValue(n.A[0], out int d) ? d : -1, addr.TryGetValue(n.A[1], out int s) ? s : -1, len));
                        continue;
                    }
                    if (n.Op == Opc.Lo && n.L == LOp.MemoryFill && i == 0 && Plain(n.A[1], out int z) && z == 0 && Plain(n.A[2], out len) && len > 0)
                    {
                        scan.Fills.Add((n, k, len));
                        continue;
                    }
                    scan.Escaped.Add(k);
                    // (a fellow running in the same round is not read: Run)
                    if (n.Op == Opc.Call && n.X is LowFunction g && g != f && !(busy != null && busy.Contains(g)) && CanInline(g, mayThrow) && sites.Add(n))
                        scan.InlineSites.Add((n, g));
                }
            }
        return scan;
    }

    static bool Rewrite(LowFunction f, Body body, Scan scan, Prologue pro, LowGlobal sp)
    {
        var slots = f.FrameSlots!.Distinct().OrderBy(s => s.off).ToArray();
        for (int i = 1; i < slots.Length; i++) if (slots[i - 1].off + slots[i - 1].size > slots[i].off) return false;
        int SlotOf(int k)
        {
            int lo = 0, hi = slots.Length - 1, r = -1;
            while (lo <= hi) { int mid = (lo + hi) / 2; if (slots[mid].off <= k) { r = mid; lo = mid + 1; } else hi = mid - 1; }
            return r >= 0 && k < slots[r].off + slots[r].size ? r : -1;
        }
        int End(int s) => slots[s].off + slots[s].size;
        var poison = new bool[slots.Length];
        foreach (var k in scan.Escaped) { int s = SlotOf(k); if (s < 0) return false; poison[s] = true; }
        foreach (var a in scan.Acc) if (SlotOf(a.off) < 0) return false;
        foreach (var c in scan.Copies) if (c.dst >= 0 && SlotOf(c.dst) < 0 || c.src >= 0 && SlotOf(c.src) < 0) return false;
        foreach (var c in scan.Fills) if (SlotOf(c.dst) < 0) return false;

        // The cells: each access's bytes one cell, a slot whose accesses overlap otherwise left in memory; what one side
        // of a copy has as a cell the other side gets too, then whole words where neither has any; a cell read both as a
        // float and as an integer leaves its slot in memory (the back end's bits of a NaN are not promised).
        var cells = new SortedDictionary<int, Cell>();
        bool again = true;
        void Poison(int s) { if (!poison[s]) { poison[s] = true; again = true; } }
        Cell? At(int k)
        {
            for (int w = 0; w < 8; w++)
                if (cells.TryGetValue(k - w, out var c)) return c.Off + c.Width > k ? c : null;
            return null;
        }
        bool Free(int off, int width) { for (int k = off; k < off + width; k++) if (At(k) != null) return false; return true; }
        // (a cell is at most 8 bytes wide: those that reach into [from, to) start in [from - 7, to); found by offset, in
        // offset order, not by a walk of every cell, which made a frame of many slots and copies quadratic)
        List<Cell> In(int from, int to)
        {
            if ((long)to - from + 7 > 4L * cells.Count) return cells.Values.Where(c => c.Off + c.Width > from && c.Off < to).ToList();
            var l = new List<Cell>();
            for (int k = from - 7; k < to; k++)
                if (cells.TryGetValue(k, out var c) && c.Off + c.Width > from) l.Add(c);
            return l;
        }

        while (again)
        {
            again = false;
            cells.Clear();
            foreach (var a in scan.Acc)
            {
                int s = SlotOf(a.off);
                if (poison[s]) continue;
                if (a.width == 0 || a.off + a.width > End(s)) { Poison(s); continue; }
                if (cells.TryGetValue(a.off, out var c)) { if (c.Width != a.width) { Poison(s); continue; } }
                else if (!Free(a.off, a.width)) { Poison(s); continue; }
                else cells[a.off] = c = new Cell { Off = a.off, Width = a.width };
                if (a.flt) c.Flt = true; else c.Int = true;
            }
            foreach (var c in scan.Copies)
            {
                if (c.dst >= 0 && c.dst + c.len > End(SlotOf(c.dst))) Poison(SlotOf(c.dst));
                if (c.src >= 0 && c.src + c.len > End(SlotOf(c.src))) Poison(SlotOf(c.src));
                if (c.dst >= 0 && c.src >= 0 && SlotOf(c.dst) == SlotOf(c.src)) Poison(SlotOf(c.dst));
            }
            foreach (var c in scan.Fills) if (c.dst + c.len > End(SlotOf(c.dst))) Poison(SlotOf(c.dst));
            if (again) continue;
            bool grew = true;
            while (grew && !again)
            {
                grew = false;
                foreach (var c in scan.Copies)
                {
                    bool d = c.dst >= 0 && !poison[SlotOf(c.dst)], s = c.src >= 0 && !poison[SlotOf(c.src)];
                    for (int side = 0; side < 2 && !again; side++)
                    {
                        bool mine = side == 0 ? s : d, other = side == 0 ? d : s;
                        int from = side == 0 ? c.src : c.dst, to = side == 0 ? c.dst : c.src;
                        if (!mine) continue;
                        foreach (var cell in In(from, from + c.len))
                        {
                            if (cell.Off < from || cell.Off + cell.Width > from + c.len) { Poison(SlotOf(from)); break; }
                            if (!other) continue;
                            int po = cell.Off - from + to;
                            if (cells.TryGetValue(po, out var peer))
                            {
                                if (peer.Width != cell.Width) { Poison(SlotOf(to)); break; }
                                if (peer.Flt != cell.Flt || peer.Int != cell.Int) { peer.Flt = cell.Flt |= peer.Flt; peer.Int = cell.Int |= peer.Int; grew = true; }
                            }
                            else if (!Free(po, cell.Width)) { Poison(SlotOf(to)); break; }
                            else { cells[po] = new Cell { Off = po, Width = cell.Width, Flt = cell.Flt, Int = cell.Int }; grew = true; }
                        }
                    }
                }
                if (again || grew) continue;
                foreach (var c in scan.Copies)
                {
                    for (int side = 0; side < 2; side++)
                    {
                        int from = side == 0 ? c.src : c.dst;
                        if (from < 0 || poison[SlotOf(from)]) continue;
                        for (int k = from; k < from + c.len;)
                        {
                            if (At(k) is { } have) { k = have.Off + have.Width; continue; }
                            int w = k % 8 == 0 && k + 8 <= from + c.len && Free(k, 8) ? 8 : k % 4 == 0 && k + 4 <= from + c.len && Free(k, 4) ? 4 : 0;
                            if (w == 0) { Poison(SlotOf(from)); break; }
                            cells[k] = new Cell { Off = k, Width = w, Int = true };
                            grew = true;
                            k += w;
                        }
                    }
                }
            }
            if (again) continue;
            foreach (var c in cells.Values) if (c.Flt && c.Int) Poison(SlotOf(c.Off));
            foreach (var c in scan.Fills)
                if (!poison[SlotOf(c.dst)])
                    foreach (var cell in In(c.dst, c.dst + c.len))
                        if (cell.Off < c.dst || cell.Off + cell.Width > c.dst + c.len) { Poison(SlotOf(c.dst)); break; }
        }
        foreach (var k in cells.Keys.ToList()) if (poison[SlotOf(k)]) cells.Remove(k);

        bool changed = false;
        if (cells.Count > 0)
        {
            // (a variable starts at zero, as the frame did after the prologue's fill)
            foreach (var c in cells.Values)
            {
                c.Var = body.Vars.Count;
                body.Vars.Add(new Var { Kind = c.Width == 8 ? c.Flt ? VK.F64 : VK.I64 : c.Width == 4 && c.Flt ? VK.F32 : VK.I32, ArgIndex = -1 });
            }
            Node New(Node at, Opc op, VK kind, params Node[] a) => new() { Op = op, Kind = kind, A = a, Block = at.Block, Id = body.NextId(), Pos = at.Pos, Scope = at.Scope };
            Node Const(Node at, VK kind, long v = 0) { var c = New(at, Opc.Const, kind); c.I = v; return c; }
            Node Lo(Node at, LOp op, VK kind, params Node[] a) { var c = New(at, Opc.Lo, kind, a); c.L = op; return c; }
            var before = new Dictionary<Node, List<Node>>();
            var replace = new Dictionary<Node, List<Node>>();
            void Before(Node at, Node x) { if (!before.TryGetValue(at, out var l)) before[at] = l = []; l.Add(x); }
            foreach (var a in scan.Acc)
            {
                if (!cells.TryGetValue(a.off, out var cell)) continue;
                var n = a.n;
                if (LOps.IsLoad(n.L))
                {
                    // (the load itself becomes the variable's read, or its sign's extension: its uses stay)
                    if (n.L is LOp.I32Load8S or LOp.I32Load16S)
                    {
                        var rd = New(n, Opc.VarLd, VK.I32); rd.I = cell.Var;
                        Before(n, rd);
                        n.L = n.L == LOp.I32Load8S ? LOp.I32Extend8S : LOp.I32Extend16S; n.A = [rd]; n.I = 0; n.Sub = 0; n.X = null;
                    }
                    else { n.Op = Opc.VarLd; n.L = LOp.None; n.A = []; n.I = cell.Var; n.Sub = 0; n.X = null; }
                }
                else
                {
                    var v = n.A[1];
                    // (a narrow store keeps the bits it writes: the variable holds what a load of them gives unsigned)
                    if (n.L is LOp.I32Store8 or LOp.I32Store16)
                    {
                        var mask = Const(n, VK.I32, n.L == LOp.I32Store8 ? 255 : 65535);
                        var and = Lo(n, LOp.I32And, VK.I32, v, mask);
                        Before(n, mask); Before(n, and);
                        v = and;
                    }
                    n.Op = Opc.VarSt; n.L = LOp.None; n.A = [v]; n.I = cell.Var; n.Sub = 0; n.X = null;
                }
                changed = true;
            }
            static LOp LoadOf(Cell c) => c.Width == 8 ? c.Flt ? LOp.F64Load : LOp.I64Load : c.Width == 4 ? c.Flt ? LOp.F32Load : LOp.I32Load : c.Width == 2 ? LOp.I32Load16U : LOp.I32Load8U;
            static LOp StoreOf(Cell c) => c.Width == 8 ? c.Flt ? LOp.F64Store : LOp.I64Store : c.Width == 4 ? c.Flt ? LOp.F32Store : LOp.I32Store : c.Width == 2 ? LOp.I32Store16 : LOp.I32Store8;
            foreach (var cp in scan.Copies)
            {
                bool d = cp.dst >= 0 && !poison[SlotOf(cp.dst)], s = cp.src >= 0 && !poison[SlotOf(cp.src)];
                if (!d && !s) continue;
                var n = cp.n;
                var code = new List<Node>();
                // (all of the source read first, then the destination written: as the copy does)
                var reads = new List<(Cell cell, Node v)>();
                foreach (var c in In(s ? cp.src : cp.dst, (s ? cp.src : cp.dst) + cp.len))
                {
                    int rel = c.Off - (s ? cp.src : cp.dst);
                    Node v;
                    if (s) { v = New(n, Opc.VarLd, c.Width == 8 ? c.Flt ? VK.F64 : VK.I64 : c.Width == 4 && c.Flt ? VK.F32 : VK.I32); v.I = c.Var; }
                    else { v = Lo(n, LoadOf(c), c.Width == 8 ? c.Flt ? VK.F64 : VK.I64 : c.Width == 4 && c.Flt ? VK.F32 : VK.I32, n.A[1]); v.I = rel; }
                    code.Add(v);
                    reads.Add((c, v));
                }
                foreach (var (c, v) in reads)
                {
                    int rel = c.Off - (s ? cp.src : cp.dst);
                    if (d) { var st = New(n, Opc.VarSt, VK.Void, v); st.I = cells[cp.dst + rel].Var; code.Add(st); }
                    else { var st = Lo(n, StoreOf(c), VK.Void, n.A[0], v); st.I = rel; st.Sub = 0; code.Add(st); }
                }
                replace[n] = code;
                changed = true;
            }
            foreach (var fi in scan.Fills)
            {
                if (poison[SlotOf(fi.dst)]) continue;
                var n = fi.n;
                var code = new List<Node>();
                foreach (var c in In(fi.dst, fi.dst + fi.len))
                {
                    var z = Graph.Zero(body, c.Width == 8 ? c.Flt ? VK.F64 : VK.I64 : c.Width == 4 && c.Flt ? VK.F32 : VK.I32, n.Block, n.Pos, n.Scope)!;
                    var st = New(n, Opc.VarSt, VK.Void, z); st.I = c.Var;
                    code.Add(z); code.Add(st);
                }
                replace[n] = code;
                changed = true;
            }
            if (before.Count > 0 || replace.Count > 0)
                foreach (var b in body.Blocks)
                {
                    var o = new List<Node>(b.Code.Count + 8);
                    foreach (var n in b.Code)
                    {
                        if (before.TryGetValue(n, out var pre)) o.AddRange(pre);
                        if (replace.TryGetValue(n, out var code)) o.AddRange(code);
                        else o.Add(n);
                    }
                    b.Code.Clear();
                    b.Code.AddRange(o);
                }
            Graph.RemoveDead(body);
        }

        // The whole frame: when nothing reads the base any more but the prologue (its stack pointer and its fill), and the
        // stack pointer is read nowhere else and written only back to what the prologue read (each return's), the frame
        // goes: a stackalloc's moves of the stack pointer keep it.
        var uses = Graph.Uses(body);
        if (pro.Fill != null && pro.Fill.A[0] != pro.Base) return changed;
        if (uses.GetValueOrDefault(pro.Base) != (pro.Fill != null ? 2 : 1)) return changed;
        // (the variable the prologue keeps the entry's stack pointer in, and what reads it)
        long entryVar = -1;
        foreach (var n in body.Blocks[0].Code) if (n.Op == Opc.VarSt && n.A[0] == pro.Get) { entryVar = n.I; break; }
        var entryReads = new HashSet<Node>();
        foreach (var n in body.Nodes())
        {
            if (n.Op == Opc.VarSt && n.I == entryVar && n.A[0] != pro.Get) return changed;
            if (n.Op == Opc.VarLd && n.I == entryVar) entryReads.Add(n);
        }
        var restores = new List<Node>();
        foreach (var n in body.Nodes())
        {
            if (n.Op == Opc.Lo && n.X == sp && n != pro.Get && n != pro.SetSp)
            {
                if (n.L == LOp.GlobalSet && (n.A[0] == pro.Get || entryReads.Contains(n.A[0]))) { restores.Add(n); continue; }
                return changed;
            }
            if (n.X == sp) continue;
            foreach (var a in n.A)
                if (a == pro.Get && n != pro.Base && !(n.Op == Opc.VarSt && n.I == entryVar) || entryReads.Contains(a)) return changed;
        }
        var gone = new HashSet<Node>(restores) { pro.SetSp };
        if (pro.Fill != null) gone.Add(pro.Fill);
        foreach (var b in body.Blocks) b.Code.RemoveAll(gone.Contains);
        // (the entry's variable is read by nothing now: its store and the stack pointer's read go too)
        Graph.RemoveDead(body);
        Graph.CompactVars(body);
        f.FrameSlots = null;
        return true;
    }
}
