// expect: (compile failed) [ImmortalInstances] [t686n_immortal_instances_refused]Program.Main() makes a [t686n_immortal_instances_refused]Mortal that is not made immortal: the first statement after it is StFld [t686n_immortal_instances_refused]Mortal.Value, not Mem.StoreI32(Rt.AddressOf(it), -1), nor is it given to a [MakesImmortal] method
// The negative case of the immortal-instance proof (Memory/ImmortalInstances.cs): a class marked [ImmortalInstances] (the program declares its own
// attribute of that name, which the compiler matches by name) whose object is made without the -1 store, neither through a
// [MakesImmortal] method nor by its own Mem.StoreI32: the build fails and names the site.
using System;

namespace Il2Native.Runtime
{
    [AttributeUsage(AttributeTargets.Class)]
    sealed class ImmortalInstancesAttribute : Attribute { }
}

[Il2Native.Runtime.ImmortalInstances]
sealed class Mortal
{
    public int Value;
}

static class Program
{
    static void Main()
    {
        var m = new Mortal { Value = 42 };
        Console.WriteLine(m.Value);
    }
}
