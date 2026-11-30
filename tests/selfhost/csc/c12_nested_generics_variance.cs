using System; using System.Collections.Generic; using System.Linq;
interface IProducer<out T> { T Get(); } interface IConsumer<in T> { void Put(T t); }
class Animal { public virtual string Name => "animal"; } class Dog : Animal { public override string Name => "dog"; }
class Box<T> : IProducer<T>, IConsumer<T> { T v = default!; public T Get() => v; public void Put(T t) { v = t; } }
class Tree<T> where T : IComparable<T> { class N { public T V = default!; public N? L, R; } N? root; public void Add(T v) { root = Ins(root, v); } N Ins(N? n, T v) { if (n == null) return new N { V = v }; if (v.CompareTo(n.V) < 0) n.L = Ins(n.L, v); else n.R = Ins(n.R, v); return n; }
  public IEnumerable<T> InOrder() { return Walk(root); } IEnumerable<T> Walk(N? n) { if (n == null) yield break; foreach (var x in Walk(n.L)) yield return x; yield return n.V; foreach (var x in Walk(n.R)) yield return x; } }
class V { static void Main() { IProducer<Animal> p = new Box<Dog>(); ((Box<Dog>)p).Put(new Dog()); IConsumer<Dog> c = new Box<Animal>(); c.Put(new Dog()); Console.WriteLine(p.Get().Name);
  var t = new Tree<string>(); foreach (var s in "the quick brown fox".Split(' ')) t.Add(s); Console.WriteLine(string.Join(",", t.InOrder()));
  Dictionary<string, List<Dictionary<int, HashSet<char>>>> deep = new(); deep["a"] = new() { new() { [1] = new() { 'x' } } }; Console.WriteLine(deep["a"][0][1].Count); } }
