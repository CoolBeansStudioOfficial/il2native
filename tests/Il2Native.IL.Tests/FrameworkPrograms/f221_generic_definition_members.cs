// The members of a generic definition (SPEC 3), found as the C# runtime binder finds them: a [RequiresUnreferencedCode] method asks a Type it cannot
// follow for all its members, takes the definition's by a name the code holds, and binds the instance's with the same metadata definition.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
static class Program
{
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("binder-like")] static void Main()
    {
        var l = new List<int> { 1 };
        Type t = (Environment.GetEnvironmentVariable("NOPE") ?? "") == "" ? l.GetType() : typeof(string);
        var d = t.GetGenericTypeDefinition();
        var adds = d.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Where(m => m.DeclaringType == d && m.Name == "Add").ToArray();
        Console.WriteLine(adds.Length + " " + adds[0] + " " + ((MethodInfo)adds[0]).GetParameters()[0].ParameterType.IsGenericParameter);
        var mi = (MethodInfo)adds[0];
        var inst = t.GetMethods().First(m => m.HasSameMetadataDefinitionAs(mi));
        inst.Invoke(l, [5]);
        Console.WriteLine(l.Count + " " + l[1]);
    }
}
