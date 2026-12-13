#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>Idiom rules: shapes of IL whose meaning under a tracing collector would be lost under
/// counting, rewritten in the body as the importer makes it, before any analysis sees it, so every later pass (the
/// solver, the plan, the inliner) treats the result as ordinary code. A rule matches the shape of the operations and
/// the types the BCL's weak-handle API names, never a method of a library by its name.
///
/// <b>Weak targets.</b> A fresh object (a newobj of this method) whose last strong use is the weak-handle
/// constructor or setter that takes it (WeakReference(T), WeakReference&lt;T&gt;(T), SetTarget, GCHandle.Alloc with
/// Weak or WeakTrackResurrection) lives, under a collector, until the next collection. Code is written to that:
/// <c>while (true) { if (r.TryGetTarget(out x)) return x; CompareExchange(ref r, new WeakReference&lt;T&gt;(new T()), old); }</c>
/// (System.Xml.Linq's XNamespace) reads the target in the next iteration and finds it. Under counting the object dies
/// at the constructor and the loop never ends. The rule keeps one extra count on it, in a variable of the method that
/// the importer's variables machinery already holds, released at the first of: the next weak-target read of the
/// method (right after it: the read has taken what it reads), the end of the iteration of the innermost enclosing loop
/// whose body has no such read, the method's exit (the variables are released there, on exceptional exits too).</summary>
public static class Idioms
{

    /// <summary>Counters for the report (all bodies of the process).</summary>
    public static int Sites;

    /// <summary>Rewrites the body (at the end of the importer's run).</summary>
    public static void Apply(FBody body)
    {
        BulkCopies(body);
        SpanKeepers(body);
        List<(FBlock b, int at, FNode fresh)>? sites = null;
        foreach (var b in body.Blocks)
        {
            var code = b.Code;
            for (int i = 0; i < code.Count; i++)
                if (WeakTarget(code[i]) is { IsNull: false } f && IsLastUse(body, b, i, f)) (sites ??= []).Add((b, i, f));
        }
        if (sites == null) return;
        var reads = new List<(FBlock b, FNode n)>();
        foreach (var b in body.Blocks) foreach (var n in b.Code) if (ReadsWeakTarget(n)) reads.Add((b, n));
        var loops = Loops(body);
        var keepAlive = KeepAlive(body.Method.Context);
        // (inserted from the back of each block, so the positions found stay right: the sites by position, last first)
        var inserts = new Dictionary<int, List<(int at, FNode[] nodes)>>();
        void Insert(FBlock b, int at, params FNode[] nodes) { if (!inserts.TryGetValue(b.Ix, out var l)) inserts[b.Ix] = l = []; l.Add((at, nodes)); }
        foreach (var (b, at, fresh) in sites)
        {
            Sites++;
            var site = b.Code[at];
            int slot = body.VarCount;
            body.NewVar(VK.Ref, fresh.Type ?? site.Type!);
            // the variable holds the object from the constructor on
            Insert(b, at + 1, Store(body, b, site, slot, fresh));
            foreach (var (rb, rn) in reads) Insert(rb, rb.Code.IndexOf(rn) + 1, Release(body, rb, rn, slot, keepAlive));
            // (the innermost loop of the site; with no read in its body, each of its latches lets go of the object)
            Loop? loop = null;
            foreach (var l in loops) if (l.Body[b.Ix] && (loop == null || l.Count < loop.Count)) loop = l;
            bool readInLoop = false;
            if (loop != null) foreach (var r in reads) if (loop.Body[r.b.Ix]) { readInLoop = true; break; }
            if (loop != null && !readInLoop)
                foreach (var latch in loop.Latches)
                    Insert(latch, latch.Code.Count - 1, Release(body, latch, latch.Code[^1], slot, keepAlive));
        }
        foreach (var (bix, list) in inserts)
        {
            var code = body.Block(bix).Code;
            // (several insertions at one position keep the order they were made in)
            foreach (var (at, nodes) in list.Select((x, i) => (x, i)).OrderByDescending(p => p.x.at).ThenByDescending(p => p.i).Select(p => p.x))
                code.InsertRange(at, nodes);
        }
    }

    // ------------------------------------------------------------------ spans over arrays made in a loop


    /// <summary><b>A span variable over an array made in a loop.</b> `span = new int[n]` in a loop body (Number.NumberToStringFormat grows its group
    /// buffer so: `Span&lt;int&gt; d = stackalloc int[4]; ... if (full) { var bigger = new int[2 * d.Length]; d.CopyTo(bigger); d = bigger; }`). The span
    /// variable holds no count, its array's count is the node's: and in a loop the node is one value for every iteration's array, so the array of
    /// the iteration before is let go where the node is made (it is dead there, as the node), before the copy that still reads it through the
    /// variable. The rule keeps each such array in a variable of its own (a counted store releases the one it held), so the old array lives until the
    /// variable names the new one.</summary>
    static void SpanKeepers(FBody body)
    {
        List<Loop>? loops = null;
        Dictionary<int, int>? keeperOf = null;
        foreach (var b in body.Blocks)
        {
            var code = b.Code;
            for (int i = 0; i < code.Count; i++)
            {
                var n = code[i];
                if (n.Op != Opc.VarSt || n.A.Count == 0 || !Ownership.ByRefLike(n.A[0])) continue;
                var root = Ownership.RootOf(n.A[0]);
                if (root.IsNull || root.Kind != VK.Ref || root.Op is not (Opc.NewArr or Opc.NewObj or Opc.Call)) continue;
                loops ??= Loops(body);
                bool inLoop = false;
                foreach (var l in loops) if (l.Body[b.Ix] && root.HasBlock && l.Body[root.Block.Ix]) { inLoop = true; break; }
                if (!inLoop) continue;
                keeperOf ??= [];
                int slot = (int)n.I;
                if (!keeperOf.TryGetValue(slot, out int keeper))
                {
                    keeper = body.VarCount;
                    body.NewVar(VK.Ref, root.Type ?? body.Method.Context.GetWellKnownType(WellKnownType.Object));
                    keeperOf[slot] = keeper;
                }
                var st = Store(body, b, n, keeper, root);
                code.InsertRange(i + 1, st);
                i += st.Length;
            }
        }
    }

    // ------------------------------------------------------------------ bulk copies


    /// <summary><b>Bulk copies.</b> The runtime copies an object whole between Rt.BulkEnter and Rt.BulkExit (MemberwiseClone: the
    /// bytes through Rt.AddressOf(o), then Rt.RetainContents counting the references the copy now holds). Until the count
    /// is taken the copy's references are the original's alone, so the original must live to BulkExit: its last use as an
    /// object is the AddressOf, and an owned entry (the object handed over) would release it there, and its contents
    /// with it, and RetainContents would count freed objects. The rule keeps each object whose address the region takes
    /// alive to the region's end, with the call GC.KeepAlive makes.</summary>
    static void BulkCopies(FBody body)
    {
        // (one region to a body: its blocks are the enter's, then whatever the code between branches over, then the exit's)
        FBlock enterB = default, exitB = default;
        int enterAt = -1, exitAt = -1, enters = 0, exits = 0;
        foreach (var b in body.Blocks)
        {
            var code = b.Code;
            for (int i = 0; i < code.Count; i++)
            {
                if (IsRt(code[i], "BulkEnter")) { enters++; enterB = b; enterAt = i; }
                else if (IsRt(code[i], "BulkExit")) { exits++; exitB = b; exitAt = i; }
            }
        }
        if (enters != 1 || exits != 1 || enterB.IsNull || exitB.IsNull) return;
        var objs = new List<FNode>();
        var ec = enterB.Code;
        for (int i = enterAt + 1; i < ec.Count; i++)
        {
            var x = ec[i];
            if (IsRt(x, "AddressOf") && x.A.Count == 1 && x.A[0] is { IsNull: false, Kind: VK.Ref } o
                && (o.Op == Opc.Arg || o.Block == enterB) && !objs.Contains(o)) objs.Add(o);
        }
        if (objs.Count == 0) return;
        var keepAlive = KeepAlive(body.Method.Context);
        var calls = new List<FNode>();
        foreach (var o in objs)
        {
            var call = New(body, exitB, exitB.Code[exitAt], Opc.Call, VK.Void, StackType.None, null, o);
            call.X = keepAlive; call.Sub = (byte)CallKind.Direct;
            calls.Add(call);
        }
        exitB.Code.InsertRange(exitAt + 1, calls.ToArray());
    }

    static bool IsRt(FNode n, string name) => n.Op == Opc.Call && n.X is MethodDesc m && m.GetName() == name
        && m.OwningType is MetadataType t && t.GetName() == "Rt" && t.GetNamespace() == "Il2Native.Runtime";

    // ------------------------------------------------------------------ the shape

    static bool IsWeakType(TypeDesc t) => t.GetTypeDefinition() is MetadataType m && m.GetNamespace() == "System" && m.GetName() is "WeakReference" or "WeakReference`1";
    static bool IsHandleType(TypeDesc t) => t is MetadataType m && m.GetNamespace() == "System.Runtime.InteropServices" && m.GetName() == "GCHandle";

    /// <summary>The fresh object a weak-handle constructor or setter takes (a newobj of a class), or none.</summary>
    static FNode WeakTarget(FNode n)
    {
        if (n.X is not MethodDesc m) return default;
        FNode a = default;
        if (n.Op == Opc.NewObj && IsWeakType(m.OwningType) && n.A.Count >= 1) a = n.A[0];
        else if (n.Op == Opc.Call && IsWeakType(m.OwningType) && m.GetName() == "SetTarget" && n.A.Count == 2) a = n.A[1];
        else if (n.Op == Opc.Call && IsHandleType(m.OwningType) && m.GetName() == "Alloc" && n.A.Count == 2 && n.A[1] is { IsNull: false, Op: Opc.Const, I: 0 or 1 }) a = n.A[0];
        return a is { IsNull: false, Op: Opc.NewObj, Kind: VK.Ref } && a.Type is { IsValueType: false } ? a : default;
    }

    /// <summary>A read of a weak handle's target: TryGetTarget, Target (WeakReference, WeakReference&lt;T&gt;, GCHandle).</summary>
    static bool ReadsWeakTarget(FNode n) =>
        n.Op == Opc.Call && n.X is MethodDesc m && (IsWeakType(m.OwningType) || IsHandleType(m.OwningType)) && m.GetName() is "TryGetTarget" or "get_Target";

    /// <summary>The weak-handle operation at code[at] is the last use of the object: its other uses are before it in the
    /// block, and no phi takes it.</summary>
    static bool IsLastUse(FBody body, FBlock b, int at, FNode fresh)
    {
        if (fresh.Block != b) return false;
        int born = b.Code.IndexOf(fresh);
        if (born < 0 || born >= at) return false;
        foreach (var x in body.Blocks)
        {
            foreach (var p in x.Phis) if (p.A.Contains(fresh)) return false;
            var code = x.Code;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].A.Contains(fresh)) continue;
                if (x != b || i > at) return false;
                // (the same weak-handle operation twice, or one use after it that is the site's own)
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ nodes

    static FNode New(FBody body, FBlock b, FNode near, Opc op, VK kind, StackType st, TypeDesc? t, params ReadOnlySpan<FNode> a)
    {
        var n = body.NewNode(op, kind, st, t, argCap: a.Length);
        if (a.Length > 0) n.A.AddRange(a);
        n.Block = b; n.Id = body.NextId(); n.ILOffset = near.ILOffset;
        return n;
    }

    static FNode[] Store(FBody body, FBlock b, FNode near, int slot, FNode value)
    {
        var st = New(body, b, near, Opc.VarSt, VK.Void, StackType.None, null, value);
        st.I = slot;
        return [st];
    }

    /// <summary>The variable read (a use, so it is counted), kept alive to a call that observes lifetimes, and set to null.</summary>
    static FNode[] Release(FBody body, FBlock b, FNode near, int slot, MethodDesc keepAlive)
    {
        var type = body.Var(slot).Type;
        var ld = New(body, b, near, Opc.VarLd, VK.Ref, StackType.ObjRef, type);
        ld.I = slot;
        var call = New(body, b, near, Opc.Call, VK.Void, StackType.None, null, ld);
        call.X = keepAlive; call.Sub = (byte)CallKind.Direct;
        var nul = New(body, b, near, Opc.LdNull, VK.Ref, StackType.ObjRef, body.Method.Context.GetWellKnownType(WellKnownType.Object));
        var st = New(body, b, near, Opc.VarSt, VK.Void, StackType.None, null, nul);
        st.I = slot;
        return [ld, call, nul, st];
    }

    static MethodDesc KeepAlive(TypeSystemContext ctx)
    {
        var t = ctx.SystemModule.GetType("System"u8, "GC"u8, throwIfNotFound: true);
        return t.GetMethods().First(m => m.GetName() == "KeepAlive");
    }

    // ------------------------------------------------------------------ loops

    sealed class Loop(FBody body)
    {
        public FBlock Header;
        /// <summary>The loop's blocks, by block index, and how many.</summary>
        public readonly bool[] Body = new bool[body.BlockCount];
        public int Count;
        public readonly List<FBlock> Latches = [];
        public bool Add(FBlock b) { if (Body[b.Ix]) return false; Body[b.Ix] = true; Count++; return true; }
    }

    /// <summary>The natural loops of the body's graph (a back edge: an edge to a block on the depth-first path), in the order their headers
    /// were found.</summary>
    static List<Loop> Loops(FBody body)
    {
        var loops = new List<Loop>();
        var loopOf = new Loop?[body.BlockCount];
        var state = new byte[body.BlockCount]; // 1: on the path, 2: done
        var stack = new Stack<(FBlock b, int next)>();
        if (body.Blocks.Count == 0) return [];
        stack.Push((body.Blocks[0], 0)); state[body.Blocks[0].Ix] = 1;
        while (stack.Count > 0)
        {
            var (b, next) = stack.Pop();
            if (next < b.Succs.Count)
            {
                stack.Push((b, next + 1));
                var s = b.Succs[next];
                int st = state[s.Ix];
                if (st == 0) { state[s.Ix] = 1; stack.Push((s, 0)); }
                else if (st == 1)
                {
                    var loop = loopOf[s.Ix];
                    if (loop == null) { loopOf[s.Ix] = loop = new Loop(body) { Header = s }; loops.Add(loop); }
                    if (!loop.Latches.Contains(b)) loop.Latches.Add(b);
                }
            }
            else state[b.Ix] = 2;
        }
        foreach (var l in loops)
        {
            l.Add(l.Header);
            var work = new Stack<FBlock>();
            foreach (var latch in l.Latches) if (l.Add(latch)) work.Push(latch);
            while (work.Count > 0)
                foreach (var p in work.Pop().Preds)
                    if (l.Add(p)) work.Push(p);
        }
        return loops;
    }
}
