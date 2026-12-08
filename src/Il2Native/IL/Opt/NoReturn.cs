#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Calls that never come back (section 5). A function that always throws (the helpers behind a null check, a bounds
/// check, a failed cast, a division by zero) is called from the middle of hot code, and an engine that compiles one
/// function at a time cannot know the call does not return: it keeps every value the code after the call uses alive
/// across it, in memory, which puts a store and a load into loops whose values would otherwise stay in registers. Here
/// a function no path of which returns is known as one, and its calls end their blocks with `unreachable`: the code
/// after them goes, and the back end writes the one byte that says so. A function whose calls of such functions were
/// cut may in turn return no more: again until nothing changes. IL2NATIVE_NO_NORETURN=1: none of it.
/// </summary>
public static class NoReturn
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_NORETURN") == "1";
    /// <summary>IL2NATIVE_NORETURN_BREAK=1 (the break twin, f994): a function some path of which throws taken as one that
    /// never returns.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_NORETURN_BREAK") == "1";

    public static void Run(LowModule m)
    {
        if (Off) return;
        var never = new HashSet<LowFunction>();
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var f in m.Functions)
            {
                if (f.IsImport || f.ForwardTo != null || f.Body == null || never.Contains(f)) continue;
                if (never.Count > 0 && Cut(f.Body, never)) LowBuilder.Prune(f.Body);
                if (!Returns(f.Body)) { never.Add(f); changed = true; }
            }
        }
        // (the functions found last: their callers that were looked at before them)
        foreach (var f in m.Functions)
            if (!f.IsImport && f.ForwardTo == null && f.Body != null && Cut(f.Body, never)) { LowBuilder.Prune(f.Body); Graph.Simplify(f.Body); }
    }

    static bool Returns(Body body)
    {
        if (s_break && body.Blocks.Any(b => b.Term is { Op: Opc.Unreachable or Opc.Throw })) return false;
        foreach (var b in body.Blocks) if (b.Term is { Op: Opc.Ret }) return true;
        return false;
    }

    /// <summary>Each call of a function that never returns ends its block with `unreachable`, when nothing after it in
    /// the block is used elsewhere. Returns whether anything changed.</summary>
    static bool Cut(Body body, HashSet<LowFunction> never)
    {
        bool any = false;
        HashSet<Node>? usedOutside = null;
        foreach (var b in body.Blocks)
        {
            for (int i = 0; i < b.Code.Count - 1; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.Call || n.X is not LowFunction g || !never.Contains(g)) continue;
                if (i == b.Code.Count - 2 && b.Code[^1].Op == Opc.Unreachable) break;
                // (the nodes some other block uses: once, for the body; what a cut takes out only uses fewer)
                if (usedOutside == null)
                {
                    usedOutside = [];
                    foreach (var o in body.Blocks)
                    {
                        foreach (var x in o.Phis) foreach (var a in x.A) if (a.Block != o) usedOutside.Add(a);
                        foreach (var x in o.Code) foreach (var a in x.A) if (a.Block != o) usedOutside.Add(a);
                    }
                }
                bool used = false;
                for (int k = i + 1; k < b.Code.Count && !used; k++) used = usedOutside.Contains(b.Code[k]);
                if (used) break;
                var t = new Node { Op = Opc.Unreachable, Kind = VK.Void, Id = body.NextId(), Pos = n.Pos, Scope = n.Scope };
                b.Code.RemoveRange(i + 1, b.Code.Count - i - 2);
                Graph.SetTerminator(b, t);
                any = true;
                break;
            }
        }
        return any;
    }
}
