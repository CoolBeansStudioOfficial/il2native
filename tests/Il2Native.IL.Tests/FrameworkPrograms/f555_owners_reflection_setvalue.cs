// Shift 2's uniqueness (2.3 rule 5): FieldInfo.SetValue can store any object into any field the program has, so with it
// reached every field key is Shared; the field read back holds what reflection stored, the object another field holds.
// owners: shared Target.Tag, Target.Other
using System;
using System.Reflection;

sealed class Tag { public string S; public Tag(string s) { S = s; } }
sealed class Target { public Tag? Tag; public Tag? Other; }

static class Program
{
    static void Main()
    {
        var t = new Target { Other = new Tag("other") };
        t.Tag = new Tag("first");
        typeof(Target).GetField("Tag")!.SetValue(t, t.Other);
        t.Other!.S = "changed";
        Console.WriteLine(t.Tag!.S + " " + (ReferenceEquals(t.Tag, t.Other) ? "same" : "different"));
    }
}
