// Reflection over the open generic method definitions of a static class (what Queryable's EnumerableRewriter does with Enumerable): GetMethods reports, for each overload, whether it is
// a generic method definition, its generic arguments (counts and names) and its parameters (counts, names and types), as .NET does.
using System;
using System.Linq;
using System.Reflection;

static class Program
{
    static string Describe(MethodInfo m)
    {
        var ps = m.GetParameters();
        return m.Name + " def=" + m.IsGenericMethodDefinition + " generic=" + m.IsGenericMethod + " targs=" + m.GetGenericArguments().Length + "(" + string.Join(",", m.GetGenericArguments().Select(a => a.Name)) + ")"
            + " params=" + ps.Length + "(" + string.Join(",", ps.Select(p => p.Name + ":" + p.ParameterType.Name + (p.ParameterType.IsGenericType ? "<" + p.ParameterType.GetGenericArguments().Length + ">" : ""))) + ")"
            + " ret=" + m.ReturnType.Name + " static=" + m.IsStatic;
    }

    static void Main()
    {
        var methods = typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static);
        foreach (var name in new[] { "Where", "Select", "ThenBy", "OrderBy", "GroupBy", "Max", "Join", "First", "Count", "Sum", "Zip", "ToDictionary" })
        {
            var group = methods.Where(m => m.Name == name).Select(Describe).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Console.WriteLine(name + " " + group.Length);
            foreach (var d in group) Console.WriteLine("  " + d);
        }
        // a definition made over types: the instance's own arguments and parameter types
        var where = methods.First(m => m.Name == "Where" && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2);
        var made = where.MakeGenericMethod(typeof(string));
        Console.WriteLine(Describe(made));
        Console.WriteLine(made.GetGenericMethodDefinition() == where);
    }
}
