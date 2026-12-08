// expect: (compile failed) [ImmortalInstances] [t686s_immortal_instances_subclass]Derived derives from the marked class [t686s_immortal_instances_subclass]Base: a marked class can have no subclass
// B13's proof (Memory/ImmortalInstances.cs) and a subclass of a marked class: the mark is the exact class's and the proof checks only
// marked classes' constructions, so a Derived would be made mortal while a value the type sets know only as "some Base" read as an
// immortal instance (no count, no group, no share). The build fails and names the subclass (design-lead-5 192109).
using System;

namespace Il2Native.Runtime
{
    [AttributeUsage(AttributeTargets.Class)]
    sealed class ImmortalInstancesAttribute : Attribute { }
}

[Il2Native.Runtime.ImmortalInstances]
class Base
{
    public int Value;
}

sealed class Derived : Base { }

static class Program
{
    static Base Pick(bool d) => d ? new Derived { Value = 2 } : null!;

    static void Main()
    {
        var b = Pick(Environment.TickCount != 0);
        Console.WriteLine(b?.Value);
    }
}
