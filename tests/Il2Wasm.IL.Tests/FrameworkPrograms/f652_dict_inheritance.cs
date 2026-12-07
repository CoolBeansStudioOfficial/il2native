// Generic dictionaries through inheritance: a made Derived<T> runs Base<T>'s shared methods (the lookups of the base's
// layout, answered for the derived instance's arguments as the base sees them) and its own, alternating with a made
// instance of the base's other derived class.
using System;
using System.Collections.Generic;

public interface IBase { string BaseName(); string Who(); bool IsMine(object o); }
public interface IOwn { string Own(); }
public abstract class Base<T> : IBase where T : class
{
    public string BaseName() => "base " + typeof(T).Name + " " + new T[0].GetType().Name;
    public virtual string Who() => "Base<" + typeof(T).Name + ">";
    public bool IsMine(object o) => o is T;
}
public class Derived<T> : Base<T>, IOwn where T : class
{
    public string Own() => "own " + typeof(Derived<T>).Name + " " + typeof(T).Name;
    public override string Who() => "Derived<" + typeof(T).Name + "> over " + base.Who();
}
public class Other<T> : Base<T>, IOwn where T : class
{
    public string Own() => "other " + typeof(List<T>).Name;
}
public sealed class Apple { }
public sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        foreach (var name in new[] { "Apple", "Pear", "Apple" })
        {
            var t = Type.GetType(name)!;
            var d = Activator.CreateInstance(typeof(Derived<>).MakeGenericType(t))!;
            Console.WriteLine(((IBase)d).BaseName() + " | " + ((IOwn)d).Own() + " | " + ((IBase)d).Who() + " | " + ((IBase)d).IsMine(new Apple()));
            var w = Activator.CreateInstance(typeof(Other<>).MakeGenericType(t))!;
            Console.WriteLine(((IBase)w).BaseName() + " | " + ((IOwn)w).Own() + " | " + ((IBase)w).Who() + " | " + ((IBase)w).IsMine(new Apple()) + " " + ((IBase)w).IsMine(new Pear()));
        }
    }
}
