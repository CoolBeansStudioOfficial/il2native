// A delegate type's members as .NET lists them: Invoke, BeginInvoke and EndInvoke (the runtime's; calling the last two
// throws PlatformNotSupportedException) after its constructor (Roslyn's CodeGenClosureLambdaTests.OrderOfDelegateMembers).
using System;
using System.Reflection;

delegate int D(string s, ref int n);

static class P
{
    static void Main()
    {
        foreach (var c in typeof(D).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)) Console.WriteLine(c);
        foreach (var m in typeof(D).GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)) Console.WriteLine(m);
        D d = (string s, ref int n) => s.Length + n;
        var begin = typeof(D).GetMethod("BeginInvoke")!;
        try { begin.Invoke(d, ["abc", 1, null, null]); }
        catch (TargetInvocationException e) { Console.WriteLine("BeginInvoke: " + e.InnerException!.GetType().Name); }
        int k = 2;
        Console.WriteLine(d("ab", ref k));
    }
}
