using Il2Native.IL.Ir;
using Il2Native.IL.Lower;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

/// <summary>Memory/Groups.cs: which types are cycle-capable and which kind each store
/// site gets, on a program reached and solved twice by the real reach phase (the second solve is the first with type
/// sets, which the groups are built from). Each rule's check fails when the rule is switched off
/// (IL2NATIVE_NO_FRESH_STORES, IL2NATIVE_NO_ISO_STORES, IL2NATIVE_NO_DOWN_STORES, IL2NATIVE_NO_CONSTRUCTION_EDGES,
/// IL2NATIVE_NO_CHAIN_PROOFS) and each soundness check when its proof is broken on purpose (IL2NATIVE_FRESH_BREAK,
/// IL2NATIVE_ISO_BREAK, IL2NATIVE_DOWN_BREAK).</summary>
static class GroupChecks
{
    const string Source = """
        using System;
        // a binary tree: every store is of a new leaf (isolated) into a node read down from the root
        public class Tree { public Tree L, R; public int V; public Tree(int v) { V = v; } }
        // a list built at the front: the link is stored by the constructor, into its own new object
        public class Cons { public Cons Next; public int V; public Cons(int v, Cons next) { V = v; Next = next; } }
        // a list whose links are rewired down the chain only (ChainStores' case)
        public class Link { public Link Next; public int V; }
        // a real cycle: each stores the other (two fields hold the other type, so it is no part pair)
        public class A { public B B, B1; }
        public class B { public A A; }
        // a fresh object that holds the container: not isolated (A2 <-> B2)
        public class A2 { public B2 B, B1; }
        public class B2 { public A2 A; }
        // the same pair with one field each: a part pair, whose owner holds the other (a mutual reference of two classes)
        public class A3 { public B3 B; }
        public class B3 { public A3 A; }
        // a parent pointer stored by the parent: a part pair (5.2 a, b)
        public class Parent { public Child First; public void Make() { First = new Child { Up = this }; } }
        public class Child { public Parent Up; }
        // the same, but each of the two also refers to a peer of its own type and back: real cycles that stay (no pair)
        public class PP { public PQ Q; public PP Peer; public void Add(PQ c) { c.Up = this; Q = c; } }
        public class PQ { public PP Up; public PQ Peer; }
        // owned arrays: a holder fills a new array and keeps it; arrays of the same type elsewhere are written later
        public class Item { public readonly Holder Owner; public Item(Holder h) { Owner = h; } }
        public class Holder { public Item[] Items; public Holder(int n) { var a = new Item[n]; for (int i = 0; i < n; i++) a[i] = new Item(null); Items = a; } }
        public class Bag { public Item[] Slots = new Item[2]; public void Put(Item x) { Slots[0] = x; } }
        // a store into what a fresh-returning method gave; a store into a parameter every caller passes fresh
        public class Q { public Q Next; }
        public class W { public W Next; }
        public class W2 { public W2 Next; }
        // StringBuilder's chunks: a new chunk made from this, holding what it read out of this, stored into this
        public class Chunk
        {
            public Chunk Prev; public char[] Chars;
            public Chunk(int n) { Chars = new char[n]; }
            Chunk(Chunk from) { Chars = from.Chars; Prev = from.Prev; }
            public void Expand() { Prev = new Chunk(this); Chars = new char[8]; }
        }
        // the same, but the new chunk holds this itself: a real cycle
        public class Loop
        {
            public Loop Prev;
            public Loop() { }
            Loop(Loop from) { Prev = from; }
            public void Expand() { Prev = new Loop(this); }
        }
        // a tree grown after a static reader walked it (the reader keeps its argument in: KeepsArg0 of a static method)
        public class Tr { public Tr L; public int V; }
        // a list reversed in place (a reversal loop), and the same loop with the store made conditional: not one
        public class Rv { public Rv Next; public int V; }
        public class Rc { public Rc Next; public int V; }
        public static class P
        {
            static Tr BuildTr(int d) { var t = new Tr { V = d }; if (d > 0) t.L = BuildTr(d - 1); return t; }
            static int WalkTr(Tr t) => t == null ? 0 : t.V + WalkTr(t.L);
            static void Grow() { var root = BuildTr(3); Console.WriteLine(WalkTr(root)); root.L = BuildTr(2); }
            static Rv MakeRv(int n) { Rv h = null; for (int i = 0; i < n; i++) { var x = new Rv(); x.Next = h; h = x; } return h; }
            static Rv Reverse(Rv head) { Rv prev = null; for (var n = head; n != null;) { var next = n.Next; n.Next = prev; prev = n; n = next; } return prev; }
            static Rc Skip(Rc head, bool f) { Rc prev = null; for (var n = head; n != null;) { var next = n.Next; if (f) n.Next = prev; prev = n; n = next; } return prev; }
            static Tree Insert(Tree root, int v)
            {
                if (root == null) return new Tree(v);
                var t = root;
                while (true)
                {
                    if (v < t.V) { if (t.L == null) { t.L = new Tree(v); break; } t = t.L; }
                    else { if (t.R == null) { t.R = new Tree(v); break; } t = t.R; }
                }
                return root;
            }
            static Link MakeLinks(int n) { Link h = null; for (int i = 0; i < n; i++) { var l = new Link(); l.V = i; l.Next = h; h = l; } return h; }
            static void RemoveNext(Link x) { if (x.Next != null) x.Next = x.Next.Next; }
            static Q MakeQ() => new Q();
            static void Chain() { var q0 = new Q(); q0.Next = new Q(); var q = MakeQ(); q.Next = q0; Console.WriteLine(q.Next != null); }
            static void Hook(W w, W v) { w.Next = v; }
            static void Self(W2 p, W2 q) { p.Next = q; }
            static void Selfs() { var o = new W2(); Self(o, o); }
            static void Hooks() { var v = new W(); v.Next = new W(); Hook(new W(), v); Hook(new W(), v); }
            static void Tie(A a, B b) { a.B = b; a.B1 = b; b.A = a; }
            static void Tie2(A2 a) { var b = new B2(); b.A = a; a.B = b; a.B1 = b; }
            public static void Main()
            {
                Tree r = null; foreach (var v in new[] { 5, 3, 8, 1 }) r = Insert(r, v);
                Cons c = null; for (int i = 0; i < 3; i++) c = new Cons(i, c);
                var l = MakeLinks(4); RemoveNext(l);
                Tie(new A(), new B());
                Tie2(new A2());
                var a3 = new A3(); var b3 = new B3(); a3.B = b3; b3.A = a3;
                new Parent().Make();
                var pp = new PP(); var q1 = new PQ(); var q2 = new PQ(); q1.Peer = q2; q2.Peer = q1; pp.Add(q1); var pp2 = new PP(); pp.Peer = pp2; pp2.Peer = pp;
                var ch = new Chunk(4); ch.Expand(); ch.Expand(); var lp = new Loop(); lp.Expand();
                Chain(); Hooks(); Selfs();
                Grow(); Console.WriteLine(Reverse(MakeRv(3)).V); Console.WriteLine(Skip(new Rc(), true) != null);
                var hold = new Holder(2); var bag = new Bag(); bag.Put(new Item(hold)); bag.Put(hold.Items[0]);
                Console.WriteLine(r.V + c.V + l.V);
            }
        }
        """;

    /// <summary>IL2NATIVE_NO_ALLOC_REDIRECT=1: AllocObject asks rt.scc_of at each call, so a cycle-capable type's allocation must stay
    /// AllocObject's; the size-class functions (AllocClasses) took it over without the arena prefix and the arena code read past the
    /// object (f1001, f1011, f1013: memory access out of bounds in Rt.ArenaLink).</summary>
    static void NoAllocRedirect(Checks c)
    {
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) { c.Info("no framework: the IL2NATIVE_NO_ALLOC_REDIRECT run skipped"); return; }
        // (f1001's shapes: chains of a class and its subclass held by weak references, ring cells, pairs and trios)
        var src = File.ReadAllText(Build.Here("FrameworkPrograms/f1001_destroy_shapes.cs"));
        var plain = EndToEnd.Run(EndToEnd.CompileOnFramework(fw, "groups_alloc_redirect", src), "groups_alloc_redirect", live: false);
        bool old = IlCompiler.s_noAllocRedirect;
        IlCompiler.s_noAllocRedirect = true;
        byte[] wasm;
        try { wasm = EndToEnd.CompileOnFramework(fw, "groups_no_alloc_redirect", src); }
        finally { IlCompiler.s_noAllocRedirect = old; }
        var output = EndToEnd.Run(wasm, "groups_no_alloc_redirect", live: false);
        c.True($"IL2NATIVE_NO_ALLOC_REDIRECT: f1001's cycle-capable shapes run as with the redirect ({output.Trim().Split('\n')[0]})", output == plain && !output.Contains("RuntimeError"));
    }

    public static void Run(Checks c)
    {
        c.Section("groups: the type graph, cycle capability and store kinds");
        if (Groups.Off) { c.Info("IL2NATIVE_NO_GROUPS=1: skipped"); return; }
        NoAllocRedirect(c);
        var lib = Build.CoreLib();
        var prog = Build.Program("groups", Source);
        var ctx = new IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var mod = ctx.Load("groups");
        var comp = new IlCompiler(ctx);
        ProgramSolution? sol = null;
        for (int round = 0; round < 2; round++)
        {
            var solver = new Solver(comp);
            solver.Root(mod.EntryPoint!);
            solver.Reach();
            sol = solver.Solve();
        }
        var g = Groups.Of(sol!);
        c.True("the groups were computed on the second solve (type sets solved)", g != null);
        if (g == null) return;
        TypeDesc T(string name) => mod.GetType(""u8, System.Text.Encoding.UTF8.GetBytes(name));
        var p = (MetadataType)T("P");
        List<StoreKind> Stores(string method, string field)
        {
            var m = p.GetMethods().Single(x => x.GetName() == method);
            var body = sol!.HeldBody(m) ?? sol.BodyOf(m) ?? throw new Exception(method + ": no body");
            return body.Blocks.SelectMany(b => b.Code).Where(n => n.Op == Opc.StFld && n.X is FieldDesc f && f.GetName() == field).Select(n => g.KindOf(m, n)).ToList();
        }
        bool Acyclic(string type) => g.SccOf(T(type)) == 0;

        c.True("a tree whose leaves are new objects stored down from the root: acyclic (IL2NATIVE_NO_ISO_STORES makes it capable)", Acyclic("Tree"));
        c.True("a list whose links its constructor stores into its own new object: acyclic (IL2NATIVE_NO_CONSTRUCTION_EDGES or IL2NATIVE_NO_FRESH_STORES makes it capable)", Acyclic("Cons"));
        c.True("a list built into fresh links and rewired down the chain (x.Next = x.Next.Next): acyclic (IL2NATIVE_NO_FRESH_STORES or IL2NATIVE_NO_DOWN_STORES makes it capable)", Acyclic("Link"));
        c.True("two objects stored into each other: cycle-capable, one group (IL2NATIVE_FRESH_BREAK and IL2NATIVE_DOWN_BREAK break this)", !Acyclic("A") && g.SccOf(T("A")) == g.SccOf(T("B")));
        c.True("their stores are Link", Stores("Tie", "B").SequenceEqual([StoreKind.Link]) && Stores("Tie", "A").SequenceEqual([StoreKind.Link]));
        c.True("a new object that holds the container is not isolated: A2 and B2 cycle-capable (IL2NATIVE_ISO_BREAK breaks this)", !Acyclic("A2"));
        c.True("the store into the new object is Fresh, the store of it into the container Link", Stores("Tie2", "A").SequenceEqual([StoreKind.Fresh]) && Stores("Tie2", "B").SequenceEqual([StoreKind.Link]));
        c.True("a parent pointer stored by the parent: a part pair, neither type cycle-capable (IL2NATIVE_NO_PARTS makes them capable)", Acyclic("Parent") && Acyclic("Child") && g.PartPairs >= 1);
        c.True("two classes that refer to each other by one field each: a part pair (IL2NATIVE_NO_PARTS makes them capable)", Acyclic("A3") && Acyclic("B3"));
        c.True("the same with a real cycle in each class: cycle-capable, no pair (IL2NATIVE_PARTS_BREAK breaks this)", !Acyclic("PP") && !Acyclic("PQ"));
        c.True("an array field filled while fresh and never written again (owned arrays): Holder and Item acyclic though Item[] elements are written elsewhere (IL2NATIVE_NO_OWNED_ARRAYS makes them capable)", Acyclic("Holder") && Acyclic("Item"));
        c.True("a store into the object a fresh-returning method gave: acyclic (IL2NATIVE_NO_FRESH_RETURNS makes it capable)", Acyclic("Q"));
        c.True("a store into a parameter every caller passes a new object for: acyclic (IL2NATIVE_NO_FRESH_PARAMS makes it capable)", Acyclic("W"));
        c.True("a new object holding only what it read out of the container, stored into it (StringBuilder's chunks): acyclic (IL2NATIVE_NO_DOWN_STORES makes it capable)", Acyclic("Chunk"));
        c.True("a new object holding the container itself, stored into it: cycle-capable", !Acyclic("Loop"));
        {
            // the facts as lowering reads them (Memory/StoreKinds.cs's contract): a store through the object into an Inside
            // field is Link and into any other field Plain; an array type is cycle-capable exactly when its elements are Inside
            var lf = new GroupFactsAdapter(g);
            bool contract = true;
            foreach (var m in sol!.Methods.Items)
                if (sol.HeldBody(m) is { } body)
                    foreach (var n in body.Blocks.SelectMany(b => b.Code))
                        if (n.Op == Opc.StFld && n.A.Length > 1 && n.A[0].Kind == VK.Ref && n.A[1].Kind == VK.Ref && n.X is FieldDesc f)
                            contract &= lf.IsInsideField(f) ? lf.KindOf(m, n) is StoreKind.Link or StoreKind.Fresh : lf.KindOf(m, n) == StoreKind.Plain;
            foreach (var t in sol.Constructed.Where(t => t is ArrayType))
                contract &= lf.IsInsideElements(t) == lf.CycleTypes.Contains(t);
            c.True("the lowering facts keep the store kinds' contract (Inside fields Link or Fresh, every other Plain; arrays capable exactly when their elements are Inside)", contract);
            c.True("the lowering facts: the real cycle's types are members", lf.Any && lf.SccOf(T("A")) > 0 && lf.SccOf(T("Tree")) == 0);
        }
        c.True("one new object passed for two parameters, stored into itself: cycle-capable (a parameter passed twice is no fresh one)", !Acyclic("W2"));
        c.True("a tree grown after a static method walked it: acyclic (IL2NATIVE_NO_STATIC_KEEPS makes it capable)", Acyclic("Tr"));
        c.True("a list reversed in place, prev starting null: acyclic (IL2NATIVE_NO_REVERSAL makes it capable)", Acyclic("Rv"));
        c.True("the same loop with the store conditional: cycle-capable (IL2NATIVE_REVERSAL_BREAK breaks this)", !Acyclic("Rc"));
        c.True("the types of the program on no cycle (string, the entry's class) are in no group", Acyclic("P"));
    }
}
