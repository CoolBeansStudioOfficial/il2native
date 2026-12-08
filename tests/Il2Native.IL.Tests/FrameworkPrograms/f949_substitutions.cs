// ILLink's substitutions (Reach/Substitutions.cs): a library's ILLink.Substitutions.xml stubs a method or fixes a field
// only under the feature switch values it names. CoreLib's SR.UsingResourceKeys() is stubbed true only when
// System.Resources.UseSystemResourceKeys is true; it is false here, so the framework's messages are its resource strings.
// IL2NATIVE_SUBSTITUTIONS_BREAK=1 (the rule broken: a substitution applies under its switch's other value) turns resource
// keys on, so System.Linq's message below is its key, among other things: the module no longer runs as .NET does.
using System;

static class P
{
    static void Main(string[] args)
    {
        try { int.Parse("x" + args.Length); }
        catch (FormatException e) { Console.WriteLine(e.Message); }
        try { ArgumentNullException.ThrowIfNull(args.Length > 5 ? args : null, "thing"); }
        catch (ArgumentNullException e) { Console.WriteLine(e.Message); }
        try { Console.WriteLine(System.Linq.Enumerable.First(new int[args.Length])); }
        catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
    }
}
