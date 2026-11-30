// The service type is built at run time from strings (a configuration that names the interface and the argument): no instance of IRepo<X> is named
// anywhere in the code, so only code made for any reference argument (NativeAOT's shared canonical code) can answer MakeGenericType here.
using System;
using System.Collections.Generic;

interface IRepo<T> { string Describe(); }
sealed class Repo<T> : IRepo<T> where T : class
{
    public readonly List<T> Items = new();
    public string Describe() => typeof(T).Name + " repo with " + Items.Count + " items, " + (default(T) == null ? "null default" : "other");
    public T Make() => (T)Activator.CreateInstance(typeof(T))!;
    public bool Is(object o) => o is T;
}
sealed class Customer { }
sealed class Invoice { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Customer), typeof(Invoice) });
        foreach (var arg in new[] { "Customer", "Invoice" })
        {
            Type open = typeof(Repo<>);
            Type argument = Type.GetType(arg)!;
            Type closed = open.MakeGenericType(argument);
            object repo = Activator.CreateInstance(closed)!;
            Console.WriteLine(closed.Name + " " + closed.GetGenericArguments()[0].Name + " " + (repo is IRepo<Customer>) + " " + repo.GetType().GetInterfaces().Length);
            var made = closed.GetMethod("Make")!.Invoke(repo, null)!;
            Console.WriteLine(made.GetType().Name + " " + closed.GetMethod("Is")!.Invoke(repo, new[] { made }) + " " + closed.GetMethod("Describe")!.Invoke(repo, null));
        }
    }
}
