#nullable enable
using System.Collections.Generic;
using System.IO;

// The dependency graph as text (docs/design/SHIFT-6.md 3.4), for tools/size-keep.mjs: what keeps each byte.
//   N <id> <node>              every marked node, in id order (roots first)
//   F <id> <function name>     each function the node's lowering makes, by the name IL2NATIVE_SIZES_FILE gives it
//   E <from> <to> <reason>     every edge of the fixed point with its reason (from -1: a root): each node's last dependencies;
//                              a conditional one as two edges, from the node and from its condition
//   L <id>                      a node marked earlier that the fixed point no longer needs (not live, Result.IsLive)
// size-keep joins the F names with the sizes file, computes the dominator tree from the roots and prints, per node, the
// bytes removing it alone would remove.
namespace Il2Native.IL.Reach.Dataflow;

public static class GraphWriter
{
    internal static void Write(Engine e, TextWriter w)
    {
        var nodes = e.MarkedNodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            w.Write("N\t"); w.Write(i); w.Write('\t'); w.WriteLine(Clean(nodes[i].ToString()));
            foreach (var f in FunctionNames(nodes[i])) { w.Write("F\t"); w.Write(i); w.Write('\t'); w.WriteLine(Clean(f)); }
        }
        foreach (var (f, t, r) in e.LastEdges()) { w.Write("E\t"); w.Write(f); w.Write('\t'); w.Write(t); w.Write('\t'); w.WriteLine(Clean(r)); }
        var live = e.Live();
        for (int i = 0; i < nodes.Count; i++) if (!live.Contains(i)) { w.Write("L\t"); w.WriteLine(i); }
    }

    /// <summary>The names of the functions lowering makes for a node (Lower/IlCompiler.cs: FunctionFor names a method's
    /// function by the method, a variant by the method and its suffix, which size-keep matches by prefix; a dispatch stub
    /// and its guard fallback by the slot).</summary>
    public static IEnumerable<string> FunctionNames(DepNode n)
    {
        switch (n)
        {
            case MethodNode { Method: var m }: yield return m.ToString()!; break;
            case RuntimeHelperNode { Helper: var h }: yield return h.ToString()!; break;
            case SlotUseNode { Slot: var s }: yield return "dispatch " + s; yield return "guard fallback " + s; break;
            case GeneratedNode { Kind: GenKind.Dispatch, Key: var k }: yield return "dispatch " + k; yield return "guard fallback " + k; break;
        }
    }

    static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
}
