// Stock libraries' exception messages read through their SR (SR.GetResourceString of a constant key): folded at compile
// time to the neutral .resources string (Reach/ResourceStrings.cs, IL2NATIVE_NO_SR_FOLD=1 to turn off); the text must be
// .NET's either way, including keys formatted with arguments (SR.Format of a resource string).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

static class Program
{
    static void Show(string what, Action a)
    {
        try { a(); Console.WriteLine(what + ": none"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().FullName + ": " + e.Message); }
    }

    static void Main()
    {
        Stream output = Console.OpenStandardOutput();
        Show("console seek", () => Console.WriteLine(output.Position));
        Show("console length", () => Console.WriteLine(output.Length));
        Show("stack", () => new Stack<int>().Pop());
        Show("queue", () => new Queue<string>().Dequeue());
        Show("linq first", () => Enumerable.Empty<int>().First());
        Show("linq single", () => new[] { 1, 2 }.Single());
        Show("sorted set", () => new SortedSet<int>(new[] { 3 }).GetViewBetween(5, 1));
        Show("linked list", () => new LinkedList<int>().RemoveFirst());
        Console.WriteLine("done");
    }
}
