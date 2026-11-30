using System; using System.Collections.Generic;
interface I<T> { T Get(); }
class A : I<string> { public string Get() => "a"; }
static class Ext { public static string Twice(this string s) => s + s; }
static class P { static string Show<T>(I<T> i) => i.Get()?.ToString(); static int Main() { Console.WriteLine(Show(new A()).Twice()); object o = 5; if (o is int n && n > 3) Console.WriteLine("big"); return 0; } }
