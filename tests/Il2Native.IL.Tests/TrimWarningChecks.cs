using Il2Native.IL.Lower;
using Il2Native.IL.Types;

namespace Il2Native.IL.Tests;

/// <summary>SPEC 4.3's warnings at the spots the trimming analysis cannot follow, as ILLink and NativeAOT give them
/// (Reach/RequiresWarnings.cs): IL2026 at a use of a [RequiresUnreferencedCode] member, IL3050 at a use of a
/// [RequiresDynamicCode] one, each with the attribute's message and url, at the using line; none where the caller carries
/// the same attribute (itself or a type around it, a lambda's user method included), none where
/// [UnconditionalSuppressMessage] names the id, none in code no root reaches. IL2NATIVE_NO_REQUIRES_WARNINGS=1 turns them
/// off (the rule broken: the warnings go).</summary>
static class TrimWarningChecks
{
    const string Program = """
        using System;
        using System.Diagnostics.CodeAnalysis;

        static class Lib
        {
            [RequiresUnreferencedCode("Reads members by name", Url = "https://example.invalid/ruc")]
            public static int ByName(string n) => n.Length;
            [RequiresDynamicCode("Makes code at run time")]
            public static int Emit() => 2;
        }

        [RequiresUnreferencedCode("The whole type reflects")]
        sealed class Reflecting
        {
            public static int Count;
            public static int Make() => 3;
            public int Instance() => 4;
        }

        static class P
        {
            [RequiresUnreferencedCode("Passes it on")]
            static int Annotated() => Lib.ByName("a");

            [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "checked")]
            static int Suppressed() => Lib.ByName("b") + new Func<int>(() => Lib.ByName("c"))() + Annotated();

            static int Unreached() => Lib.ByName("never");

            static void Main()
            {
                int s = Lib.ByName("direct");                // line 31: IL2026
                s += Lib.Emit();                             // line 32: IL3050
                s += Reflecting.Make();                      // line 33: IL2026 (a static member of the type)
                var r = new Reflecting();                    // line 34: IL2026 (its constructor)
                s += r.Instance();                           // (an instance method: not covered by the type's attribute)
                s += Suppressed();
                Reflecting.Count = s;                        // line 37: IL2026 (a static field of the type)
                Console.WriteLine(s + (args0() ? Unreached() : 0));
            }
            static bool args0() => false;
        }
        """;

    public static void Run(Checks c)
    {
        c.Section("trimming warnings (SPEC 4.3): IL2026 and IL3050 at the uses of annotated members");
        var fw = RuntimePrograms.Dir();
        if (fw == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile("trimwarn", [Program], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        List<string> Warnings()
        {
            var ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(refs.Append(dll));
            ctx.SetCoreLib();
            var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
            if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
            comp.Compile(ctx.Load("trimwarn").EntryPoint!);
            return comp.Diagnostics.Distinct().Where(d => d.Id is "IL2026" or "IL3050" or "IL3002").Select(d => d.ToString()).ToList();
        }
        var w = Warnings();
        foreach (var x in w) c.Info(x);
        int Line(string marker) => Program.Split('\n').ToList().FindIndex(l => l.Contains(marker)) + 1;
        bool At(string id, int line, string text) => w.Any(x => x.Contains($"trimwarn0.cs({line},") && x.Contains($"warning {id}: ") && x.Contains(text));
        c.True("IL2026 at the direct call, with the attribute's message and url",
            At("IL2026", Line("line 31"), "Using member 'Lib.ByName(String)' which has 'RequiresUnreferencedCodeAttribute' can break functionality when trimming application code. Reads members by name. https://example.invalid/ruc"));
        c.True("IL3050 at the call of the RequiresDynamicCode method",
            At("IL3050", Line("line 32"), "Using member 'Lib.Emit()' which has 'RequiresDynamicCodeAttribute' can break functionality when AOT compiling. Makes code at run time."));
        c.True("IL2026 at a static method of a type marked as a whole", At("IL2026", Line("line 33"), "'Reflecting.Make()'"));
        c.True("IL2026 at the constructor of a type marked as a whole", At("IL2026", Line("line 34"), "'Reflecting.Reflecting()'"));
        c.True("IL2026 at a static field of a type marked as a whole", At("IL2026", Line("line 37"), "'Reflecting.Count'"));
        c.True("no warning at an instance method of the marked type", !w.Any(x => x.Contains("Instance()")));
        c.True("no warning inside a method with the same attribute", !w.Any(x => x.Contains("Annotated")) && w.Count(x => x.Contains("ByName")) == 1);
        c.True("no warning where UnconditionalSuppressMessage names IL2026, a lambda in it included", !w.Any(x => x.Contains("Suppressed") || x.Contains("b__")));
        c.True("no warning in a method no root reaches", w.Count(x => x.Contains("ByName")) == 1);
        c.Eq("five warnings in all", w.Count, 5);

        var old = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REQUIRES_WARNINGS");
        Environment.SetEnvironmentVariable("IL2NATIVE_NO_REQUIRES_WARNINGS", "1");
        try { c.Eq("rule broken (IL2NATIVE_NO_REQUIRES_WARNINGS=1): no warning", Warnings().Count, 0); }
        finally { Environment.SetEnvironmentVariable("IL2NATIVE_NO_REQUIRES_WARNINGS", old); }
        LibraryMembers(c, fw, refs);
    }

    const string WidgetLib = """
        namespace Lib;
        public class Widget
        {
            public int N;
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            public void Used() => N++;
            public void Unused() => N--;
        }
        """;
    const string MembersProgram = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Reflection;
        public class Mine
        {
            public void A() { }
            public void B() { }
        }
        static class P
        {
            static void Main(string[] args)
            {
                var w = new Lib.Widget();
                w.Used();
                new Mine();
                // (Types through a list of objects: a Type the flow cannot follow, as GodotSharp's script map)
                var boxes = new List<object> { typeof(Lib.Widget), typeof(Mine) };
                for (int i = 0; i < boxes.Count; i++)
                {
                    var t = (Type)boxes[i];
                    var names = t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).OrderBy(x => x, StringComparer.Ordinal);
                    Console.WriteLine(t.Name + ": " + string.Join(",", names));
                }
                Console.WriteLine(w.N);
            }
        }
        """;

    /// <summary>A query whose Type the flow cannot follow keeps a library type's live methods only, as NativeAOT's metadata has
    /// the methods it compiles; the program's own types keep every member (MemberRecords.LiveOnlyTarget).</summary>
    static void LibraryMembers(Checks c, string fw, string[] refs)
    {
        c.Section("an unfollowed GetMethods (SPEC 4.3): a library type's live methods, the program's types' all");
        var core = refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray();
        var lib = Build.Compile("Lib", [WidgetLib], core, library: true);
        var dll = Build.Compile("libmembers", [MembersProgram], core.Append(lib).ToArray());
        string RunIt()
        {
            var ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(refs.Append(lib).Append(dll));
            ctx.SetCoreLib();
            var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
            comp.ExportModules.Add(ctx.Load("Lib"));
            if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
            return EndToEnd.Run(comp.Compile(ctx.Load("libmembers").EntryPoint!), "libmembers", live: false).Trim();
        }
        var output = RunIt();
        c.Info(output.Replace("\n", " | "));
        c.True("the library type lists its live method only", output.Contains("Widget: Used\n"));
        c.True("the program's type lists every method", output.Contains("Mine: A,B\n"));
        var old = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LIVE_LIBRARY_MEMBERS");
        Environment.SetEnvironmentVariable("IL2NATIVE_NO_LIVE_LIBRARY_MEMBERS", "1");
        try { c.True("rule broken (IL2NATIVE_NO_LIVE_LIBRARY_MEMBERS=1): the library type lists the dead one too", RunIt().Contains("Widget: Unused,Used\n")); }
        finally { Environment.SetEnvironmentVariable("IL2NATIVE_NO_LIVE_LIBRARY_MEMBERS", old); }
    }
}
