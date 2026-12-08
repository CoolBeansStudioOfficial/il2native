// Program facts (Reach/RoundFacts.cs): a class instance field's value is its default (every object starts zeroed) met
// with every store reached. A field only some objects get a store to is 0 or that value, not the value.
// IL2NATIVE_FIELD_VALUES_BREAK=1 (the rule broken: the stores alone, without the default) folds the field to its one
// stored constant, so the objects never written read it too: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

sealed class Box { public int Tag; public string? Name; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Box Make(int i)
    {
        var b = new Box();
        if (i % 2 == 1) { b.Tag = 7; b.Name = "odd"; }
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Show(Box b) => (b.Tag == 7 ? "seven" : b.Tag == 0 ? "zero" : "other") + "/" + (b.Name == null ? "unnamed" : b.Name);

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(i + " " + Show(Make(i + args.Length)));
    }
}
