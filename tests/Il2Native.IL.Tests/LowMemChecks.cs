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
        c.Section("low passes: the loads a loop repeats, a static read once before a loop");
        LoopLoadsCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = LoopModule(); foreach (var f in m.Functions) if (f.Body != null) { LoopLoads.Run(f); StaticLoads.Run(f); } return (m, calls); });
        c.Section("low passes: the stores into a fresh object");
        FreshCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = FreshModule(); Fresh.Run(m); return (m, calls); });
        c.Section("low passes: the count calls that cancel, an empty cleanup");
        CountPairsCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = CountModule(); foreach (var f in m.Functions) CountPairs.Run(f, threads: false); return (m, calls); });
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
        var sp = new LowGlobal("__stack_pointer", VK.I32, true, 65536) { Role = LowGlobalRole.StackPointer };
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

    // ------------------------------------------------------------------ loop loads, static loads

    static (LowModule, List<(string, double[], string)>) LoopModule()
    {
        var m = new LowModule { UsesThreads = false };
        Fn(m, """
            func $rt.nonnull (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              ret v0
            """);
        // an array-like object at p (its count at +8, its words from +16): the sum of its words, the count read through
        // the null check on every turn, each word read twice
        Fn(m, """
            func $sum (i32) -> (i32)
              var i32
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = const 0
              varst 1 v1
              varst 2 v1
              br b1
            b1 in r0 preds(b0,b2):
              v2:i32 = varld 0
              v3:i32 = call $rt.nonnull v2
              v4:i32 = lo I32Load v3 +8 align 2
              v5:i32 = varld 1
              v6:i32 = lo I32LtS v5 v4
              brif v6 b2 b3
            b2 in r0 preds(b1):
              v7:i32 = varld 0
              v8:i32 = const 4
              v9:i32 = lo I32Mul v5 v8
              v10:i32 = lo I32Add v7 v9
              v11:i32 = lo I32Load v10 +16 align 2
              v12:i32 = lo I32Load v10 +16 align 2
              v13:i32 = lo I32Add v11 v12
              v14:i32 = varld 2
              v15:i32 = lo I32Add v14 v13
              varst 2 v15
              v16:i32 = const 1
              v17:i32 = lo I32Add v5 v16
              varst 1 v17
              br b1
            b3 in r0 preds(b1):
              v18:i32 = varld 2
              ret v18
            """, export: true);
        // a static that holds such an object (at 1024): its words summed through the static, read on every turn, in a loop
        // that stores (the sum to 2000)
        var slot = new FixedAddress(1024);
        var st = LowText.Parse("""
            func $viaStatic () -> (i32)
              var i32
            b0 in r0:
              v0:i32 = const 0
              varst 0 v0
              v1:i32 = const 2000
              lo I32Store v1 v0 +0 align 2
              br b1
            b1 in r0 preds(b0,b2):
              v2:i32 = const &s+0
              v3:i32 = lo I32Load v2 +0 align 2
              v4:i32 = lo I32Load v3 +8 align 2
              v5:i32 = varld 0
              v6:i32 = lo I32LtS v5 v4
              brif v6 b2 b3
            b2 in r0 preds(b1):
              v7:i32 = const &s+0
              v8:i32 = lo I32Load v7 +0 align 2
              v9:i32 = const 4
              v10:i32 = lo I32Mul v5 v9
              v11:i32 = lo I32Add v8 v10
              v12:i32 = lo I32Load v11 +16 align 2
              v13:i32 = lo I32Load v1 +0 align 2
              v14:i32 = lo I32Add v13 v12
              lo I32Store v1 v14 +0 align 2
              v15:i32 = const 1
              v16:i32 = lo I32Add v5 v15
              varst 0 v16
              br b1
            b3 in r0 preds(b1):
              v17:i32 = lo I32Load v1 +0 align 2
              ret v17
            """, m, _ => slot);
        st.Order = m.Functions.Count + 1;
        m.Functions.Add(st);
        st.Exports.Add(st.Name);
        st.StableStatics = new() { [slot] = null };
        // (memory: the object at 4096 with 3 words 5, 6, 7; the static at 1024 holds it)
        Fn(m, """
            func $setup () -> (i32)
            b0 in r0:
              v0:i32 = const 4096
              v1:i32 = const 3
              lo I32Store v0 v1 +8 align 2
              v2:i32 = const 5
              lo I32Store v0 v2 +16 align 2
              v3:i32 = const 6
              lo I32Store v0 v3 +20 align 2
              v4:i32 = const 7
              lo I32Store v0 v4 +24 align 2
              v5:i32 = const 1024
              lo I32Store v5 v0 +0 align 2
              ret v1
            """, export: true);
        return (m, [("setup", [], "3"), ("sum", [4096], "36"), ("viaStatic", [], "18")]);
    }

    static void LoopLoadsCheck(Checks c)
    {
        var (m, _) = LoopModule();
        var sum = Get(m, "sum");
        c.True("a loop that stores nothing: its loads change", LoopLoads.Run(sum));
        var vs = Get(m, "viaStatic");
        c.True("a loop that stores: no loop loads", !LoopLoads.Run(vs));
        c.True("the static's slot is read once before the loop", StaticLoads.Run(vs));
        Valid(c, m, "loop loads, static loads");
        var header = Graph.Loops(sum.Body!).Single();
        bool InLoop(Node n) => header.Blocks.Contains(n.Block);
        c.True("the count through the null check is read before the loop", sum.Body!.Nodes().Count(n => n.Op == Opc.Lo && n.L == LOp.I32Load && n.I == 8 && !InLoop(n)) == 1
            && !sum.Body.Nodes().Any(n => n.Op == Opc.Lo && n.L == LOp.I32Load && n.I == 8 && InLoop(n)));
        c.True("a word read twice in one turn is read once", sum.Body.Nodes().Count(n => n.Op == Opc.Lo && n.L == LOp.I32Load && n.I == 16) == 1);
        var loop = Graph.Loops(vs.Body!).Single();
        c.True("no read of the static's slot is left in the loop", !vs.Body!.Nodes().Any(n => n.Op == Opc.Lo && n.L == LOp.I32Load && n.A[0].X != null && loop.Blocks.Contains(n.Block)));
        var (m2, _) = LoopModule();
        var vs2 = Get(m2, "viaStatic");
        vs2.StableStatics = new() { [vs2.Body!.Nodes().First(n => n.X is FixedAddress).X!] = new FixedAddress(8) };
        // (a loop that refers to the type's initialization flag is left)
        var flag = vs2.StableStatics.Values.First()!;
        var b2 = vs2.Body.Blocks.First(b => b.Code.Any(n => n.Op == Opc.Lo && n.L == LOp.I32Mul));
        Graph.Append(b2, new Node { Op = Opc.Const, Kind = VK.I32, X = flag, Id = vs2.Body.NextId() });
        c.True("a loop that refers to the static's initialization flag is left", !StaticLoads.Run(vs2));
    }

    // ------------------------------------------------------------------ fresh

    static (LowModule, List<(string, double[], string)>) FreshModule()
    {
        var m = new LowModule { UsesThreads = false };
        // (a bump allocator at 8192, its next address at 4000; the memory it gives is zero)
        Fn(m, """
            func $Il2Native.Runtime.Rt.AllocObject(int32,int32) (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = const 4000
              v3:i32 = lo I32Load v2 +0 align 2
              v4:i32 = const 8192
              v5:i32 = lo I32Add v3 v4
              v6:i32 = lo I32Add v3 v0
              lo I32Store v2 v6 +0 align 2
              lo I32Store v5 v1 +0 align 2
              ret v5
            """);
        // (a release counts its calls at 4004, of null too)
        Fn(m, """
            func $rt.release (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 4004
              v2:i32 = lo I32Load v1 +0 align 2
              v3:i32 = const 1
              v4:i32 = lo I32Add v2 v3
              lo I32Store v1 v4 +0 align 2
              ret
            """);
        // (a setter of the field at 4 through its first parameter: its summary names bytes 4 to 7)
        Fn(m, """
            func $setA (i32 i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              lo I32Store v0 v1 +4 align 2
              ret
            """);
        // a new object: the field at 8 stored counted (its old value released), the field at 4 set by a call and then
        // stored counted, the field at 12 stored counted through a variable that holds the object; the releases made
        var mk = Fn(m, """
            func $make (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = const 16
              v2:i32 = const 9
              v3:i32 = call $Il2Native.Runtime.Rt.AllocObject(int32,int32) v1 v2
              v4:i32 = lo I32Load v3 +8 align 2
              lo I32Store v3 v0 +8 align 2
              call $rt.release v4
              call $setA v3 v0
              v5:i32 = lo I32Load v3 +4 align 2
              lo I32Store v3 v0 +4 align 2
              call $rt.release v5
              varst 1 v3
              v6:i32 = varld 1
              v7:i32 = lo I32Load v6 +12 align 2
              v8:i32 = varld 1
              lo I32Store v8 v0 +12 align 2
              call $rt.release v7
              v9:i32 = const 4004
              v10:i32 = lo I32Load v9 +0 align 2
              ret v10
            """, export: true);
        Fn(m, """
            func $init () -> (i32)
            b0 in r0:
              v0:i32 = const 4000
              v1:i32 = const 0
              lo I32Store v0 v1 +0 align 2
              lo I32Store v0 v1 +4 align 2
              ret v1
            """, export: true);
        return (m, [("init", [], "0"), ("make", [77], "1"), ("make", [5], "2")]);
    }

    static void FreshCheck(Checks c)
    {
        var (m, _) = FreshModule();
        var changed = Fresh.Run(m);
        Valid(c, m, "fresh");
        var mk = Get(m, "make");
        c.True("the pass changed the function that allocates", changed.Contains(mk));
        c.True("the stores into fields not written since the allocation release nothing; the one a call wrote still does", Calls(mk, "rt.release").Count() == 1);
        c.True("the old values' loads went with their releases", mk.Body!.Nodes().Count(n => n.Op == Opc.Lo && n.L == LOp.I32Load) == 2);
    }

    // ------------------------------------------------------------------ count pairs

    static (LowModule, List<(string, double[], string)>) CountModule()
    {
        var m = new LowModule { UsesThreads = false };
        // (counts at the object's word 0; a retain and a release each also count their calls at 4004)
        Fn(m, """
            func $rt.retain (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 4004
              v2:i32 = lo I32Load v1 +0 align 2
              v3:i32 = const 1
              v4:i32 = lo I32Add v2 v3
              lo I32Store v1 v4 +0 align 2
              brif v0 b1 b2
            b1 in r0 preds(b0):
              v5:i32 = lo I32Load v0 +0 align 2
              v6:i32 = lo I32Add v5 v3
              lo I32Store v0 v6 +0 align 2
              br b2
            b2 in r0 preds(b0,b1):
              ret v0
            """);
        Fn(m, """
            func $rt.release (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 4004
              v2:i32 = lo I32Load v1 +0 align 2
              v3:i32 = const 1
              v4:i32 = lo I32Add v2 v3
              lo I32Store v1 v4 +0 align 2
              brif v0 b1 b2
            b1 in r0 preds(b0):
              v5:i32 = lo I32Load v0 +0 align 2
              v6:i32 = lo I32Sub v5 v3
              lo I32Store v0 v6 +0 align 2
              br b2
            b2 in r0 preds(b0,b1):
              ret
            """);
        // an owned variable returned (retained, then released); a variable released before its first assignment; a
        // borrow; a cleanup that only throws again once its release of a variable the try never sets is gone
        var own = Fn(m, """
            func $own (i32) -> (i32)
              var i32
              var i32
              var i32
              var exn
              var i32
              region r1 try in r0
              region r2 catch of r1 ref in r0
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              br b1
            b1 in r1 preds(b0):
              v1:i32 = varld 1
              call $rt.release v1
              v2:i32 = varld 0
              varst 1 v2
              v3:i32 = varld 0
              v4:i32 = call $rt.retain v3
              varst 2 v4
              v5:i32 = varld 2
              v6:i32 = lo I32Load v5 +4 align 2
              v7:i32 = varld 2
              call $rt.release v7
              v15:i32 = const 0
              varst 2 v15
              v8:i32 = varld 1
              v9:i32 = call $rt.retain v8
              v10:i32 = varld 1
              call $rt.release v10
              v11:i32 = lo I32Add v9 v6
              ret v11
            b2 in r2:
              v12:exn = catch -1
              varst 3 v12
              br b3
            b3 in r0 preds(b2):
              v13:i32 = varld 4
              call $rt.release v13
              v14:exn = varld 3
              rethrow v14
            """, export: true);
        Fn(m, """
            func $calls () -> (i32)
            b0 in r0:
              v0:i32 = const 4004
              v1:i32 = lo I32Load v0 +0 align 2
              ret v1
            """, export: true);
        Fn(m, """
            func $init () -> (i32)
            b0 in r0:
              v0:i32 = const 4096
              v1:i32 = const 1
              lo I32Store v0 v1 +0 align 2
              v2:i32 = const 30
              lo I32Store v0 v2 +4 align 2
              v3:i32 = const 0
              v4:i32 = const 4004
              lo I32Store v4 v3 +0 align 2
              ret v3
            """, export: true);
        // (with the pass no count call is left: their counter stays 0; the object's count stays 1)
        return (m, [("init", [], "0"), ("own", [4096], "4126"), ("calls", [], "0")]);
    }

    static void CountPairsCheck(Checks c)
    {
        var (m, _) = CountModule();
        var own = Get(m, "own");
        c.True("the count calls change", CountPairs.Run(own, threads: false));
        Valid(c, m, "count pairs");
        c.True("no retain or release is left" + (Calls(own, "rt.retain").Any() || Calls(own, "rt.release").Any() ? "\n" + LowText.Print(own) : ""), !Calls(own, "rt.retain").Any() && !Calls(own, "rt.release").Any());
        c.True("the cleanup that only throws again went with its try", own.Body!.Regions.Count == 1 && !own.Body.Nodes().Any(n => n.Op is Opc.CatchVal or Opc.Rethrow));
        var (m2, _) = CountModule();
        var own2 = Get(m2, "own");
        CountPairs.Run(own2, threads: true);
        c.True("with threads the borrow keeps its counts", Calls(own2, "rt.retain").Count() == 1 && Calls(own2, "rt.release").Count() == 1);
    }
}
