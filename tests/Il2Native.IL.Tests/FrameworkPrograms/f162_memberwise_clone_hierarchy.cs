// The shape of Roslyn's bound tree: a hierarchy of classes (BoundNode > BoundExpression > BoundFieldAccess) with flags, references, an
// ImmutableArray-like struct (a reference to an array), enums and a constant; a With... method that clones the node (MemberwiseClone)
// and changes a flag on the clone; clones of clones, of nodes with null and non-null children, and the originals unchanged.
using System;
using System.Collections.Generic;

[Flags] enum Attrs : byte { None = 0, HasErrors = 1, Suppressed = 2, Checked = 4 }
enum Kind : short { A, B, C }

readonly struct Imm<T>
{
    public readonly T[]? Array;
    public Imm(T[]? a) { Array = a; }
    public int Length => Array?.Length ?? 0;
}

abstract class Node
{
    public Attrs Attributes;
    public readonly object Syntax;
    protected Node(object syntax) { Syntax = syntax; }
    public bool Suppressed => (Attributes & Attrs.Suppressed) != 0;
}

abstract class Expr : Node
{
    public readonly string? Type;
    public readonly Kind Kind;
    protected Expr(object syntax, string? type, Kind kind) : base(syntax) { Type = type; Kind = kind; }

    public Expr WithSuppression(bool s)
    {
        if (Suppressed == s) return this;
        var result = (Expr)MemberwiseClone();
        result.Attributes = s ? Attributes | Attrs.Suppressed : Attributes & ~Attrs.Suppressed;
        return result;
    }
}

sealed class FieldAccess : Expr
{
    public readonly Expr? Receiver;
    public readonly string Field;
    public readonly Imm<int> Constant;
    public readonly long Extra;
    public readonly bool IsNullable;
    public FieldAccess(object syntax, Expr? receiver, string field, Imm<int> constant, string? type) : base(syntax, type, Kind.B)
    {
        Receiver = receiver; Field = field; Constant = constant; Extra = 1L << 40; IsNullable = type != null;
    }
}

sealed class Local : Expr
{
    public readonly string Name;
    public Local(object syntax, string name, string? type) : base(syntax, type, Kind.A) { Name = name; }
}

static class Program
{
    static void Main()
    {
        var syntax = new object();
        var local = new Local(syntax, "n", "N");
        var access = new FieldAccess(new object(), local, "S", new Imm<int>(new[] { 1, 2, 3 }), "string");
        var nullRecv = new FieldAccess(syntax, null, "T", default, null);
        var all = new List<Expr>();
        for (int i = 0; i < 200; i++)
        {
            Expr e = i % 3 == 0 ? access : i % 3 == 1 ? nullRecv : local;
            var c = e.WithSuppression(true);
            var d = c.WithSuppression(false);
            var f = d.WithSuppression(true);
            all.Add(c); all.Add(f);
            if (c == e || d == c) throw new Exception("clone identity");
            if (!c.Suppressed || d.Suppressed || e.Suppressed) throw new Exception("flags");
        }
        int fieldAccesses = 0; long extra = 0; int lengths = 0; int nullTypes = 0;
        foreach (var e in all)
        {
            if (e is FieldAccess fa) { fieldAccesses++; extra += fa.Extra >> 40; lengths += fa.Constant.Length; if (fa.Type == null) nullTypes++; if (fa.Receiver is not null && fa.Receiver.Type != "N") throw new Exception("receiver"); }
            if (e.Syntax == null) throw new Exception("syntax");
        }
        Console.WriteLine(all.Count + " " + fieldAccesses + " " + extra + " " + lengths + " " + nullTypes);
        Console.WriteLine(ReferenceEquals(all[0].Syntax, access.Syntax) + " " + ReferenceEquals(all[2].Syntax, syntax) + " " + access.Suppressed + " " + all[1].Attributes);
        GC.Collect();
        Console.WriteLine(access.Field + access.Constant.Array![2] + local.Name);
    }
}
