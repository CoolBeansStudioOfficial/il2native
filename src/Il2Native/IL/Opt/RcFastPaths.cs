#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// The counts' common case written out where they are counted, in a program without threads (section 5), and with
/// threads for the plain counts (rt.retain_plain, rt.release_plain: objects no other thread can reach): a retain of
/// an object whose count is positive adds one, a release of one whose count is above one takes one; anything else (null,
/// the last reference, an arena's member, an immortal object) is the call, which reads the count again and does what it
/// always did. In the engine's baseline tier every call is a call: rt.retain and rt.release are the module's most
/// called functions. By default only the counts inside loops ("loops"), with a release of the last reference written
/// out as rt.release does it: the optimizing tier's bench needs that much in loops that free, the self-hosted compiler
/// no more. IL2NATIVE_RC_FAST=1: also every count of the functions a loop calls, three calls deep (not the destroy
/// functions, whose many field releases mostly end their objects), where the copies (about twenty bytes each against a
/// call's three) pay; that was 4% on the parser bench, but the self-hosted compiler was within 1% either way over 14
/// interleaved rounds while its module grew by 8.7 MB (11.7%), which the engine compiles too. IL2NATIVE_RC_FAST=0: none.
/// </summary>
public static class RcFastPaths
{
    /// <summary>A retain or release of a count of -1 (immortal) is no call.</summary>
    static readonly bool s_debug = Environment.GetEnvironmentVariable("IL2NATIVE_RC_FAST_DEBUG") == "1";
    static readonly bool s_noPlain = Environment.GetEnvironmentVariable("IL2NATIVE_NO_RC_FAST_PLAIN") == "1";
    static readonly bool s_destroys = Environment.GetEnvironmentVariable("IL2NATIVE_RC_FAST_DESTROY") == "1";
    static readonly string s_mode = Environment.GetEnvironmentVariable("IL2NATIVE_RC_FAST") is { Length: > 0 } rm ? rm : "loops";
    static readonly bool s_off = s_mode is not ("1" or "loops");
    static readonly bool s_loopsOnly = s_mode == "loops";
    static readonly int s_depth = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_RC_FAST_DEPTH"), out var d) ? d : 3;
    static readonly int s_maxBody = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_RC_FAST_MAXBODY"), out var mb) ? mb : int.MaxValue;

    static bool IsParam0(FNode x) => x is { Op: Opc.Arg, I: 0 } || x is { Op: Opc.VarLd, I: 0 };

    /// <summary>The function rt.release calls when the count is 1, after storing 0 into it: in its body a store of 0 to
    /// its parameter's word, then a call of rt.destroy with the parameter, else null (then the call stays for that case).</summary>
    static LowFunction? DestroyOf(LowFunction release)
    {
        foreach (var b in release.Body!.Blocks)
            for (int i = 0; i + 1 < b.Code.Count; i++)
            {
                var s = b.Code[i];
                if (s is not { Op: Opc.Lo, L: LOp.I32Store, I: 0 } || !IsParam0(s.A[0]) || s.A[1] is not { Op: Opc.Const, I: 0, X: null }) continue;
                for (int k = i + 1; k < b.Code.Count; k++)
                {
                    var c = b.Code[k];
                    if (c.Op == Opc.Call && c.X is LowFunction { Name: "rt.destroy" } dfn && c.A.Count == 1 && IsParam0(c.A[0])) return dfn;
                    if (c.Op is not (Opc.VarLd or Opc.Const)) break;
                }
            }
        return null;
    }

    /// <summary>The function rt.release_plain calls when the count was 1 (it stores the count less one, 0, first): the
    /// one call of rt.destroy in its body, else null.</summary>
    static LowFunction? DestroyOfPlain(LowFunction release)
    {
        LowFunction? found = null;
        foreach (var n in release.Body!.Nodes())
            if (n.Op == Opc.Call && n.X is LowFunction { Name: "rt.destroy" } g) { if (found != null) return null; found = g; }
        return found;
    }

    /// <summary>Returns the functions it changed.</summary>
    public static HashSet<LowFunction> Run(LowModule m, bool threads)
    {
        var changed = new HashSet<LowFunction>();
        if (s_off || threads && s_noPlain) return changed;
        // (with threads, the counts of objects no other thread can reach, rt.retain_plain and rt.release_plain: the same
        // plain word as rt.retain's and rt.release's without threads, and the same answer for each count it handles here;
        // the shared counts, atomic, stay calls)
        var retain = m.Functions.FirstOrDefault(f => f.Name == (threads ? "rt.retain_plain" : "rt.retain") && f.Body != null);
        var release = m.Functions.FirstOrDefault(f => f.Name == (threads ? "rt.release_plain" : "rt.release") && f.Body != null);
        if (retain == null || release == null) return changed;
        // (what rt.release calls for the last reference, when it is that shape: its count word set to 0, then this)
        LowFunction? destroy = s_loopsOnly ? threads ? DestroyOfPlain(release) : DestroyOf(release) : null;
        var hot = s_loopsOnly ? null : Inliner.CalledFromLoops(m, s_depth);
        // (the summary above is the module's; each body is then rewritten alone, on every core: it reads of the others only
        // retain's and release's identity and the destruction found above)
        var fns = new List<LowFunction>();
        foreach (var f in m.Functions)
        {
            if (f.Body == null || f.ForwardTo != null || f.Dead || f == retain || f == release) continue;
            if (!s_loopsOnly && (!hot!.Contains(f) || Inliner.Size(f.Body) > s_maxBody || f.Name.StartsWith("rt.", StringComparison.Ordinal) || Inliner.RuntimeNamed(f.Name, "Il2Native.Runtime.")
                || !s_destroys && f.Name.StartsWith("destroy ", StringComparison.Ordinal))) continue;
            fns.Add(f);
        }
        var did = new bool[fns.Count];
        BodyKey.Each(fns.Count, i =>
        {
            var f = fns[i];
            // (a body that calls neither has no site: its census's calls are every call the walk looks at)
            if (Array.IndexOf(LowCensus.Of(f.Body!).Calls, retain) < 0 && Array.IndexOf(LowCensus.Of(f.Body!).Calls, release) < 0) return;
            List<FNode>? sites = null;
            foreach (var b in f.Body!.Blocks)
                foreach (var n in b.Code)
                    if (n.Op == Opc.Call && (n.X == retain || n.X == release)) (sites ??= []).Add(n);
            if (sites == null) return;
            if (s_loopsOnly)
            {
                var loops = Graph.LoopBlocks(f.Body);
                sites.RemoveAll(n => !loops.Contains(n.Block));
                if (sites.Count == 0) return;
            }
            var repl = new Dictionary<FNode, FNode>();
            foreach (var n in sites) Expand(f.Body, n, n.X == retain, destroy, threads, repl);
            Graph.ReplaceUses(f.Body, repl);
            Graph.Simplify(f.Body);
            did[i] = true;
        });
        for (int i = 0; i < fns.Count; i++)
            if (did[i]) { changed.Add(fns[i]); if (s_debug) Console.Error.WriteLine($"rc fast {fns[i].Name}"); }
        return changed;
    }

    /// <summary>One count written out: the object p, when it is one and its count is above the fast path's bound, the
    /// count changed in place; else the cases rt.release itself takes (the last reference, an immortal object) or the
    /// call. A retain's value is its object.</summary>
    public static void Expand(FBody body, FNode call, bool isRetain, LowFunction? destroy, bool threads, Dictionary<FNode, FNode> repl)
    {
        var site = call.Block;
        int at = site.Code.IndexOf(call);
        var cont = Graph.SplitAfter(body, site, at);
        site.Code.RemoveAt(at);
        int pos = call.Pos, scope = call.Scope;
        var p = call.A[0];
        FNode N(FBlock b, Opc op, VK kind, params FNode[] a)
        {
            var n = body.Low(op, kind, a: a, block: b, id: body.NextId(), pos: pos, scope: scope);
            b.Code.Add(n);
            return n;
        }
        FNode Lo(FBlock b, LOp op, VK kind, params FNode[] a) { var n = N(b, Opc.Lo, kind, a); n.L = op; if (LOps.HasOffset(op)) n.Sub = (byte)LOps.NaturalAlign(op); return n; }
        FNode K(FBlock b, int v) { var n = N(b, Opc.Const, VK.I32); n.I = v; return n; }
        void Br(FBlock b, FBlock to) => Graph.SetTerminator(b, body.Low(Opc.Br, VK.Void, id: body.NextId(), pos: pos, scope: scope), to);
        void BrIf(FBlock b, FNode c, FBlock yes, FBlock no) => Graph.SetTerminator(b, body.Low(Opc.BrIf, VK.Void, a: [c], id: body.NextId(), pos: pos, scope: scope), yes, no);
        FBlock New() => Graph.NewBlock(body, site.Region);

        var obj = New();
        BrIf(site, p, obj, cont);
        var c = Lo(obj, LOp.I32Load, VK.I32, p);
        var gt = Lo(obj, LOp.I32GtS, VK.I32, c, K(obj, isRetain ? 0 : 1));
        var fast = New();
        var other = New();
        BrIf(obj, gt, fast, other);
        Lo(fast, LOp.I32Store, VK.Void, p, Lo(fast, isRetain ? LOp.I32Add : LOp.I32Sub, VK.I32, c, K(fast, 1)));
        Br(fast, cont);
        // the call, where nothing written out here takes the case
        var slow = New();
        call.Block = slow;
        slow.Code.Add(call);
        Br(slow, cont);
        // (a release of the last reference, as rt.release does it: the count cleared, the object destroyed)
        if (!isRetain && destroy != null)
        {
            var last = New();
            var notLast = New();
            BrIf(other, Lo(other, LOp.I32Eq, VK.I32, c, K(other, 1)), last, notLast);
            Lo(last, LOp.I32Store, VK.Void, p, K(last, 0));
            var dc = N(last, Opc.Call, VK.Void, p);
            dc.X = destroy;
            Br(last, cont);
            // (an immortal object, count -1, a string literal or a static's: nothing to do, as rt.release does)
            BrIf(notLast, Lo(notLast, LOp.I32Ne, VK.I32, c, K(notLast, -1)), slow, cont);
        }
        else if (!isRetain) BrIf(other, Lo(other, LOp.I32Ne, VK.I32, c, K(other, -1)), slow, cont);
        // (a retain of an immortal object: nothing to do, as rt.retain does; -1 stays immortal. Threaded builds only:
        // without threads the extra test costs more than the call it skips, bench word_count 3.20 -> 3.49 ms)
        else if (isRetain && threads) BrIf(other, Lo(other, LOp.I32Ne, VK.I32, c, K(other, -1)), slow, cont);
        else Br(other, slow);
        // (a retain's value is the object it was given; the call keeps its own, as a new node: the uses of the old one
        // go to the object, and the call's own operand may be such a use)
        if (isRetain && call.HasValue)
        {
            var keep = body.Low(Opc.Call, call.Kind, x: call.X, a: [.. call.A], block: slow, id: body.NextId(), pos: pos, scope: scope, cause: call.Cause, probes: call.Probes);
            slow.Code.Set(slow.Code.IndexOf(call), keep);
            repl[call] = p;
        }
    }
}
