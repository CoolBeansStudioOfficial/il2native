// Resource strings folded (Reach/ResourceStrings.cs): a library's SR.GetResourceString(key) of a constant key its
// neutral resources have folds to that string at compile time (resource keys are off: UseSystemResourceKeys is false).
// System.Linq's and System.Collections' messages below are such strings.
// IL2NATIVE_SR_FOLD_BREAK=1 (the rule broken: the key folds to itself, not its string) turns those messages into their
// keys: the module no longer runs as .NET does.
using System;
using System.Collections.Generic;
using System.Linq;

static class P
{
    static void Main(string[] args)
    {
        var none = new List<int>();
        for (int i = 0; i < args.Length; i++) none.Add(i);
        try { Console.WriteLine(none.First()); }
        catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
        try { Console.WriteLine(new Stack<string>(none.Select(x => x.ToString())).Pop()); }
        catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
        try { Console.WriteLine(new Queue<int>(none).Dequeue()); }
        catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
    }
}
