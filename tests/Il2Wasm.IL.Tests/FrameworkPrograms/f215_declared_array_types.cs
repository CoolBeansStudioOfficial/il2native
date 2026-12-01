// An array type the program names (typeof(Place[])) and makes no arrays of: Type.MakeArrayType of its element is that very type (one type, one id), and arrays of it can be made
// (Array.CreateInstance, Activator.CreateInstance with a length), held, filled, copied, cloned and let go of (checked mode: no use of freed memory).
using System;
using System.Collections.Generic;

sealed class Place { public string Name; public Place(string n) { Name = n; } }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(typeof(Place[]));
        foreach (var name in new[] { "Place" })
        {
            Type e = Type.GetType(name)!;
            Type at = e.MakeArrayType();
            Console.WriteLine((at == typeof(Place[])) + " " + at.Name + " " + at.IsArray + " " + (at.GetElementType() == e));
            var made = Array.CreateInstance(e, 3);
            Console.WriteLine((made.GetType() == at) + " " + made.Length + " " + (made is Place[]));
            made.SetValue(new Place("a"), 0);
            made.SetValue(new Place("b"), 2);
            var activated = (Array)Activator.CreateInstance(at, 4)!;
            Console.WriteLine(activated.Length + " " + (activated.GetType() == at));
            var places = (Place[])made;
            Console.WriteLine(places[0].Name + " " + (places[1] == null) + " " + places[2].Name);
            var clone = (Place[])places.Clone();
            Array.Copy(places, activated, 3);
            Console.WriteLine(clone.Length + " " + ((Place[])activated)[2].Name);
            Array.Resize(ref places, 5);
            Console.WriteLine(places.Length + " " + places[2].Name);
        }
    }
}
