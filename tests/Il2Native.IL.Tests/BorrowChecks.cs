using Il2Native.IL.Ir;
using Il2Native.IL.Lower;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

/// <summary>Memory/Borrows.cs: which loads stay Guaranteed and which flip, on a program
/// reached and solved by the real reach phase (Solver over IlCompiler), each body analysed twice: with the naive
/// plan's Retain and Release nodes in it, and with them taken out again (the planner's view: releases implied by last
/// uses). Each rule's check fails when the rule is broken on purpose: IL2NATIVE_SPEC_BORROWS_BREAK (proof 1 ignores
/// the body's stores), IL2NATIVE_INIT_ONLY_BREAK, IL2NATIVE_SELF_STORES_BREAK; and when it is switched off:
/// IL2NATIVE_NO_INIT_ONLY, IL2NATIVE_NO_SELF_STORES, IL2NATIVE_NO_LOCAL_BORROWS, IL2NATIVE_NO_STATIC_BORROWS...</summary>
static class BorrowChecks
{
    const string Source = """
        using System;
        public delegate void Act();
        public class Node
        {
            public Node Next; public object Val; public readonly object Ro;
            public Node(object r) { Ro = r; }
        }
        public static unsafe class B
        {
            static object s_o;
            static int s_n;
            static void Use(object o) { s_n++; }
            static void Clobber(Node n) { n.Val = null; }
            static Node Make() => new Node(null);
            public static object Field(Node n) { var v = n.Val; Use(v); return v; }
            public static object AcrossCall(Node n) { var v = n.Val; Clobber(n); Use(v); return v; }
            public static object AcrossStore(Node n, object w) { var v = n.Val; n.Val = w; Use(v); return null; }
            public static object Nested(Node n) { var v = n.Next.Next.Val; Use(v); return v; }
            public static object TooLong(Node n) { var v = n.Next.Next.Next.Val; Use(v); return v; }
            public static int Loop(Node h) { int c = 0; for (var n = h; n != null; n = n.Next) { Use(n.Val); c++; } return c; }
            public static int LoopFromField(Node h) { int c = 0; for (var n = h.Next; n != null; n = n.Next) { Use(n.Val); c++; } return c; }
            public static int LoopWrite(Node h) { int c = 0; for (var n = h; n != null; n = n.Next) { n.Val = null; Use(n); c++; } return c; }
            public static object ReadOnly(Node n, Act a) { var v = n.Ro; a(); Use(v); return v; }
            public static object Wild(Node n, Act a) { var v = n.Val; a(); Use(v); return v; }
            public static object Static() { var v = s_o; Use(v); return v; }
            public static object StaticStore(object w) { var v = s_o; s_o = w; Use(v); return v; }
            public static object SelfStore(Node n, Node m) { var v = n.Val; m.Val = v; Use(v); return v; }
            // (Volatile.Write<T> of a reference type writes through a ref reinterpreted as a struct with the field: the memory is the original ref's)
            public struct Cell { public object V; }
            static void Put(ref object loc, object w) { System.Runtime.CompilerServices.Unsafe.As<object, Cell>(ref loc).V = w; }
            public static object ReinterpretInBody(object w) { var v = s_o; System.Runtime.CompilerServices.Unsafe.As<object, Cell>(ref s_o).V = w; Use(v); return v; }
            public static object ReinterpretViaCall(object w) { var v = s_o; Put(ref s_o, w); Use(v); return v; }
            public static object Elem(object[] a) { var v = a[0]; Use(v); return v; }
            public static object ElemCovariant(object[] a, string[] s, string w) { var v = a[0]; s[1] = w; Use(v); return v; }
            public static object RootDies() { var v = Make().Val; Use(v); return v; }
            public static object RootLives() { var m = Make(); var v = m.Val; Use(v); Use(m); return m; }
            public static object Cast(Node n) { var v = (string)n.Val; Use(v); return v; }
            // (raw stores into the body's stackalloc buffer and into an array's elements, between a borrowed load and its use)
            public static int Stack(Node n, int x)
            {
                var v = n.Val; char* p = stackalloc char[16]; int i = 16;
                do { p[--i] = (char)('0' + x % 10); x /= 10; } while (x != 0);
                Use(v); return i + p[15];
            }
            public static int StackBytes(Node n, int x) { var v = n.Val; byte* p = stackalloc byte[16]; System.Runtime.CompilerServices.Unsafe.InitBlock(p, 0, 16); p[3] = (byte)x; Use(v); return p[3]; }
            public static int FreshArray(Node n, int x) { var v = n.Val; var a = new char[16]; fixed (char* p = a) { p[0] = (char)x; p[1] = 'b'; } Use(v); return a[0]; }
            public static int RawParam(Node n, char* q) { var v = n.Val; q[0] = 'a'; Use(v); return q[0]; }
            // (block writes through typed raw pointers: char* places as the char-width keys; byte* and void* are the generic pointers and stay Wild)
            static void Fill(char* d) { System.Runtime.CompilerServices.Unsafe.InitBlock(d, 0, 8); }
            static void FillBytes(byte* d) { System.Runtime.CompilerServices.Unsafe.InitBlock(d, 0, 8); }
            public static object TypedCopy(Node n, char* d, char* s) { var v = n.Val; System.Runtime.CompilerServices.Unsafe.CopyBlock(d, s, 8); Use(v); return v; }
            public static object ByteCopy(Node n, byte* d, byte* s) { var v = n.Val; System.Runtime.CompilerServices.Unsafe.CopyBlock(d, s, 8); Use(v); return v; }
            public static object VoidCopy(Node n, void* d, void* s) { var v = n.Val; System.Runtime.CompilerServices.Unsafe.CopyBlock(d, s, 8); Use(v); return v; }
            public static object TypedViaCallee(Node n, char* d) { var v = n.Val; Fill(d); Use(v); return v; }
            public static object BytesViaCallee(Node n, byte* d) { var v = n.Val; FillBytes(d); Use(v); return v; }
        }
        public unsafe class Program
        {
            public static void Main()
            {
                var n = new Node("r"); n.Next = n; var a = new object[2]; Act act = () => { };
                B.Field(n); B.AcrossCall(n); B.AcrossStore(n, "w"); B.Nested(n); B.TooLong(n); B.Loop(n); B.LoopFromField(n); B.LoopWrite(n);
                B.ReadOnly(n, act); B.Wild(n, act); B.Static(); B.StaticStore("x"); B.SelfStore(n, n); B.ReinterpretInBody("y"); B.ReinterpretViaCall("z"); B.Elem(a); B.ElemCovariant(a, new string[2], "s");
                B.RootDies(); B.RootLives(); B.Cast(n);
                char ch = 'c'; B.Stack(n, 123); B.StackBytes(n, 4); B.FreshArray(n, 5); B.RawParam(n, &ch);
                char* cs = stackalloc char[8]; byte* bs = stackalloc byte[16];
                B.TypedCopy(n, cs, cs + 4); B.ByteCopy(n, bs, bs + 8); B.VoidCopy(n, bs, bs + 8); B.TypedViaCallee(n, cs); B.BytesViaCallee(n, bs);
            }
        }
        """;

    // (a release between a borrowed load and its use, in a program of its own: a finalizer anywhere makes a release of
    // `object` run program code, so the program above has none. A class with no finalizer frees itself only; a finalizer
    // that writes the borrowed field's holder runs at the release)
    const string ReleaseSource = """
        public class Node { public object Val; }
        public class Plain { public int X; }
        public class Fin { public Node N; ~Fin() { if (N != null) N.Val = null; } }
        public static class B
        {
            static int s_n;
            static void UseP(Plain p) { s_n += p.X; }
            static void UseF(Fin f) { s_n++; }
            static void Use(object o) { s_n++; }
            public static object ReleasePlain(Node n) { var v = n.Val; var p = new Plain(); UseP(p); Use(v); return v; }
            public static object ReleaseFin(Node n) { var v = n.Val; var f = new Fin(); f.N = n; UseF(f); Use(v); return v; }
        }
        public class Program { public static void Main() { var n = new Node { Val = "v" }; B.ReleasePlain(n); B.ReleaseFin(n); } }
        """;

    static void RunReleases(Checks c)
    {
        var lib = Build.CoreLib();
        var prog = Build.Program("borrows_releases", ReleaseSource);
        var ctx = new IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var mod = ctx.Load("borrows_releases");
        var solver = new Solver(new IlCompiler(ctx));
        solver.Root(mod.EntryPoint!);
        solver.Reach();
        var sol = solver.Solve();
        var type = (MetadataType)mod.GetType(""u8, "B"u8);
        List<(OwnFact Own, bool Flipped)> Loads(string name)
        {
            var m = type.GetMethods().Single(x => x.GetName() == name);
            var body = (solver.Take(m) ?? throw new Exception(name + " not reached")).Body!;
            var info = Ownership.Run(body);
            // (the planner's view: no counts in the body, releases implied by last uses; the naive plan's own count of the
            // argument around the load would be a release of a Node)
            foreach (var bl in body.Blocks) { bl.Code.RemoveAll(n => n.Op is Opc.Retain or Opc.Release); foreach (var n in bl.Code) n.Moves = 0; }
            var f = Borrows.Analyze(new PlanContext(m, body, sol, Variant.Entry), info);
            return body.Blocks.SelectMany(b => b.Code).Where(n => n.Kind == VK.Ref && n.Op == Opc.LdFld).Select(n => (f.Own[n], f.Flipped[n])).ToList();
        }
        c.Section("borrows: releases");
        var plain = Loads("ReleasePlain");
        c.True("a release of a class with no finalizer while a field is borrowed: borrowed", plain.Count > 0 && plain.All(x => x.Own.Kind == OwnKind.Guaranteed));
        c.True("a release of a class whose finalizer writes the borrowed field's holder: flips", Loads("ReleaseFin").Any(x => x.Flipped));
    }

    const string NoLocalSource = """
        public class Node { public Node Next; public object Val; }
        public static class W
        {
            static int s_n;
            static void Use(object o) { s_n++; }
            public static int Walk(Node h) { int c = 0; for (var n = h; n != null; n = n.Next) { Use(n.Val); c++; } return c; }
        }
        public class Program { public static void Main() { W.Walk(new Node { Next = new Node() }); } }
        """;

    /// <summary>IL2NATIVE_NO_LOCAL_BORROWS: the walk's phi is Owned, so n.Next, read out of it, cannot be borrowed with the phi kept
    /// alive for it (Plan.Keep): it flows back into the phi, becomes the next root, and the kept one is never released (f1015
    /// left every walked node one count up at exit). It flips, as a root that dies; n.Val, used only by a call, may stay borrowed.</summary>
    static void RunNoLocal(Checks c)
    {
        var lib = Build.CoreLib();
        var prog = Build.Program("borrows_nolocal", NoLocalSource);
        var ctx = new IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var mod = ctx.Load("borrows_nolocal");
        var solver = new Solver(new IlCompiler(ctx));
        solver.Root(mod.EntryPoint!);
        solver.Reach();
        var sol = solver.Solve();
        var m = ((MetadataType)mod.GetType(""u8, "W"u8)).GetMethods().Single(x => x.GetName() == "Walk");
        var body = (solver.Take(m) ?? throw new Exception("Walk not reached")).Body!;
        var info = Ownership.Run(body);
        foreach (var bl in body.Blocks) { bl.Code.RemoveAll(n => n.Op is Opc.Retain or Opc.Release); foreach (var n in bl.Code) n.Moves = 0; }
        bool old = Borrows.NoLocal;
        Borrows.NoLocal = true;
        BorrowFacts f;
        try { f = Borrows.Analyze(new PlanContext(m, body, sol, Variant.Entry), info); }
        finally { Borrows.NoLocal = old; }
        c.Section("borrows: IL2NATIVE_NO_LOCAL_BORROWS (f1015)");
        var next = body.Blocks.SelectMany(b => b.Code).Where(n => n.Op == Opc.LdFld && n.X is FieldDesc fd && fd.GetName() == "Next").ToList();
        var phis = body.Blocks.SelectMany(b => b.Phis).Where(n => n.Kind == VK.Ref).ToList();
        c.True("the walk's phi is Owned with the switch on", phis.Count > 0 && phis.All(x => f.Own[x].Kind != OwnKind.Guaranteed));
        c.True($"n.Next, an input of the phi it is read out of, is not borrowed ({string.Join(", ", next.Select(x => f.Own[x].Kind))})", next.Count > 0 && next.All(x => f.Own[x].Kind != OwnKind.Guaranteed));
    }

    public static void Run(Checks c)
    {
        RunReleases(c);
        RunNoLocal(c);
        var lib = Build.CoreLib();
        var prog = Build.Program("borrows", Source);
        var ctx = new IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var mod = ctx.Load("borrows");
        var comp = new IlCompiler(ctx);
        var solver = new Solver(comp);
        solver.Root(mod.EntryPoint!);
        solver.Reach();
        var sol = solver.Solve();
        var type = (MetadataType)mod.GetType(""u8, "B"u8);

        foreach (bool planned in new[] { true, false })
        {
            c.Section("borrows (" + (planned ? "naive plan's counts in the body" : "no counts in the body: implied releases") + ")");
            // the loads of a method (field, element, static, variable reads of references), with their facts
            var analysed = new Dictionary<string, (Body, BorrowFacts)>();
            List<(Node Load, OwnFact Own, bool Flipped)> Loads(string name, Opc? phi = null)
            {
                if (!analysed.TryGetValue(name, out var bf))
                {
                    var m = type.GetMethods().Single(x => x.GetName() == name);
                    var u = solver.Take(m) ?? throw new Exception(name + " not reached");
                    var b0 = u.Body!;
                    var info = Ownership.Run(b0);
                    if (!planned)
                        foreach (var b in b0.Blocks) { b.Code.RemoveAll(n => n.Op is Opc.Retain or Opc.Release); foreach (var n in b.Code) n.Moves = 0; }
                    analysed[name] = bf = (b0, Borrows.Analyze(new PlanContext(m, b0, sol, Variant.Entry), info));
                }
                var (body, f) = bf;
                var ops = phi is { } p ? new[] { p } : new[] { Opc.LdFld, Opc.LdElem, Opc.LdSFld, Opc.VarLd };
                return body.Blocks.SelectMany(b => b.Phis.Concat(b.Code)).Where(n => n.Kind == VK.Ref && ops.Contains(n.Op)).Select(n => (n, f.Own[n], f.Flipped[n])).ToList();
            }
            bool AllBorrowed(string name, Opc? op = null) { var l = Loads(name, op); return l.Count > 0 && l.All(x => x.Own.Kind == OwnKind.Guaranteed); }
            bool AnyFlipped(string name) => Loads(name).Any(x => x.Flipped);
            // (each method's body is taken once from the solver: re-reach for the second pass)
            if (!planned) { solver = new Solver(comp); solver.Root(mod.EntryPoint!); solver.Reach(); sol = solver.Solve(); }

            c.True("a field read used by a call that writes nothing: borrowed", AllBorrowed("Field"));
            c.True("a call that writes the field: the borrow flips", AnyFlipped("AcrossCall"));
            c.True("the body's own store to the field: flips (IL2NATIVE_SPEC_BORROWS_BREAK breaks this)", AnyFlipped("AcrossStore"));
            c.True("n.Next.Next.Val (3 steps): borrowed", AllBorrowed("Nested"));
            c.True("four steps: generic, Owned without a path", Loads("TooLong").Any(x => x.Own.Kind == OwnKind.Owned && !x.Flipped));
            c.True("a loop over n = n.Next: the phi is borrowed (IL2NATIVE_NO_LOCAL_BORROWS turns it off)", AllBorrowed("Loop", Opc.Phi));
            c.True("the loop's reads of n.Next and n.Val: borrowed", AllBorrowed("Loop"));
            c.True("a loop from a field (h.Next): the phi is borrowed", AllBorrowed("LoopFromField", Opc.Phi));
            c.True("a loop that stores n.Val: n.Next's loop still holds, n.Val's read is gone", AllBorrowed("LoopWrite", Opc.Phi));
            c.True("a readonly field across an unknown call: borrowed (init-only; IL2NATIVE_NO_INIT_ONLY flips it)", AllBorrowed("ReadOnly"));
            c.True("a plain field across an unknown call: flips (IL2NATIVE_INIT_ONLY_BREAK breaks this)", AnyFlipped("Wild"));
            c.True("a static read: borrowed", AllBorrowed("Static"));
            c.True("a static stored while borrowed: flips", AnyFlipped("StaticStore"));
            c.True("a store of the borrowed value itself: still borrowed (IL2NATIVE_NO_SELF_STORES flips it)", AllBorrowed("SelfStore"));
            c.True("a static written through a ref reinterpreted as another type (Unsafe.As), in the body: flips", AnyFlipped("ReinterpretInBody"));
            c.True("a static written through a reinterpreted ref in a callee: flips", AnyFlipped("ReinterpretViaCall"));
            c.True("an element read: borrowed", AllBorrowed("Elem"));
            c.True("a store into a string[] while an object[] element is borrowed: flips (array covariance)", AnyFlipped("ElemCovariant"));
            // (the plan keeps the root alive to the borrow's last use: borrowed; IL2NATIVE_NO_ROOT_EXTEND=1: flips, the root dies)
            if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_ROOT_EXTEND") == "1") c.True("a field of a call's result that dies at once: flips (the root dies)", AnyFlipped("RootDies"));
            else c.True("a field of a call's result that dies at once: borrowed, the root kept alive to its last use", AllBorrowed("RootDies"));
            c.True("a field of a value live over the borrow: borrowed", AllBorrowed("RootLives"));
            c.True("a cast of a borrowed field: borrowed with it", AllBorrowed("Cast"));
            // (a raw store places by MethodSummary.RawTargetOf; IL2NATIVE_NO_RAW_FRAME_WRITES=1: each is Wild and flips)
            bool frame = !MethodSummary.NoRawFrameWrites;
            c.True("raw stores into a stackalloc buffer while a field is borrowed: " + (frame ? "borrowed" : "flips (switched off)"), frame ? AllBorrowed("Stack") : AnyFlipped("Stack"));
            c.True("Unsafe.InitBlock of a stackalloc buffer while a field is borrowed: " + (frame ? "borrowed" : "flips (switched off)"), frame ? AllBorrowed("StackBytes") : AnyFlipped("StackBytes"));
            c.True("raw stores through `fixed` over a char[] while an object field is borrowed: " + (frame ? "borrowed" : "flips (switched off)"), frame ? AllBorrowed("FreshArray") : AnyFlipped("FreshArray"));
            c.True("a raw store through a pointer parameter while a field is borrowed: flips", AnyFlipped("RawParam"));
            // (the typed raw block rule, MethodSummary.TypedBlockKeys; IL2NATIVE_NO_TYPED_RAW_BLOCKS=1: Wild, flips)
            bool typed = !MethodSummary.NoTypedRawBlocks;
            c.True("Unsafe.CopyBlock through char* parameters while an object field is borrowed: " + (typed ? "borrowed" : "flips (switched off)"), typed ? AllBorrowed("TypedCopy") : AnyFlipped("TypedCopy"));
            c.True("a callee's InitBlock through its char* parameter: " + (typed ? "borrowed" : "flips (switched off)"), typed ? AllBorrowed("TypedViaCallee") : AnyFlipped("TypedViaCallee"));
            c.True("Unsafe.CopyBlock through byte* (a generic pointer): flips", AnyFlipped("ByteCopy"));
            c.True("Unsafe.CopyBlock through void*: flips", AnyFlipped("VoidCopy"));
            c.True("a callee's InitBlock through its byte* parameter: flips", AnyFlipped("BytesViaCallee"));
        }
    }
}
