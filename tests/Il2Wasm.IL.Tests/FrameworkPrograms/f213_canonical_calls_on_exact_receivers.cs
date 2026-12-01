// Shared generic code calls interface methods of generic interfaces (ICollection<T>.Count, IEnumerable<T>.GetEnumerator) on objects of exact types the program makes itself (a Person[], a List<Person>,
// a HashSet<Person>, a program class): the call site is the canonical slot (ICollection<__Canon>.Count) and its dispatch finds the exact type's implementation.
using System;
using System.Collections.Generic;
using System.Linq;

sealed class Person { public string Name; public Person(string n) { Name = n; } }
sealed class Bag<T> : ICollection<T>
{
    readonly List<T> _items = new();
    public int Count => _items.Count;
    public bool IsReadOnly => false;
    public void Add(T item) => _items.Add(item);
    public void Clear() => _items.Clear();
    public bool Contains(T item) => _items.Contains(item);
    public void CopyTo(T[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
    public bool Remove(T item) => _items.Remove(item);
    public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

sealed class Summer<T> where T : class
{
    public int Count(ICollection<T> c) => c.Count;
    public int Sum(IEnumerable<T> e, Func<T, int> f) { int s = 0; foreach (var x in e) s += f(x); return s; }
    public bool Has(ICollection<T> c, T item) => c.Contains(item);
    public T[] Copy(ICollection<T> c) { var a = new T[c.Count]; c.CopyTo(a, 0); return a; }
}

static class Program
{
    static void Main()
    {
        var ann = new Person("Ann"); var bob = new Person("Bob");
        var array = new[] { ann, bob };
        var list = new List<Person> { ann, bob, ann };
        var set = new HashSet<Person> { ann, bob };
        var bag = new Bag<Person>(); bag.Add(bob);
        GC.KeepAlive(new Type[] { typeof(Person) });
        foreach (var name in new[] { "Person" })
        {
            var summer = Activator.CreateInstance(typeof(Summer<>).MakeGenericType(Type.GetType(name)!))!;
            var t = summer.GetType();
            Console.WriteLine(t.GetMethod("Count")!.Invoke(summer, new object[] { array }) + " " + t.GetMethod("Count")!.Invoke(summer, new object[] { list }) + " " + t.GetMethod("Count")!.Invoke(summer, new object[] { set })
                + " " + t.GetMethod("Count")!.Invoke(summer, new object[] { bag }));
            Func<Person, int> len = p => p.Name.Length;
            Console.WriteLine(t.GetMethod("Sum")!.Invoke(summer, new object[] { array, len }) + " " + t.GetMethod("Sum")!.Invoke(summer, new object[] { list, len }) + " " + t.GetMethod("Sum")!.Invoke(summer, new object[] { bag, len }));
            Console.WriteLine(t.GetMethod("Has")!.Invoke(summer, new object[] { array, bob }) + " " + t.GetMethod("Has")!.Invoke(summer, new object[] { list, bob }) + " " + t.GetMethod("Has")!.Invoke(summer, new object[] { bag, ann }));
            Console.WriteLine(((Person[])t.GetMethod("Copy")!.Invoke(summer, new object[] { list })!).Length + " " + ((Person[])t.GetMethod("Copy")!.Invoke(summer, new object[] { bag })!)[0].Name);
        }
    }
}
