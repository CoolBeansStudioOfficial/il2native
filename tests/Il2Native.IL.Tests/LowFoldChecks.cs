using Il2Native.IL.Ir;
using Il2Native.IL.Opt;

namespace Il2Native.IL.Tests;

/// <summary>The middle end's last passes over the low stage (IL/Opt): branches on constants (ConstBranches), the copies
/// and fills of a known small size (SmallBlocks), the stores of floats with .NET's NaN (FloatStores, SPEC 8) and the
/// calls that never come back (NoReturn). Small low modules in the text form, each pass run on them, the bodies checked
/// against the low stage's rules and for the shape the pass gives them, and the modules compiled and run under node
/// (LowBackEndChecks.RunModule) with the pass and without it: the same results.</summary>
static class LowFoldChecks
{
    public static void Run(Checks c)
    {
        c.Section("low passes: branches on constants");
        ConstCheck(c);
        LowBackEndChecks.RunModule(c, ConstModule);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = ConstModule(); foreach (var f in Bodies(m)) ConstBranches.Run(f.Body!); return (m, calls); });
        c.Section("low passes: small copies and fills");
        SmallCheck(c);
        LowBackEndChecks.RunModule(c, SmallModule);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = SmallModule(); foreach (var f in Bodies(m)) SmallBlocks.Run(f.Body!); return (m, calls); });
        c.Section("low passes: the stores of floats with .NET's NaN (SPEC 8)");
        FloatCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = FloatModule(); FloatStores.Run(m); return (m, calls); });
        c.Section("low passes: calls that never come back");
        NoReturnCheck(c);
        LowBackEndChecks.RunModule(c, NoReturnModule);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = NoReturnModule(); NoReturn.Run(m); return (m, calls); });
        c.Section("low passes: a conditional step without a branch");
        IfCheck(c);
        LowBackEndChecks.RunModule(c, IfModule);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = IfModule(); foreach (var f in Bodies(m)) IfConvert.Run(f.Body!); return (m, calls); });
        c.Section("low stage: values carried past a try go through variables");
        SpillCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = SpillModule(); foreach (var f in Bodies(m)) Graph.SpillTryExits(f.Body!); return (m, calls); });
    }

    static List<LowFunction> Bodies(LowModule m) => m.Functions.Where(f => f.Body != null).ToList();
    static LowFunction Get(LowModule m, string name) => m.Functions.First(f => f.Name == name);
    static int Count(LowFunction f, Func<Node, bool> p) => f.Body!.Nodes().Count(p);
    static int Calls(LowFunction f, string callee) => Count(f, n => n.Op == Opc.Call && n.X is LowFunction g && g.Name == callee);

    static void Valid(Checks c, LowModule m, string when)
    {
        bool ok = true;
        foreach (var f in m.Functions)
            if (f.Body != null && f.ForwardTo == null && LowVerifier.Check(f, m) is { } problem) { c.True($"valid after {when}: {problem}", false); ok = false; }
        if (ok) c.True($"the bodies are valid after {when}", true);
    }

    // ------------------------------------------------------------------ constants

    static (LowModule, List<(string, double[], string)>) ConstModule()
    {
        var m = new LowModule { UsesThreads = false };
        LowMemChecks.Fn(m, """
            func $side () -> ()
            b0 in r0:
              ret
            """);
        // `3 == 3` tested through an eqz: the branch that calls side cannot run; a select on a constant takes its side
        LowMemChecks.Fn(m, """
            func $pick (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 3
              v2:i32 = const 3
              v3:i32 = lo I32Eq v1 v2
              v4:i32 = lo I32Eqz v3
              brif v4 b1 b2
            b1 in r0 preds(b0):
              call $side
              v5:i32 = const 1
              ret v5
            b2 in r0 preds(b0):
              v6:i32 = const 20
              v7:i32 = select v0 v6 v3
              ret v7
            """, export: true);
        // a variable given one constant before every read (a size once T is known): the switch on it folds
        LowMemChecks.Fn(m, """
            func $sized (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 8
              varst 1 v1
              v2:i32 = varld 1
              v3:i32 = const 4
              v4:i32 = lo I32Eq v2 v3
              brif v4 b1 b2
            b1 in r0 preds(b0):
              call $side
              ret v0
            b2 in r0 preds(b0):
              v5:i32 = varld 1
              v6:i32 = lo I32Add v0 v5
              ret v6
            """, export: true);
        return (m, [("pick", [5], "5"), ("sized", [5], "13")]);
    }

    static void ConstCheck(Checks c)
    {
        var (m, _) = ConstModule();
        foreach (var f in Bodies(m)) ConstBranches.Run(f.Body!);
        Valid(c, m, "const branches");
        c.True("a branch on a computed constant goes, and the call only its other side made", Calls(Get(m, "pick"), "side") == 0 && Count(Get(m, "pick"), n => n.Op == Opc.BrIf) == 0);
        c.True("a select on a constant is the side it takes", Count(Get(m, "pick"), n => n.Op == Opc.Select) == 0);
        c.True("a variable that holds one constant: the branch on it folds", Calls(Get(m, "sized"), "side") == 0 && Count(Get(m, "sized"), n => n.Op == Opc.BrIf) == 0);
    }

    // ------------------------------------------------------------------ small blocks

    static (LowModule, List<(string, double[], string)>) SmallModule()
    {
        var m = new LowModule { UsesThreads = false };
        // 12 bytes at 4096 copied to 4100 (overlapping: the words are read before any is written), then 8 bytes cleared
        LowMemChecks.Fn(m, """
            func $copy () -> (i32)
            b0 in r0:
              v0:i32 = const 4096
              v1:i32 = const 1
              lo I32Store v0 v1 +0 align 2
              v2:i32 = const 2
              lo I32Store v0 v2 +4 align 2
              v3:i32 = const 3
              lo I32Store v0 v3 +8 align 2
              v4:i32 = const 4100
              v5:i32 = const 12
              lo MemoryCopy v4 v0 v5
              v6:i32 = lo I32Load v0 +4 align 2
              v7:i32 = lo I32Load v0 +8 align 2
              v8:i32 = lo I32Load v0 +12 align 2
              v9:i32 = const 10
              v10:i32 = lo I32Mul v6 v9
              v11:i32 = lo I32Add v10 v7
              v12:i32 = lo I32Mul v11 v9
              v13:i32 = lo I32Add v12 v8
              v14:i32 = const 4104
              v15:i32 = const 0
              v16:i32 = const 8
              lo MemoryFill v14 v15 v16
              v17:i32 = lo I32Load v0 +8 align 2
              v18:i32 = lo I32Add v13 v17
              v19:i32 = lo I32Load v0 +16 align 2
              v20:i32 = lo I32Add v18 v19
              ret v20
            """, export: true);
        return (m, [("copy", [], "123")]);
    }

    static void SmallCheck(Checks c)
    {
        var (m, _) = SmallModule();
        foreach (var f in Bodies(m)) SmallBlocks.Run(f.Body!);
        Valid(c, m, "small blocks");
        c.True("a copy and a fill of a small known size are loads and stores", Count(Get(m, "copy"), n => n.Op == Opc.Lo && n.L is LOp.MemoryCopy or LOp.MemoryFill) == 0);
    }

    // ------------------------------------------------------------------ float stores

    const string Canon = """
        func $rt.canon_store_f64 (f64) -> (f64)
        b0 in r0:
          v0:f64 = arg 0
          v1:i32 = lo F64Ne v0 v0
          brif v1 b1 b2
        b1 in r0 preds(b0):
          v2:f64 = const NaN
          ret v2
        b2 in r0 preds(b0):
          ret v0
        """;

    static (LowModule, List<(string, double[], string)>) FloatModule()
    {
        var m = new LowModule { UsesThreads = false };
        var canon = LowMemChecks.Fn(m, Canon);
        m.Canon = d => d ? canon : throw new InvalidOperationException("no f32 helper here");
        // 0/0 stored at 4096 (the engine's NaN, whatever its sign), then the word that holds the sign read back: .NET's NaN has it set
        LowMemChecks.Fn(m, """
            func $nan () -> (i32)
            b0 in r0:
              v0:i32 = const 4096
              v1:f64 = const 0
              v2:f64 = lo F64Div v1 v1
              lo F64Store v0 v2 +0 align 3
              v3:i32 = lo I32Load v0 +4 align 2
              ret v3
            """, export: true);
        // the same in a loop of n turns: the test written out
        LowMemChecks.Fn(m, """
            func $nanloop (i32) -> (i32)
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              br b1
            b1 in r0 preds(b0,b2):
              v1:i32 = varld 0
              v2:i32 = lo I32Eqz v1
              brif v2 b3 b2
            b2 in r0 preds(b1):
              v3:i32 = const 4096
              v4:f64 = const 0
              v5:f64 = lo F64Div v4 v4
              lo F64Store v3 v5 +0 align 3
              v6:i32 = varld 0
              v7:i32 = const 1
              v8:i32 = lo I32Sub v6 v7
              varst 0 v8
              br b1
            b3 in r0 preds(b1):
              v9:i32 = const 4096
              v10:i32 = lo I32Load v9 +4 align 2
              ret v10
            """, export: true);
        // (the high word of .NET's NaN, 0xFFF80000)
        return (m, [("nan", [], "-524288"), ("nanloop", [3], "-524288")]);
    }

    static void FloatCheck(Checks c)
    {
        var (m, _) = FloatModule();
        FloatStores.Run(m);
        Valid(c, m, "float stores");
        c.True("a float stored outside loops goes through the helper", Calls(Get(m, "nan"), "rt.canon_store_f64") == 1);
        c.True("in a loop the test is written out (a select, no call)", Calls(Get(m, "nanloop"), "rt.canon_store_f64") == 0 && Count(Get(m, "nanloop"), n => n.Op == Opc.Select) == 1);
        c.True("the helper itself is left as it is", Calls(Get(m, "rt.canon_store_f64"), "rt.canon_store_f64") == 0);
    }

    // ------------------------------------------------------------------ no return

    static (LowModule, List<(string, double[], string)>) NoReturnModule()
    {
        var m = new LowModule { UsesThreads = false };
        LowMemChecks.Fn(m, """
            func $thrower () -> ()
            b0 in r0:
              unreachable
            """);
        // a function that only calls the thrower returns no more either
        LowMemChecks.Fn(m, """
            func $relay () -> ()
            b0 in r0:
              call $thrower
              ret
            """);
        LowMemChecks.Fn(m, """
            func $f (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              brif v0 b1 b2
            b1 in r0 preds(b0):
              call $relay
              v1:i32 = const 5
              ret v1
            b2 in r0 preds(b0):
              v2:i32 = const 7
              ret v2
            """, export: true);
        return (m, [("f", [0], "7"), ("f", [1], "throw")]);
    }

    static void NoReturnCheck(Checks c)
    {
        var (m, _) = NoReturnModule();
        NoReturn.Run(m);
        Valid(c, m, "no return");
        c.True("a function that only calls one that never returns returns no more", Count(Get(m, "relay"), n => n.Op == Opc.Ret) == 0);
        c.True("a call of a function that never returns ends its block", Count(Get(m, "f"), n => n.Op == Opc.Ret) == 1 && Count(Get(m, "f"), n => n.Op == Opc.Unreachable) == 1);
    }

    // ------------------------------------------------------------------ values past a try

    /// <summary>The shape the middle end's lowering of a leave makes: a value the try computes, read after the try's
    /// end on the path where the try ended normally (a flag the catch sets says which), the try's call in a block of
    /// its own after a split (as a null check's expansion makes one).</summary>
    static (LowModule, List<(string, double[], string)>) SpillModule()
    {
        var m = new LowModule { UsesThreads = false };
        var tag = new LowTag("exc", new LowSig([VK.I32], []));
        m.Tags.Add(tag);
        LowMemChecks.Fn(m, """
            func $thrower (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              v2:i32 = lo I32LtS v0 v1
              brif v2 b1 b2
            b1 in r0 preds(b0):
              throw $exc v0
            b2 in r0 preds(b0):
              v3:i32 = const 3
              v4:i32 = lo I32Mul v0 v3
              ret v4
            """);
        LowMemChecks.Fn(m, """
            func $leave (i32) -> (i32)
              var i32
              region r1 try in r0
              region r2 catch of r1 tag $exc in r0
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              varst 0 v1
              br b1
            b1 in r1 preds(b0):
              v3:i32 = call $thrower v0
              v4:i32 = const 1
              v5:i32 = lo I32Add v3 v4
              br b4
            b3 in r2:
              v7:i32 = catch 0
              v8:i32 = const -1
              varst 0 v8
              br b4
            b4 in r0 preds(b1,b3):
              v9:i32 = phi v5 v8
              v10:i32 = varld 0
              v11:i32 = const -1
              v12:i32 = lo I32Eq v10 v11
              brif v12 b6 b7
            b6 in r0 preds(b4):
              v13:i32 = lo I32Add v9 v9
              ret v13
            b7 in r0 preds(b4):
              ret v5
            """, export: true);
        return (m, [("leave", [4], "13"), ("leave", [-2], "-2"), ("leave", [0], "1")]);
    }

    static void SpillCheck(Checks c)
    {
        var (m, _) = SpillModule();
        var f = Get(m, "leave");
        c.True("a value of the try read past it does not dominate that read (an exception may leave first)", LowVerifier.Check(f, m) is { } p && p.Contains("does not dominate"));
        c.True("a value of the try read past it goes through a variable", Graph.SpillTryExits(f.Body!));
        Valid(c, m, "the spill");
        c.True("one variable more, one store and one load of it", f.Body!.Vars.Count == 2 && Count(f, n => n.Op == Opc.VarSt && n.I == 1) == 1 && Count(f, n => n.Op == Opc.VarLd && n.I == 1) == 1);
        c.True("a phi's operand from the end of a block of the try is left as it is", Count(f, n => n.IsPhi && n.A[0].Op != Opc.VarLd) == 1);
        c.True("nothing more to spill", !Graph.SpillTryExits(f.Body!));
    }

    // ------------------------------------------------------------------ if conversion

    static (LowModule, List<(string, double[], string)>) IfModule()
    {
        var m = new LowModule { UsesThreads = false };
        // `if (a < b) x += 5;` on a variable
        LowMemChecks.Fn(m, """
            func $var (i32 i32) -> (i32)
              var i32
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = const 100
              varst 2 v2
              v3:i32 = lo I32LtS v0 v1
              brif v3 b1 b2
            b1 in r0 preds(b0):
              v4:i32 = varld 2
              v5:i32 = const 5
              v6:i32 = lo I32Add v4 v5
              varst 2 v6
              br b2
            b2 in r0 preds(b0,b1):
              v7:i32 = varld 2
              ret v7
            """, export: true);
        // `if (a != 0) n -= 3;`, the value a phi takes where the sides meet
        LowMemChecks.Fn(m, """
            func $phi (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = const 0
              v3:i32 = lo I32Ne v0 v2
              brif v3 b1 b2
            b1 in r0 preds(b0):
              v4:i32 = const 3
              v5:i32 = lo I32Sub v1 v4
              br b2
            b2 in r0 preds(b0,b1):
              v6:i32 = phi v1 v5
              ret v6
            """, export: true);
        // `if (a > b) n += 1;` on a long variable (the comparison's 0 or 1 widened)
        LowMemChecks.Fn(m, """
            func $wide (i32 i32) -> (i32)
              var i32
              var i32
              var i64
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i64 = const 41
              varst 2 v2
              v3:i32 = lo I32GtU v0 v1
              brif v3 b1 b2
            b1 in r0 preds(b0):
              v4:i64 = varld 2
              v5:i64 = const 1
              v6:i64 = lo I64Add v4 v5
              varst 2 v6
              br b2
            b2 in r0 preds(b0,b1):
              v7:i64 = varld 2
              v8:i32 = lo I32WrapI64 v7
              ret v8
            """, export: true);
        // not a comparison: the branch stays
        LowMemChecks.Fn(m, """
            func $notcmp (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v2:i32 = const 1
              varst 1 v2
              brif v0 b1 b2
            b1 in r0 preds(b0):
              v4:i32 = varld 1
              v5:i32 = const 5
              v6:i32 = lo I32Add v4 v5
              varst 1 v6
              br b2
            b2 in r0 preds(b0,b1):
              v7:i32 = varld 1
              ret v7
            """, export: true);
        return (m, [("var", [1, 2], "105"), ("var", [2, 1], "100"), ("phi", [1, 10], "7"), ("phi", [0, 10], "10"), ("wide", [3, 2], "42"), ("wide", [2, 3], "41"), ("notcmp", [3], "6"), ("notcmp", [0], "1")]);
    }

    static void IfCheck(Checks c)
    {
        var (m, _) = IfModule();
        foreach (var f in Bodies(m)) IfConvert.Run(f.Body!);
        Valid(c, m, "if conversion");
        c.True("a step on a variable under a comparison has no branch", Count(Get(m, "var"), n => n.Op == Opc.BrIf) == 0);
        c.True("a step a phi takes under a comparison has no branch", Count(Get(m, "phi"), n => n.Op == Opc.BrIf) == 0);
        c.True("a step on a long variable under a comparison has no branch", Count(Get(m, "wide"), n => n.Op == Opc.BrIf) == 0);
        c.True("a test that is not a comparison keeps its branch", Count(Get(m, "notcmp"), n => n.Op == Opc.BrIf) == 1);
    }
}
