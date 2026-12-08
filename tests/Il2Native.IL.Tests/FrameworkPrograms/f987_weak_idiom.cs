// The weak-target idiom (Memory/Idioms.cs): a fresh object whose last strong use is the weak handle that takes it lives,
// under a collector, until the next collection, and code is written to that (System.Xml.Linq's XNamespace: make the
// target, store a weak reference to it, read it back in the next iteration). The rule keeps one count on it until the
// method's next weak-target read.
// IL2NATIVE_WEAK_IDIOM_BREAK=1 (the rule broken: the count released at once) frees the object at the constructor: the
// read finds no target, and the loop below gives up.
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }

static class P
{
    static WeakReference<Name>? s_ref;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Get(string text)
    {
        for (int tries = 0; tries < 3; tries++)
        {
            if (s_ref != null && s_ref.TryGetTarget(out var x) && x.Text == text) return x.Text + " after " + tries;
            s_ref = new WeakReference<Name>(new Name(text));
        }
        return "lost " + text;
    }

    static void Main()
    {
        foreach (var t in new[] { "a", "b", "c" }) Console.WriteLine(Get(t));
    }
}
