using System; using System.Collections.Generic;
class MyEx : Exception { public int Code; public MyEx(int c) : base("my" + c) { Code = c; } }
static class F {
    static int depth;
    static bool Log(string s) { Console.WriteLine(s); return false; }
    static void Thrower(int c) { if (c > 0) throw new MyEx(c); throw new ArgumentException("arg"); }
    static string Run(int c) {
        try { try { Thrower(c); return "no"; } catch (MyEx e) when (Log("f1") || e.Code > 5) { return "big"; } finally { depth++; } }
        catch (MyEx e) when (e.Code == 3) { return "three"; }
        catch (Exception e) when (e is ArgumentException || e is MyEx) { return e.GetType().Name; }
    }
    static void Main() { Console.WriteLine(Run(7) + Run(3) + Run(1) + Run(0) + depth); try { try { throw new Exception("a"); } finally { Console.WriteLine("fin"); } } catch (Exception e) when (e.Message == "a") { Console.WriteLine("caught"); } }
}
