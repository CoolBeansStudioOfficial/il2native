using System; using System.Collections.Generic;
interface ILog { void Log(string s); void LogAll(params string[] ss) { foreach (var s in ss) Log(s); } static ILog Null => new NullLog(); static int Count; private static void Bump() => Count++; static void Hit() => Bump(); }
class NullLog : ILog { public void Log(string s) { } }
interface IA { string Who() => "A"; } interface IB : IA { string IA.Who() => "B"; } class C : IB { } class C2 : IA { public string Who() => "C2"; }
interface IMath<T> where T : IMath<T> { static abstract T Zero { get; } static abstract T operator +(T a, T b); static T Sum(IEnumerable<T> xs) { var t = T.Zero; foreach (var x in xs) t += x; return t; } }
readonly record struct M(int V) : IMath<M> { public static M Zero => new(0); public static M operator +(M a, M b) => new(a.V + b.V); }
class I { static void Main() { ILog.Hit(); ILog.Null.LogAll("a", "b"); Console.WriteLine(((IA)new C()).Who() + ((IA)new C2()).Who() + IMath<M>.Sum(new[] { new M(1), new M(2) }) + ILog.Count); } }
