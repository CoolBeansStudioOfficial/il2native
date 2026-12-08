// Dispatch through variant interfaces (Lower/DispatchIndex.cs): a slot's candidates are the constructed types whose base types'
// or interfaces' definitions include the slot owner's, so a class implementing IMaker<string> is a candidate of IMaker<object>'s
// slot (covariance), and IEater<object>'s implementation answers IEater<string> (contravariance); arrays reach IList<object>
// through their interfaces' definitions (ArrayDefs). Two instantiations of one interface the same class does and does not cast
// to are both asked (the cast memo is a function of both types, not of their definitions).
// IL2NATIVE_DISPATCH_INDEX_BREAK=1 (an interface's definition left out of a class's), IL2NATIVE_ARRAY_DEFS_BREAK=1 (an array's
// interfaces left out) and IL2NATIVE_CAST_MEMO_BREAK=1 (the memo keyed by the definitions) each lose an implementation.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

interface IMaker<out T> { T Make(); }
interface IEater<in T> { string Eat(T x); }
sealed class StrMaker : IMaker<string> { public string Make() => "made"; }
sealed class IntMaker : IMaker<int> { public int Make() => 42; }
sealed class Maker<T>(T v) : IMaker<T> { public T Make() => v; }
sealed class ObjEater : IEater<object> { public string Eat(object x) => "ate " + x; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static object MakeAny(IMaker<object> m) => m.Make();
    [MethodImpl(MethodImplOptions.NoInlining)] static string EatStr(IEater<string> e, string s) => e.Eat(s);
    [MethodImpl(MethodImplOptions.NoInlining)] static int MakeInt(IMaker<int> m) => m.Make();
    [MethodImpl(MethodImplOptions.NoInlining)] static object First(IList<object> l) => l[0];
    [MethodImpl(MethodImplOptions.NoInlining)] static int Count(IReadOnlyCollection<object> l) => l.Count;
    [MethodImpl(MethodImplOptions.NoInlining)] static object Pick(object o) => o;

    static int Main()
    {
        Console.WriteLine(MakeAny(new StrMaker()));
        Console.WriteLine(MakeInt(new IntMaker()));
        Console.WriteLine(EatStr(new ObjEater(), "s"));
        Console.WriteLine(Pick(new StrMaker()) is IMaker<object>);
        Console.WriteLine(Pick(new IntMaker()) is IMaker<object>);
        Console.WriteLine(MakeInt(new Maker<int>(7)) + " " + MakeAny(new Maker<string>("seven")));
        IMaker<int> mi = new Maker<int>(8);
        Console.WriteLine(mi.Make() + " " + ((IMaker<object>)new Maker<string>("eight")).Make());
        var words = new[] { "w0", "w1" };
        Console.WriteLine(First(words) + " " + Count(words));
        return 0;
    }
}
