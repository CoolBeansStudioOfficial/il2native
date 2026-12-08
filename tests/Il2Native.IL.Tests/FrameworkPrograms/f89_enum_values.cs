// Enum.GetValues(Type) over a Type the program does not name (ILLink's Enum_GetValues: the array type of each enum it can be), GetNames, and
// GetValuesAsUnderlyingType.
using System;
using System.Linq;
abstract class Root { public int R = 1; public string Name = "root"; }
class Leaf : Root { public int L = 2; }
enum Color { Red, Green = 5 }
enum Size : byte { S = 1, L = 3 }
static class Program
{
    static void Main(string[] args)
    {
        // Type.BaseType: the base of a type the program names (ILLink's Type_get_BaseType): Root is never constructed or named
        var bt = typeof(Leaf).BaseType!;
        Console.WriteLine(bt.Name + " " + string.Join(",", bt.GetFields().Select(f => f.Name)));
        Console.WriteLine(typeof(Leaf).BaseType!.BaseType == typeof(object));
        Type[] ts = { typeof(Color), typeof(Size) };
        var t = ts[args.Length];
        var vals = Enum.GetValues(t);
        Console.WriteLine(vals.GetType() + " " + vals.Length + " " + string.Join(",", vals.Cast<object>()));
        Console.WriteLine(string.Join(",", Enum.GetNames(ts[1])));
        Console.WriteLine(Enum.GetValues(typeof(Color)).GetType());
        Console.WriteLine(string.Join(",", Enum.GetValuesAsUnderlyingType(ts[1]).Cast<object>()));
    }
}
