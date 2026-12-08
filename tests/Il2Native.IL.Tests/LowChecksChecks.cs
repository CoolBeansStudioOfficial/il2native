using Il2Native.IL.Ir;
using Il2Native.IL.Opt;

namespace Il2Native.IL.Tests;

/// <summary>The middle end's passes over the checks the code has already made, in the low stage (IL/Opt: a null check
/// that follows another of the same value, the null checks left written out in loops, a type's initialization checked
/// again or in a loop, a load repeated across stores to other bytes): small low modules in the text form, each pass run
/// on them, the bodies checked against the low stage's rules and for the shape the pass gives them, and the modules
/// compiled and run under node against expected results (LowBackEndChecks.RunModule).</summary>
static class LowChecksChecks
{
    public static void Run(Checks c)
    {
        c.Section("low passes: null checks that follow another");
        NullChecksCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = NullModule(); foreach (var f in Bodies(m)) NullChecks.Run(f); return (m, calls); });
        c.Section("low passes: the null checks left written out where they run often");
        ExpandCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = NullModule(); foreach (var f in Bodies(m)) NullChecks.Run(f); NullChecks.ExpandAll(m); return (m, calls); });
        c.Section("low passes: a type's initialization checked again, a loop's check before the loop");
        InitChecksCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = InitModule(); foreach (var f in Bodies(m)) InitChecks.Run(f); return (m, calls); });
        c.Section("low passes: a load repeated across stores to other bytes");
        SameBaseCheck(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = LoadModule(); foreach (var f in Bodies(m)) SameBaseLoads.Run(f, floats: true); return (m, calls); });
    }

    static IEnumerable<LowFunction> Bodies(LowModule m) => m.Functions.Where(f => f.Body != null).ToList();
    static LowFunction Get(LowModule m, string name) => m.Functions.First(f => f.Name == name);
    static int CountCalls(LowFunction f, string callee) => f.Body!.Nodes().Count(n => n.Op == Opc.Call && n.X is LowFunction g && g.Name == callee);

    static void Valid(Checks c, LowModule m, string when)
    {
        foreach (var f in m.Functions)
            if (f.Body != null && f.ForwardTo == null && LowVerifier.Check(f, m) is { } problem) c.True($"valid after {when}: {problem}", false);
    }

    // ------------------------------------------------------------------ null checks

    const string ThrowNull = "[S.P.CoreLib]Il2Native.Runtime.ThrowHelpers.NullReference()";

    static (LowModule, List<(string, double[], string)>) NullModule()
    {
        var m = new LowModule { UsesThreads = false };
        // (the helper traps: the runner sees a throw)
        LowMemChecks.Fn(m, $"""
            func ${ThrowNull} () -> ()
            b0 in r0:
              unreachable
            """);
        // the check as lowering writes it (IlCompiler.NonNull)
        LowMemChecks.Fn(m, $"""
            func $rt.nonnull (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = lo I32Eqz v0
              brif v1 b1 b2
            b1 in r0 preds(b0):
              call ${ThrowNull}
              br b2
            b2 in r0 preds(b0,b1):
              ret v0
            """);
        // two fields of p, each read through its own check of the variable; the second check goes. The third read is of a
        // copy of p (another variable that holds the same value): its check goes too
        LowMemChecks.Fn(m, """
            func $twice (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = varld 0
              v2:i32 = call $rt.nonnull v1
              v3:i32 = lo I32Load v2 +0 align 2
              v4:i32 = varld 0
              varst 1 v4
              v5:i32 = varld 0
              v6:i32 = call $rt.nonnull v5
              v7:i32 = lo I32Load v6 +4 align 2
              v8:i32 = lo I32Add v3 v7
              v9:i32 = varld 1
              v10:i32 = call $rt.nonnull v9
              v11:i32 = lo I32Load v10 +4 align 2
              v12:i32 = lo I32Add v8 v11
              ret v12
            """, export: true);
        // `if (p != null) r = p.A;` then `r + p.B`: the check in the branch goes (the branch tested p), the one after the
        // join stays (p may be null on the other way)
        LowMemChecks.Fn(m, """
            func $branch (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = const 0
              varst 1 v1
              v2:i32 = varld 0
              v3:i32 = lo I32Ne v2 v1
              brif v3 b1 b2
            b1 in r0 preds(b0):
              v4:i32 = varld 0
              v5:i32 = call $rt.nonnull v4
              v6:i32 = lo I32Load v5 +0 align 2
              varst 1 v6
              br b2
            b2 in r0 preds(b0,b1):
              v7:i32 = varld 0
              v8:i32 = call $rt.nonnull v7
              v9:i32 = lo I32Load v8 +4 align 2
              v10:i32 = varld 1
              v11:i32 = lo I32Add v9 v10
              ret v11
            """, export: true);
        // a loop that reads p.A n times, p checked before the loop and in it (p does not change: the loop's check goes);
        // and q, which the loop assigns (q = q.Next at +8): its check stays
        LowMemChecks.Fn(m, """
            func $loop (i32 i32) -> (i32)
              var i32
              var i32
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              varst 0 v0
              varst 1 v1
              v2:i32 = varld 0
              v3:i32 = call $rt.nonnull v2
              v4:i32 = const 0
              varst 2 v4
              varst 3 v2
              br b1
            b1 in r0 preds(b0,b2):
              v5:i32 = varld 1
              v6:i32 = const 0
              v7:i32 = lo I32GtS v5 v6
              brif v7 b2 b3
            b2 in r0 preds(b1):
              v8:i32 = varld 0
              v9:i32 = call $rt.nonnull v8
              v10:i32 = lo I32Load v9 +0 align 2
              v11:i32 = varld 3
              v12:i32 = call $rt.nonnull v11
              v13:i32 = lo I32Load v12 +8 align 2
              varst 3 v13
              v14:i32 = varld 2
              v15:i32 = lo I32Add v14 v10
              varst 2 v15
              v16:i32 = const 1
              v17:i32 = lo I32Sub v5 v16
              varst 1 v17
              br b1
            b3 in r0 preds(b1):
              v18:i32 = varld 2
              ret v18
            """, export: true);
        // a check in a catch of a variable its try checked: it stays (the exception may have left the try before)
        LowMemChecks.Fn(m, """
            func $caught (i32) -> (i32)
              var i32
              var exn
              region r1 try in r0
              region r2 catch of r1 ref in r0
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              br b1
            b1 in r1 preds(b0):
              v1:i32 = varld 0
              v2:i32 = call $rt.nonnull v1
              v3:i32 = lo I32Load v2 +0 align 2
              ret v3
            b2 in r2:
              v4:exn = catch -1
              varst 1 v4
              v5:i32 = varld 0
              v6:i32 = call $rt.nonnull v5
              v7:i32 = lo I32Load v6 +4 align 2
              ret v7
            """);
        // a check written out (`eqz p; brif` to the helper) after a check by call of the same variable: the branch goes
        LowMemChecks.Fn(m, $"""
            func $written (i32) -> (i32)
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = varld 0
              v2:i32 = call $rt.nonnull v1
              v3:i32 = lo I32Load v2 +0 align 2
              v4:i32 = varld 0
              v5:i32 = lo I32Eqz v4
              brif v5 b1 b2
            b1 in r0 preds(b0):
              call ${ThrowNull}
              unreachable
            b2 in r0 preds(b0):
              v6:i32 = varld 0
              v7:i32 = lo I32Load v6 +4 align 2
              v8:i32 = lo I32Add v3 v7
              ret v8
            """, export: true);
        // (memory: an object at 4096 with A = 5, B = 7 and Next = 0)
        LowMemChecks.Fn(m, """
            func $setup () -> (i32)
            b0 in r0:
              v0:i32 = const 4096
              v1:i32 = const 5
              lo I32Store v0 v1 +0 align 2
              v2:i32 = const 7
              lo I32Store v0 v2 +4 align 2
              v3:i32 = const 0
              lo I32Store v0 v3 +8 align 2
              ret v1
            """, export: true);
        return (m, [("setup", [], "5"), ("twice", [4096], "19"), ("twice", [0], "throw"), ("branch", [4096], "12"), ("branch", [0], "throw"),
            ("loop", [4096, 1], "5"), ("loop", [4096, 2], "throw"), ("loop", [4096, 0], "0"), ("loop", [0, 0], "throw"), ("written", [4096], "12"), ("written", [0], "throw")]);
    }

    static void NullChecksCheck(Checks c)
    {
        var (m, _) = NullModule();
        foreach (var f in Bodies(m)) NullChecks.Run(f);
        Valid(c, m, "null checks");
        c.True("two reads of a variable and one of its copy: one check", CountCalls(Get(m, "twice"), "rt.nonnull") == 1);
        var branch = Get(m, "branch");
        c.True("the check in the branch that tested the variable goes, the one after the join stays", CountCalls(branch, "rt.nonnull") == 1
            && branch.Body!.Nodes().Single(n => NullChecks.IsCheck(n)).Block.Preds.Count == 2);
        var loop = Get(m, "loop");
        var inLoop = Graph.LoopBlocks(loop.Body!);
        c.True("the loop's check of a variable checked before it goes; that of the variable it assigns stays",
            CountCalls(loop, "rt.nonnull") == 2 && loop.Body!.Nodes().Count(n => NullChecks.IsCheck(n) && inLoop.Contains(n.Block)) == 1);
        c.True("a catch's check of what its try checked stays", CountCalls(Get(m, "caught"), "rt.nonnull") == 2);
        var written = Get(m, "written");
        c.True("a check written out after a check of the same variable goes", CountCalls(written, ThrowNull) == 0 && CountCalls(written, "rt.nonnull") == 1);
        c.True("the check's own body is left", CountCalls(Get(m, "rt.nonnull"), ThrowNull) == 1);
        // (IL2NATIVE_NO_NULL_CHECKS: what the switch turns off is all there is to it)
        c.True("a second run finds nothing more", !Bodies(m).Any(NullChecks.Run));
    }

    static void ExpandCheck(Checks c)
    {
        var (m, _) = NullModule();
        foreach (var f in Bodies(m)) NullChecks.Run(f);
        NullChecks.ExpandAll(m);
        Valid(c, m, "the checks written out");
        var loop = Get(m, "loop");
        var inLoop = Graph.LoopBlocks(loop.Body!);
        c.True("no check by call is left in the loop", !loop.Body!.Nodes().Any(n => NullChecks.IsCheck(n) && inLoop.Contains(n.Block)));
        c.True("the loop's check is a branch to the helper", loop.Body.Blocks.Count(b => inLoop.Contains(b) && b.Term is { Op: Opc.BrIf } t && t.A[0] is { Op: Opc.Lo, L: LOp.I32Eqz })
            == 1 && CountCalls(loop, ThrowNull) == 1);
        c.True("the check before the loop stays a call", CountCalls(loop, "rt.nonnull") == 1);
        c.True("a function without loops keeps its calls", CountCalls(Get(m, "branch"), "rt.nonnull") == 1);
        // what a loop calls is hot (all of its checks written out), and what that calls, to the depth given
        var (m3, _) = NullModule();
        foreach (var f in Bodies(m3)) NullChecks.Run(f);
        var all = new[] { Get(m3, "loop"), Get(m3, "twice"), Get(m3, "branch") };
        var hot = NullChecks.CalledFromLoops(all, 2);
        c.True("what a loop calls, and what that calls, counts as run as often as the loop", hot.SetEquals([Get(m3, "rt.nonnull"), Get(m3, ThrowNull)]));
        c.True("to the depth given", NullChecks.CalledFromLoops(all, 1).SetEquals([Get(m3, "rt.nonnull")]));
        var (m2, _) = NullModule();
        var t2 = Get(m2, "twice");
        c.True("whole: every check written out", NullChecks.Expand(t2, Get(m2, ThrowNull), whole: true) && CountCalls(t2, "rt.nonnull") == 0 && CountCalls(t2, ThrowNull) == 3);
        Valid(c, m2, "a whole function's checks written out");
    }

    // ------------------------------------------------------------------ init checks

    static (LowModule, List<(string, double[], string)>) InitModule()
    {
        var m = new LowModule { UsesThreads = false };
        // (the flags at 1000 and 1004; each initializer counts its runs at 2000 and sets its flag)
        IAddress Addr(string s) => new FixedAddress(s == "fa" ? 1000 : 1004);
        LowFunction Fn(string text, bool export = false)
        {
            var f = LowText.Parse(text, m, Addr);
            f.Order = m.Functions.Count + 1;
            m.Functions.Add(f);
            if (export) f.Exports.Add(f.Name);
            return f;
        }
        foreach (var (name, flag) in new[] { ("initA", "fa"), ("initB", "fb") })
            Fn($"""
                func ${name} () -> ()
                b0 in r0:
                  v0:i32 = const &{flag}+0
                  v1:i32 = const -1
                  lo I32Store v0 v1 +0 align 2
                  v2:i32 = const 2000
                  v3:i32 = lo I32Load v2 +0 align 2
                  v4:i32 = const 1
                  v5:i32 = lo I32Add v3 v4
                  lo I32Store v2 v5 +0 align 2
                  ret
                """);
        // A checked, then B, then A again (it goes), then B only on one way of a branch, then B after the join (it stays)
        Fn("""
            func $seq (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const &fa+0
              v2:i32 = lo I32Load v1 +0 align 2
              v3:i32 = const -1
              v4:i32 = lo I32Ne v2 v3
              brif v4 b1 b2
            b1 in r0 preds(b0):
              call $initA
              br b3
            b2 in r0 preds(b0):
              br b3
            b3 in r0 preds(b1,b2):
              v5:i32 = const &fa+0
              v6:i32 = lo I32Load v5 +0 align 2
              v7:i32 = const -1
              v8:i32 = lo I32Ne v6 v7
              brif v8 b4 b5
            b4 in r0 preds(b3):
              call $initA
              br b5
            b5 in r0 preds(b3,b4):
              brif v0 b6 b9
            b6 in r0 preds(b5):
              v9:i32 = const &fb+0
              v10:i32 = lo I32Load v9 +0 align 2
              v11:i32 = lo I32Ne v10 v3
              brif v11 b7 b8
            b7 in r0 preds(b6):
              call $initB
              br b8
            b8 in r0 preds(b6,b7):
              br b9
            b9 in r0 preds(b5,b8):
              v12:i32 = const &fb+0
              v13:i32 = lo I32Load v12 +0 align 2
              v14:i32 = lo I32Ne v13 v3
              brif v14 b10 b11
            b10 in r0 preds(b9):
              call $initB
              br b11
            b11 in r0 preds(b9,b10):
              v15:i32 = const 2000
              v16:i32 = lo I32Load v15 +0 align 2
              ret v16
            """, export: true);
        // a loop of n turns whose body checks A after it computed a value into a variable: the check goes before the loop,
        // under a copy of the loop's condition (n = 0: no turn, no initialization)
        Fn("""
            func $loop (i32) -> (i32)
              var i32
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = const 0
              varst 1 v1
              br b1
            b1 in r0 preds(b0,b4):
              v2:i32 = varld 1
              varst 2 v2
              v3:i32 = varld 0
              v4:i32 = varld 2
              v5:i32 = lo I32LtS v4 v3
              brif v5 b2 b5
            b2 in r0 preds(b1):
              v6:i32 = const 1
              v7:i32 = lo I32Add v4 v6
              varst 1 v7
              v8:i32 = const &fa+0
              v9:i32 = lo I32Load v8 +0 align 2
              v10:i32 = const -1
              v11:i32 = lo I32Ne v9 v10
              brif v11 b3 b4
            b3 in r0 preds(b2):
              call $initA
              br b4
            b4 in r0 preds(b2,b3):
              br b1
            b5 in r0 preds(b1):
              v12:i32 = const 2000
              v13:i32 = lo I32Load v12 +0 align 2
              ret v13
            """, export: true);
        // the same loop with a store before the check (to 3000): it stays in the loop
        Fn("""
            func $stores (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = const 0
              varst 1 v1
              br b1
            b1 in r0 preds(b0,b4):
              v3:i32 = varld 0
              v4:i32 = varld 1
              v5:i32 = lo I32LtS v4 v3
              brif v5 b2 b5
            b2 in r0 preds(b1):
              v6:i32 = const 1
              v7:i32 = lo I32Add v4 v6
              varst 1 v7
              v20:i32 = const 3000
              lo I32Store v20 v7 +0 align 2
              v8:i32 = const &fb+0
              v9:i32 = lo I32Load v8 +0 align 2
              v10:i32 = const -1
              v11:i32 = lo I32Ne v9 v10
              brif v11 b3 b4
            b3 in r0 preds(b2):
              call $initB
              br b4
            b4 in r0 preds(b2,b3):
              br b1
            b5 in r0 preds(b1):
              v12:i32 = const 2000
              v13:i32 = lo I32Load v12 +0 align 2
              ret v13
            """, export: true);
        // (the flags and the count back to zero, between the calls)
        Fn("""
            func $reset () -> (i32)
            b0 in r0:
              v0:i32 = const 0
              v1:i32 = const 1000
              lo I32Store v1 v0 +0 align 2
              lo I32Store v1 v0 +4 align 2
              v2:i32 = const 2000
              lo I32Store v2 v0 +0 align 2
              ret v0
            """, export: true);
        foreach (var f in m.Functions) if (f.Name.StartsWith("init")) f.Name = "static init " + f.Name[4..];
        return (m, [("reset", [], "0"), ("seq", [1], "2"), ("reset", [], "0"), ("seq", [0], "2"), ("seq", [1], "2"),
            ("reset", [], "0"), ("loop", [0], "0"), ("loop", [3], "1"), ("loop", [3], "1"), ("reset", [], "0"), ("stores", [0], "0"), ("stores", [2], "1")]);
    }

    static void InitChecksCheck(Checks c)
    {
        var (m, _) = InitModule();
        foreach (var f in Bodies(m)) InitChecks.Run(f);
        Valid(c, m, "init checks");
        var seq = Get(m, "seq");
        c.True("A's second check goes; B's checks stay (the first is on one way only)", CountCalls(seq, "static init A") == 1 && CountCalls(seq, "static init B") == 2);
        var loop = Get(m, "loop");
        var inLoop = Graph.LoopBlocks(loop.Body!);
        c.True("the loop's check is made before the loop", CountCalls(loop, "static init A") == 1 && !loop.Body!.Nodes().Any(n => n.Op == Opc.Call && inLoop.Contains(n.Block)));
        c.True("before the loop, under a copy of its condition", loop.Body.Nodes().Count(n => n.Op == Opc.Lo && n.L == LOp.I32LtS) == 2);
        var stores = Get(m, "stores");
        var inLoop2 = Graph.LoopBlocks(stores.Body!);
        c.True("a loop that stores before its check keeps it", stores.Body!.Nodes().Any(n => n.Op == Opc.Call && inLoop2.Contains(n.Block)));
        c.True("a second run finds nothing more", !Bodies(m).Any(InitChecks.Run));
    }

    // ------------------------------------------------------------------ same base loads

    static (LowModule, List<(string, double[], string)>) LoadModule()
    {
        var m = new LowModule { UsesThreads = false };
        LowMemChecks.Fn(m, """
            func $touch (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 100
              lo I32Store v0 v1 +8 align 2
              ret
            """);
        // p.Y += p.Vy; then p.Vy read again (+8 across a store to +4: one load); then p.Vy after a store through q (it may
        // be p: read again), after a store to p.Vy's own bytes (read again), after a call (read again); then --p.Life
        // read back (+0: the value stored)
        LowMemChecks.Fn(m, """
            func $loads (i32 i32) -> (i32)
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              varst 0 v0
              v2:i32 = varld 0
              v3:i32 = lo I32Load v2 +4 align 2
              v4:i32 = varld 0
              v5:i32 = lo I32Load v4 +8 align 2
              v6:i32 = lo I32Add v3 v5
              v7:i32 = varld 0
              lo I32Store v7 v6 +4 align 2
              v8:i32 = varld 0
              v9:i32 = lo I32Load v8 +8 align 2
              v10:i32 = const 1
              lo I32Store v1 v10 +8 align 2
              v11:i32 = varld 0
              v12:i32 = lo I32Load v11 +8 align 2
              v13:i32 = const 2
              v14:i32 = varld 0
              lo I32Store8 v14 v13 +9 align 0
              v15:i32 = varld 0
              v16:i32 = lo I32Load v15 +8 align 2
              call $touch v0
              v17:i32 = varld 0
              v18:i32 = lo I32Load v17 +8 align 2
              v19:i32 = varld 0
              v20:i32 = lo I32Load v19 +0 align 2
              v21:i32 = lo I32Sub v20 v10
              lo I32Store v19 v21 +0 align 2
              v22:i32 = varld 0
              v23:i32 = lo I32Load v22 +0 align 2
              v24:i32 = const 10
              v25:i32 = lo I32Mul v9 v24
              v26:i32 = lo I32Add v25 v12
              v27:i32 = lo I32Mul v26 v24
              v28:i32 = lo I32Add v27 v16
              v29:i32 = lo I32Add v28 v18
              v30:i32 = lo I32Add v29 v23
              ret v30
            """, export: true);
        // (memory: p at 4096 with Life 9, Y 2, Vy 3; q at 4096 too (the same object) or at 8192)
        LowMemChecks.Fn(m, """
            func $setup () -> (i32)
            b0 in r0:
              v0:i32 = const 4096
              v1:i32 = const 9
              lo I32Store v0 v1 +0 align 2
              v2:i32 = const 2
              lo I32Store v0 v2 +4 align 2
              v3:i32 = const 3
              lo I32Store v0 v3 +8 align 2
              ret v1
            """, export: true);
        // v9 = 3; v12 = 1 (q is p) or 3; v16 = 513 or 515 (the byte at +9 is 2); v18 = 100; v23 = 8
        return (m, [("setup", [], "9"), ("loads", [4096, 4096], $"{(3 * 10 + 1) * 10 + 513 + 100 + 8}"),
            ("setup", [], "9"), ("loads", [4096, 8192], $"{(3 * 10 + 3) * 10 + 515 + 100 + 8}")]);
    }

    static void SameBaseCheck(Checks c)
    {
        var (m, _) = LoadModule();
        var f = Get(m, "loads");
        c.True("the pass changes the function", SameBaseLoads.Run(f, floats: true));
        Valid(c, m, "same base loads");
        int Loads(int off) => f.Body!.Nodes().Count(n => n.Op == Opc.Lo && n.L == LOp.I32Load && n.I == off);
        c.True("p.Vy: read once across the store to p.Y, again after the store through q, the byte stored into it and the call", Loads(8) == 4);
        c.True("--p.Life read back: the value stored", Loads(0) == 1);
        c.True("a second run finds nothing more", !SameBaseLoads.Run(f, floats: true));
        // floats: false leaves a float's loads and stores alone
        var m2 = new LowModule { UsesThreads = false };
        var g = LowMemChecks.Fn(m2, """
            func $floats (i32) -> (f64)
            b0 in r0:
              v0:i32 = arg 0
              v1:f64 = lo F64Load v0 +8 align 3
              v2:f64 = lo F64Load v0 +8 align 3
              v3:f64 = lo F64Add v1 v2
              lo F64Store v0 v3 +16 align 3
              v4:f64 = lo F64Load v0 +16 align 3
              ret v4
            """);
        c.True("floats: false: a float's loads are left", !SameBaseLoads.Run(g, floats: false));
        c.True("floats: true: they go", SameBaseLoads.Run(g, floats: true) && g.Body!.Nodes().Count(n => n.Op == Opc.Lo && n.L == LOp.F64Load) == 1);
    }
}
