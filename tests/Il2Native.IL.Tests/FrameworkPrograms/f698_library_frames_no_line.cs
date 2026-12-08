// SPEC 4.2: in a stack trace a library frame has no file and line, as under .NET (the framework's code has none), also when
// the library method was inlined into the program's: the code offset of its throw or call lies inside the program's function,
// whose lines it must not lend (Wasm/WasmDebugSections.cs: a position of none there; IL2NATIVE_NO_INLINED_LIBRARY_LINES_FIX=1
// shows "List`1.get_Item(Int32 index) in file.cs:line N"). The program's own frames keep theirs. How many library frames
// there are is the inliner's (CoreCLR's JIT inlines more), so the check counts lines, not frames.
using System;
using System.Collections.Generic;

static class Program
{
    static void Check(string what, Action a)
    {
        try { a(); Console.WriteLine(what + ": no exception"); }
        catch (Exception e)
        {
            int libWithLine = 0, mainWithLine = 0;
            foreach (var raw in e.StackTrace!.Split('\n'))
            {
                var t = raw.Trim();
                if (!t.StartsWith("at ")) continue;
                bool line = t.Contains(":line ");
                if (t.StartsWith("at Program.") || t.StartsWith("at Program+")) { if (line) mainWithLine++; }
                else if (line) { libWithLine++; Console.WriteLine("  library frame with a line: " + t.Substring(0, t.IndexOf(" in "))); }
            }
            Console.WriteLine(what + ": " + e.GetType().Name + ", library frames with a line " + libWithLine + ", program frames with one " + (mainWithLine > 0));
        }
    }

    static void Main(string[] args)
    {
        Check("int.Parse", () => int.Parse("x" + args.Length));
        Check("List indexer", () => { var l = new List<int>(); _ = l[args.Length + 3]; });
        Check("Dictionary indexer", () => { var d = new Dictionary<string, int>(); _ = d["k" + args.Length]; });
        Check("Substring", () => "abc".Substring(5 + args.Length));
        Check("Array.Copy", () => Array.Copy(new int[2], new int[1], 2 + args.Length));
    }
}
