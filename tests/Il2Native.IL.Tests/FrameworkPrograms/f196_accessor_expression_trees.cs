// The C# compiler's expression trees name a property by its accessor (Expression.Property(expression, getter)), which finds the property from the accessor:
// the property is kept with the accessor the program takes the handle of. RuntimeHelpers.PrepareMethod rejects an uninitialized handle naming "method".
using System;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

class Box { public int Value { get; set; } public static string Name { get; } = "box"; }

static class Program
{
    static void Main()
    {
        Expression<Func<string, int>> length = s => s.Length;
        Console.WriteLine(length + " " + length.Compile()("four"));
        Expression<Func<Box, int>> value = b => b.Value;
        Console.WriteLine(value + " " + value.Compile()(new Box { Value = 7 }));
        Expression<Func<string>> name = () => Box.Name;
        Console.WriteLine(name + " " + name.Compile()());
        Console.WriteLine(Queryable.GroupBy(Array.Empty<string>().AsQueryable(), s => s.Length).Expression is MethodCallExpression { Method.Name: "GroupBy" });
        try { RuntimeHelpers.PrepareMethod(default); }
        catch (ArgumentException e) { Console.WriteLine(e.ParamName + " " + e.Message); }
    }
}
