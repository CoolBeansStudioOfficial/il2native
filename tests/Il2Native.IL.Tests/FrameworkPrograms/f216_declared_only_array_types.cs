// An array type the program only names (typeof(Place[]), no code makes, casts or indexes one): Type.MakeArrayType of its element is that type, and an array of it made by reflection
// (Array.CreateInstance, Activator.CreateInstance with a length) is a real array: held, filled and read through System.Array, copied, cloned, let go of (checked mode finds a use of
// freed memory).
using System;

sealed class Place { public string Name; public Place(string n) { Name = n; } }

static class Program
{
    static void Main()
    {
        Type declared = typeof(Place[]);
        foreach (var name in new[] { "Place" })
        {
            Type e = Type.GetType(name)!;
            Type at = e.MakeArrayType();
            Console.WriteLine((at == declared) + " " + at.Name + " " + at.IsArray + " " + (at.GetElementType() == e));
            var made = Array.CreateInstance(e, 3);
            Console.WriteLine((made.GetType() == at) + " " + made.Length);
            made.SetValue(new Place("a"), 0);
            made.SetValue(new Place("b"), 2);
            var activated = (Array)Activator.CreateInstance(at, 4)!;
            Console.WriteLine(activated.Length + " " + (activated.GetType() == at));
            Console.WriteLine(((Place)made.GetValue(0)!).Name + " " + (made.GetValue(1) == null) + " " + ((Place)made.GetValue(2)!).Name);
            Array.Copy(made, activated, 3);
            Console.WriteLine(((Place)activated.GetValue(2)!).Name + " " + activated.GetValue(1));
            var clone = (Array)made.Clone();
            Console.WriteLine(clone.Length + " " + (clone.GetType() == at) + " " + ((Place)clone.GetValue(0)!).Name);
        }
    }
}
