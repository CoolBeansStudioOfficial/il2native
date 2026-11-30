using System; using System.Collections.Generic;
class Bus { public event Action<string>? Msg; public event EventHandler<int>? Num; public void Fire(string s, int n) { Msg?.Invoke(s); Num?.Invoke(this, n); } }
delegate int Op(int a, int b);
class D { static int Sum(int a, int b) => a + b;
  static Func<int, int> Counter() { int c = 0; return x => c += x; }
  static void Main() { var bus = new Bus(); var log = new List<string>(); bus.Msg += s => log.Add("1" + s); bus.Msg += log.Add; bus.Num += (o, n) => log.Add("n" + n); bus.Fire("hi", 4);
    Op op = Sum; op += (a, b) => a * b; Console.WriteLine(op(3, 4) + op.GetInvocationList().Length + string.Join(",", log));
    var c = Counter(); c(2); Console.WriteLine(c(3)); Func<int, Func<int, Func<int, int>>> cur = a => b => d => a * b + d; Console.WriteLine(cur(2)(3)(4));
    var fs = new List<Func<int>>(); for (int i = 0; i < 3; i++) { int j = i; fs.Add(() => j * j); } foreach (var f in fs) Console.Write(f());
    Action<int> rec = null!; rec = n => { if (n > 0) { Console.Write(n); rec(n - 1); } }; rec(3); } }
