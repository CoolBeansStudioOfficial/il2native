// live: 1
// The work pattern (c730) with class hierarchies on both sides (docs/design/SHIFT-5.md 2.3, holder keys): the type system's members
// share a base class whose fields every kind stores; the work side's nodes share an abstract base with virtual methods, and its
// derived kinds store their own fields and the base's. A base field of the work side holds work objects only; a base field of the
// type system holds type-system objects only.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

abstract class Member { public Member Owner; public string Name; public abstract int Size { get; } }
sealed class TypeRec : Member { public Member[] Members = new Member[4]; public override int Size => Members.Length; }
sealed class MethodRec : Member { public TypeRec Returns; public override int Size => 1; }
sealed class FieldRec : Member { public TypeRec Type; public override int Size => 2; }
class Context { public TypeRec[] Types = new TypeRec[3]; public int Sum; }

abstract class Node : Tracked { public Node Next; public Node Parent; public abstract int Eval(); public virtual void Attach(Node p) { Parent = p; } }
sealed class Call : Node { public MethodRec Target; public Node[] Args = new Node[2]; public override int Eval() => Target.Size + (Args[0]?.Eval() ?? 0); public override void Attach(Node p) { base.Attach(p); p.Next ??= this; } }
sealed class Load : Node { public FieldRec Field; public Node Object; public override int Eval() => Field.Size; }
sealed class Const : Node { public int Value; public override int Eval() => Value; }
sealed class Block : Tracked { public Node Root; public Member Of; public Block Outer; }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        for (int t = 0; t < 3; t++)
        {
            var tr = new TypeRec { Name = "T" + t };
            c.Types[t] = tr;
        }
        foreach (var tr in c.Types)
            for (int k = 0; k < 4; k++)
                tr.Members[k] = k % 2 == 0 ? new MethodRec { Owner = tr, Name = tr.Name + "::M" + k, Returns = c.Types[k % 3] } : new FieldRec { Owner = tr, Name = tr.Name + "::F" + k, Type = c.Types[(k + 1) % 3] };
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Block Lower(TypeRec t, Block outer, int depth)
    {
        var block = new Block { Of = t, Outer = outer };
        Node root = new Const { Value = depth };
        foreach (var m in t.Members)
        {
            Node n = m is MethodRec mr ? new Call { Target = mr } : new Load { Field = (FieldRec)m, Object = root };
            if (n is Call call) { call.Args[0] = root; call.Args[1] = n; }   // an argument that is the call itself: a cycle
            root.Attach(n);
            n.Attach(root);
            root = n;
        }
        block.Root = root;
        return block;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        Block outer = null;
        int sum = 0;
        for (int r = 0; r <= phase; r++)
            foreach (var t in c.Types) { outer = Lower(t, outer, r); sum += outer.Root.Eval(); }
        return sum;
    }

    static int Settle()
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        return Tracked.Live;
    }

    static void Main()
    {
        s_ctx = Open();
        for (int phase = 0; phase < 4; phase++)
            Console.WriteLine($"phase {phase}: sum {Phase(s_ctx, phase)}, work objects live after it: {Settle()}");
        s_ctx.Types = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
