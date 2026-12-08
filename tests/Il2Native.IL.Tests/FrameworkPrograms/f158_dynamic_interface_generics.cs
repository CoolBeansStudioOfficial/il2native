// IDynamicInterfaceCastable, stage 3: generic methods and generic interfaces through the fallback. A generic virtual method
// (Pick<T>) reaches the default method of the implementation interface instantiated as the call; IAdder<int> and IAdder<long>
// each get their own implementation interface (one of them a generic interface instantiated over long).
using System;
using System.Runtime.InteropServices;

interface IGreeter
{
    int Greet(int v);
    T Pick<T>(T first, T second);
}
interface IAdder<T> { T Add(T left, T right); }

[DynamicInterfaceCastableImplementation]
interface IGreeterImpl : IGreeter
{
    int IGreeter.Greet(int v) => ((Proxy)(object)this).Seed + v;
    T IGreeter.Pick<T>(T first, T second) => ((Proxy)(object)this).Seed % 2 == 0 ? first : second;
}
[DynamicInterfaceCastableImplementation]
interface IIntAdderImpl : IAdder<int> { int IAdder<int>.Add(int left, int right) => left + right + ((Proxy)(object)this).Seed; }
[DynamicInterfaceCastableImplementation]
interface IAdderImpl<T> : IAdder<T> { T IAdder<T>.Add(T left, T right) => left; }

sealed class Proxy : IDynamicInterfaceCastable
{
    public int Seed;
    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented) => true;
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType)
    {
        if (interfaceType.Equals(typeof(IGreeter).TypeHandle)) return typeof(IGreeterImpl).TypeHandle;
        if (interfaceType.Equals(typeof(IAdder<int>).TypeHandle)) return typeof(IIntAdderImpl).TypeHandle;
        if (interfaceType.Equals(typeof(IAdder<long>).TypeHandle)) return typeof(IAdderImpl<long>).TypeHandle;
        return default;
    }
}

static class Program
{
    static void Show(string what, Func<object?> f)
    {
        try { Console.WriteLine(what + ": " + f()); }
        catch (Exception e) { Console.WriteLine(what + " threw " + e.GetType().Name + " " + e.Message); }
    }

    static void Main()
    {
        var even = (object)new Proxy { Seed = 10 };
        var odd = (object)new Proxy { Seed = 11 };
        Show("pick int even", () => ((IGreeter)even).Pick(1, 2));
        Show("pick int odd", () => ((IGreeter)odd).Pick(1, 2));
        Show("pick string", () => ((IGreeter)even).Pick("first", "second"));
        Show("pick object", () => ((IGreeter)odd).Pick<object>("a", 5));
        Show("add int", () => ((IAdder<int>)even).Add(3, 2));
        Show("add long", () => (int)((IAdder<long>)even).Add(7, 9));
        Show("add string", () => ((IAdder<string>)even).Add("a", "b"));
    }
}
