// A generic virtual method called on a type the program constructs only later, through a chain of calls (docs/design/SHIFT-6.md
// 2.3, 6.5: GvmUseNode's implementations over the types constructed so far, found again as the set grows). As .NET.
using System;

abstract class Visitor
{
    public abstract string Visit<T>(T value);
    public virtual string Pair<A, B>(A a, B b) => "base pair " + typeof(A).Name + "," + typeof(B).Name;
}
class Late : Visitor
{
    public override string Visit<T>(T value) => "late " + typeof(T).Name + " " + value;
    public override string Pair<A, B>(A a, B b) => "late pair " + a + "," + b;
}
class Later : Late
{
    public override string Visit<T>(T value) => "later " + typeof(T).Name + " " + value;
}
class NeverMade : Visitor
{
    public override string Visit<T>(T value) => "never made";
}

interface IShow { string Show<T>(T x); }
class Shower : IShow { public string Show<T>(T x) => "show " + typeof(T).Name + " " + x; }

static class Chain
{
    static Visitor? s_made;
    public static Visitor Get(int depth) => depth == 0 ? Make() : Get(depth - 1);
    static Visitor Make() => s_made ??= new Late();
    public static Visitor Other() => new Later();
}

static class Program
{
    static string Use(Visitor v) => v.Visit(42) + " | " + v.Visit("text") + " | " + v.Pair(1, 2.5);
    static string UseShow(IShow s) => s.Show('c');

    static void Main()
    {
        Console.WriteLine(Use(Chain.Get(3)));
        Console.WriteLine(Use(Chain.Other()));
        Console.WriteLine(UseShow(new Shower()));
    }
}
