// keep-metadata: f85_keep_assembly
// An assembly kept whole (SPEC 4.3): every type of it is found by Assembly.GetTypes, GetType and GetTypes sees their members,
// the types never named by the program too.
using System;
using System.Linq;
using System.Reflection;

namespace Kept
{
    public class Alpha { public int A = 1; public int Get() => A; }
    public class Beta : Alpha { public string B = "b"; }
    public interface IGamma { int Gamma(); }
    public struct Delta { public int D; }
    public enum Epsilon { One = 1, Two }
    public static class Zeta { public static string Hello() => "hello"; }
}

static class Program
{
    static void Main()
    {
        var types = typeof(Program).Assembly.GetTypes().Where(t => t.Namespace == "Kept").OrderBy(t => t.FullName, StringComparer.Ordinal).ToArray();
        foreach (var t in types)
            Console.WriteLine(t.FullName + " " + t.IsValueType + " " + t.IsInterface + " fields=" + string.Join(",", t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Select(f => f.Name)) + " methods=" + string.Join(",", t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name).OrderBy(x => x, StringComparer.Ordinal)));
        var beta = Activator.CreateInstance(types.First(t => t.Name == "Beta"))!;
        Console.WriteLine(beta.GetType().GetMethod("Get")!.Invoke(beta, null));
        Console.WriteLine(types.First(t => t.Name == "Zeta").GetMethod("Hello")!.Invoke(null, null));
    }
}
