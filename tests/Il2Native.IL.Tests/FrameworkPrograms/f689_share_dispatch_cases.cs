// A dispatch stub has one case per class of identical implementations (docs/design/SHIFT-4.md 3.1, IDispatchCases, piece D): the
// exact instances of a generic type over reference types whose method's code names nothing of its own type (an enumerator's
// Dispose, a holder's Name) are one test over all their type ids. Calls through interfaces and virtual slots on class and
// boxed struct receivers of many such instances, and the one implementation that differs, each reach their own method.
using System;
using System.Collections;
using System.Collections.Generic;

public sealed class A { } public sealed class B { } public sealed class C { }
public interface INamed { string Name(); int Size(); }
public class Holder<T> : INamed where T : class { public T Item; public virtual string Name() => "holder"; public int Size() => Item == null ? 0 : 1; }
public sealed class Special<T> : Holder<T> where T : class { public override string Name() => "special " + typeof(T).Name; }
public struct Wrap<T> : INamed, IDisposable where T : class { public T Item; public string Name() => "wrap"; public int Size() => Item == null ? 0 : 2; public void Dispose() => Program.Disposed++; }

static class Program
{
    public static int Disposed;
    static void Main()
    {
        var all = new List<INamed> { new Holder<A> { Item = new A() }, new Holder<B>(), new Holder<C> { Item = new C() }, new Special<B> { Item = new B() },
            new Wrap<A> { Item = new A() }, new Wrap<B>(), new Wrap<C> { Item = new C() }, new Holder<string> { Item = "s" } };
        foreach (var n in all) Console.WriteLine(n.Name() + " " + n.Size());
        var disposables = new List<IDisposable> { new Wrap<A>(), new Wrap<B>(), new Wrap<C>(), new List<A>().GetEnumerator(), new List<B>().GetEnumerator(), new HashSet<C>().GetEnumerator() };
        foreach (var d in disposables) d.Dispose();
        Console.WriteLine("disposed " + Disposed);
        IEnumerable[] seqs = { new List<A> { new A() }, new List<B> { new B(), new B() }, new Queue<C>(new[] { new C() }), new Stack<string>(new[] { "x", "y", "z" }) };
        foreach (var s in seqs) { int c = 0; var e = s.GetEnumerator(); while (e.MoveNext()) c++; (e as IDisposable)?.Dispose(); Console.WriteLine(s.GetType().Name + " " + c); }
    }
}
