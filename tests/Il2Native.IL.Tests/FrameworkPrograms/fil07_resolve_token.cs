// Module.ResolveMethod, ResolveField and ResolveMember by metadata token on the program's module, as Roslyn's
// LocalStateTracing tests resolve the method ids their instrumentation passes (Lower/Runtime2.cs MemberTokens: once the
// program resolves a token, every method, constructor and field of its assembly is listed by token; IL2NATIVE_NO_MEMBER_TOKENS
// leaves the table empty and every resolve throws). A token of another table and a row that is not there throw as in .NET.
// Nothing here asks a type for its members (no GetMethod), as in Roslyn's tests: the table alone makes the records.
// IL2NATIVE_MEMBER_TOKENS_BREAK=1 (each entry names the next one's token) resolves to the wrong members.
using System;
using System.Linq;
using System.Reflection;

class Shape
{
    public int Sides;
    public static string Kind = "polygon";
    public Shape(int sides) { Sides = sides; }
    public int Twice(int x, int y) => (x + y) * Sides;
    public override string ToString() => "Shape " + Sides;
}

static class P
{
    static int s_counter;

    static int Id(Func<int, int> f) => f(s_counter++);

    static void Main()
    {
        var module = typeof(P).Assembly.Modules.Single();
        MethodInfo? twice = null;
        FieldInfo? sidesField = null;
        for (int i = 1; ; i++)
        {
            MethodBase m;
            try { m = module.ResolveMethod(0x06000000 + i); }
            catch (ArgumentOutOfRangeException) { Console.WriteLine($"method row {i}: out of range"); break; }
            if (m.Name == "Twice") twice = (MethodInfo)m;
            var ps = string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name));
            Console.WriteLine($"method row {i}: {m.DeclaringType!.FullName}.{m.Name}({ps}) {(m is ConstructorInfo ? "ctor" : "method")} {m.IsStatic}");
        }
        for (int i = 1; ; i++)
        {
            FieldInfo f;
            try { f = module.ResolveField(0x04000000 + i); }
            catch (ArgumentOutOfRangeException) { Console.WriteLine($"field row {i}: out of range"); break; }
            if (f.Name == "Sides") sidesField = f;
            Console.WriteLine($"field row {i}: {f.DeclaringType!.FullName}.{f.Name} {f.FieldType.Name} {f.IsStatic}");
        }
        var again = (MethodInfo)module.ResolveMember(twice!.MetadataToken)!;
        Console.WriteLine($"member: {again.Name} same {again == twice} gives {again.Invoke(new Shape(3), [1, 2])}");
        var sides = (FieldInfo)module.ResolveMember(sidesField!.MetadataToken)!;
        Console.WriteLine($"member: {sides.Name} = {sides.GetValue(new Shape(5))}");
        try { module.ResolveMethod(sidesField.MetadataToken); }
        catch (ArgumentException e) { Console.WriteLine("field token as a method: " + e.GetType().Name); }
        Console.WriteLine(Id(x => x + 40));
    }
}
