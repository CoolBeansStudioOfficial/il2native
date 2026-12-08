using Il2Native.IL.Ir;
using Il2Native.IL.Opt;

namespace Il2Native.IL.Tests;

/// <summary>The middle end's passes over memory and loops in the low stage (IL/Opt: the frames' slots in variables, the
/// loads a loop repeats, a static or a field read once before a loop, the stores into a fresh object, the count calls
/// that cancel, a count's other path outside its loop, the index checks a loop's condition made): small low modules in
/// the text form, each pass run on them, the bodies checked against the low stage's rules and for the shape the pass
/// gives them, and the modules compiled and run under node against expected results (LowBackEndChecks.RunModule).</summary>
static class LowMemChecks
{
    public static void Run(Checks c)
    {
        c.Section("low passes: a frame's slots in variables");
        Frames(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = FrameModule(); FrameSlots.Run(m, Graph.MayThrow(m)); return (m, calls); });
    }

    internal static LowFunction Fn(LowModule m, string text, bool export = false)
    {
        var f = LowText.Parse(text, m);
        f.Order = m.Functions.Count + 1;
        m.Functions.Add(f);
        if (export) f.Exports.Add(f.Name);
        return f;
    }

    static LowFunction Get(LowModule m, string name) => m.Functions.First(f => f.Name == name);

    static void Valid(Checks c, LowModule m, string when)
    {
        foreach (var f in m.Functions)
            if (f.Body != null && f.ForwardTo == null && LowVerifier.Check(f, m) is { } problem) c.True($"valid after {when}: {problem}", false);
    }

    static IEnumerable<Node> Calls(LowFunction f, string callee) => f.Body!.Nodes().Where(n => n.Op == Opc.Call && n.X is LowFunction g && g.Name == callee);
    static IEnumerable<Node> Los(LowFunction f, LOp op) => f.Body!.Nodes().Where(n => n.Op == Opc.Lo && n.L == op);

    // ------------------------------------------------------------------ frame slots

    /// <summary>A module with a stack pointer (at 64 KiB: the frames lie below it).</summary>
    static LowModule StackModule()
    {
        var m = new LowModule { UsesThreads = false };
        var sp = new LowGlobal("__stack_pointer", VK.I32, true, 65536) { Export = "__stack_pointer" };
        m.Globals.Add(sp);
        m.StackPointer = sp;
        return m;
    }

    static (LowModule, List<(string, double[], string)>) FrameModule()
    {
        var m = StackModule();
        // (the sum of a point's two fields, given its address: inlined where the address is a frame's)
        Fn(m, """
            func $sum2 (i32) -> (i32)
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = varld 0
              v2:i32 = lo I32Load v1 +0 align 2
              v3:i32 = varld 0
              v4:i32 = lo I32Load v3 +4 align 2
              v5:i32 = lo I32Add v2 v4
              ret v5
            """);
        // two points in the frame, as lowering writes them: the base in a variable, each field's address a sum of it; the
        // first point's fields set, the point copied to the second, its sum taken by a call, the stack pointer put back at
        // the return
        var pt = Fn(m, """
            func $pt (i32 i32) -> (i32)
              var i32
              var i32
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              varst 0 v0
              varst 1 v1
              v2:i32 = lo GlobalGet $__stack_pointer
              varst 2 v2
              v3:i32 = const 16
              v4:i32 = lo I32Sub v2 v3
              varst 3 v4
              lo GlobalSet $__stack_pointer v4
              v5:i32 = varld 3
              v6:i32 = const 0
              v7:i32 = const 16
              lo MemoryFill v5 v6 v7
              br b1
            b1 in r0 preds(b0):
              v8:i32 = varld 3
              v9:i32 = varld 0
              lo I32Store v8 v9 +0 align 2
              v10:i32 = varld 3
              v11:i32 = varld 1
              lo I32Store v10 v11 +4 align 2
              v12:i32 = varld 3
              v13:i32 = const 8
              v14:i32 = lo I32Add v12 v13
              v15:i32 = varld 3
              v16:i32 = const 8
              lo MemoryCopy v14 v15 v16
              v17:i32 = varld 3
              v18:i32 = const 8
              v19:i32 = lo I32Add v17 v18
              v20:i32 = call $sum2 v19
              v21:i32 = varld 2
              lo GlobalSet $__stack_pointer v21
              ret v20
            """, export: true);
        pt.FrameSlots = [(0, 8), (8, 8)];
        // the same point, its address stored to memory as a value: the slot stays in the frame, and the frame with it
        var esc = Fn(m, """
            func $esc (i32) -> (i32)
              var i32
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v2:i32 = lo GlobalGet $__stack_pointer
              varst 1 v2
              v3:i32 = const 8
              v4:i32 = lo I32Sub v2 v3
              varst 2 v4
              lo GlobalSet $__stack_pointer v4
              v5:i32 = varld 2
              v6:i32 = const 0
              lo MemoryFill v5 v6 v3
              v8:i32 = varld 2
              v9:i32 = varld 0
              lo I32Store v8 v9 +4 align 2
              v10:i32 = const 1024
              v11:i32 = varld 2
              lo I32Store v10 v11 +0 align 2
              v12:i32 = lo I32Load v10 +0 align 2
              v13:i32 = lo I32Load v12 +4 align 2
              v14:i32 = varld 1
              lo GlobalSet $__stack_pointer v14
              ret v13
            """, export: true);
        esc.FrameSlots = [(0, 8)];
        return (m, [("pt", [3, 4], "7"), ("pt", [-10, 25], "15"), ("esc", [42], "42"), ("pt", [100, 1], "101")]);
    }

    static void Frames(Checks c)
    {
        var (m, _) = FrameModule();
        var changed = FrameSlots.Run(m, Graph.MayThrow(m));
        Valid(c, m, "frame slots");
        var pt = Get(m, "pt");
        c.True("the callee given the frame's address went in", !Calls(pt, "sum2").Any());
        c.True("the point's fields are variables: no load, store, copy or fill is left", !pt.Body!.Nodes().Any(n => n.Op == Opc.Lo && (LOps.IsLoad(n.L) || LOps.IsStore(n.L) || n.L is LOp.MemoryCopy or LOp.MemoryFill)));
        c.True("the frame went: no stack pointer traffic, no slots recorded", !Los(pt, LOp.GlobalGet).Any() && !Los(pt, LOp.GlobalSet).Any() && pt.FrameSlots == null);
        var esc = Get(m, "esc");
        c.True("a slot whose address is stored as a value stays in the frame", Los(esc, LOp.GlobalGet).Any() && esc.FrameSlots != null && Los(esc, LOp.I32Store).Count() == 2);
        c.True("the pass names the functions it changed", changed.Contains(pt));
    }
}
