using Il2Native.IL.Lower;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;

namespace Il2Native.IL.Tests;

/// <summary>The fact-guarded rules inside the whole-program fixed point,
/// tests 780-789: each rule on and off in the engine, on small programs against the framework, the
/// engine's check on (IL2NATIVE_DATAFLOW_CHECK's, in log mode so that every violation is seen). What each asserts:
/// <list type="bullet">
/// <item>with the rule on, its helper is marked and live and the call it replaces is not marked; with it off, the reverse;</item>
/// <item>a guard that fails late (a fact read optimistically, then descended) gives the helper up: the import loses it as a
/// replacement (the one loss the check accepts for a rule), the stock call is live, the helper is not;</item>
/// <item>no violation of the check is a rule's (the core and values items the engine still lists are theirs);</item>
/// <item>the formatting web (string.Format's) is never entered by hello world with typed holes off: the engine drops it by
/// itself.</item>
/// </list>
/// The output of each shape is compared with .NET's by the FrameworkPrograms that have it (f100-f107, f790, f792).</summary>
static class IdiomDataflowChecks
{
    sealed record Reached(Result R, List<string> Violations)
    {
        public Il2Native.IL.Types.IlContext? Ctx { get; init; }
        public bool Marked(string method) => R.NodesOf<MethodNode>().Any(n => n.Method.ToString()!.Contains(method, StringComparison.Ordinal));
        public bool Live(string method) => R.LiveNodes.OfType<MethodNode>().Any(n => n.Method.ToString()!.Contains(method, StringComparison.Ordinal));
        public int Methods => R.NodesOf<MethodNode>().Count();
        (string[] Names, List<(int From, int To)> Edges)? _graph;
        /// <summary>Whether a node whose name has <paramref name="from"/> depends, in its last processing, on one whose name has
        /// <paramref name="to"/> (the graph's E lines: each node's last dependencies).</summary>
        public bool DependsOn(string from, string to)
        {
            if (_graph == null)
            {
                var w = new StringWriter();
                R.WriteGraph(w);
                var names = new List<string>();
                var edges = new List<(int, int)>();
                foreach (var l in w.ToString().Split('\n'))
                {
                    var p = l.Split('\t');
                    if (p is ["N", _, var nm, ..]) names.Add(nm);
                    else if (p is ["E", var f, var t, ..] && int.TryParse(f, out int fi) && fi >= 0) edges.Add((fi, int.Parse(t)));
                }
                _graph = ([.. names], edges);
            }
            var (n, e) = _graph.Value;
            return e.Any(x => n[x.From].Contains(from, StringComparison.Ordinal) && n[x.To].Contains(to, StringComparison.Ordinal));
        }
        /// <summary>The violations that name a rule's helper or the call it replaces.</summary>
        public List<string> RuleViolations => Violations.Where(v => s_ruleNames.Any(x => v.Contains(x, StringComparison.Ordinal))).ToList();
    }

    static readonly string[] s_ruleNames = ["Utf8Encoder", "Utf8Decoder", "FormatHole", "Concat8", "Encoder.GetBytes(ReadOnlySpan", "GetCharsCommon", "GetCharCountCommon", "string.Format", "SR.Format", "GetResourceString"];

    /// <summary>The program reached by the engine (as the IL2NATIVE_DATAFLOW=1 probe reaches it), the idioms on or off.</summary>
    static Reached Reach(string fw, string name, string source, bool idioms = true)
    {
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile(name, [source], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var entry = ctx.Load(name).EntryPoint!;
        var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget());
        if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
        var h = (IDataflowHost)comp;
        var roots = h.Roots(entry).Append(entry).Distinct().ToList();
        if (ImportCache.On) h.ProgramFacts.Cache ??= new ImportCache();
        var src = new MethodSource(h, roots);
        h.ProgramFacts.NoIdioms = !idioms;
        var e = new Engine([src], new EngineOptions { Check = true, CheckLog = true, CheckPrint = true });
        var old = Console.Error;
        var sw = new StringWriter();
        Console.SetError(sw);
        Result r;
        try { e.Root(new RootNode("program"), "roots"); r = e.Run(); }
        finally { Console.SetError(old); }
        var violations = sw.ToString().Split('\n').Where(l => l.StartsWith("dataflow check: ", StringComparison.Ordinal)).Select(l => l.TrimEnd()).ToList();
        // (IL2NATIVE_IDIOM_TESTS_SHOW=text: the marked methods whose name has it, live or not, for debugging a failure)
        if (Environment.GetEnvironmentVariable("IL2NATIVE_IDIOM_TESTS_SHOW") is { Length: > 0 } show)
            foreach (var n in r.NodesOf<MethodNode>().Where(n => n.Method.ToString()!.Contains(show, StringComparison.Ordinal)))
            {
                Console.WriteLine($"   {name}: {(r.IsLive(n) ? "live" : "not live")} {n.Method}");
                if (Environment.GetEnvironmentVariable("IL2NATIVE_IDIOM_TESTS_READS") == "1") foreach (var rd in r.Reads(n)) Console.WriteLine($"      read {rd.Cell.Kind} {rd.Cell.Key} {rd.Cell.Index} = {rd.Answer}");
            }
        return new Reached(r, violations) { Ctx = ctx };
    }

    /// <summary>Sets a rule's switch for one reach and puts it back.</summary>
    static T With<T>(Action<bool> set, bool value, bool old, Func<T> f)
    {
        set(value);
        try { return f(); }
        finally { set(old); }
    }

    static void NoRuleViolations(Checks c, string what, Reached r)
    {
        var v = r.RuleViolations;
        c.True(what + ": no violation of the check is a rule's" + (v.Count > 0 ? " (" + v[0] + ")" : ""), v.Count == 0);
    }

    const string Hello = """
        static class Program { static void Main() { System.Console.WriteLine(42); } }
        """;

    public static void Run(Checks c)
    {
        c.Section("dataflow idioms: the fact-guarded rules inside the fixed point (780-789)");
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }

        // 780: the UTF-8 encoder idiom on: Console's writer encodes through Utf8Encoder.GetBytes, the stock encoder is not reached
        // (Console's stock StreamWriter: the console text rule off, 780t)
        var on = With(v => ConsoleIdiom.TextOff = v, true, ConsoleIdiom.TextOff, () => Reach(fw, "i780", Hello));
        c.True("780 encoder idiom on: Utf8Encoder.GetBytes is live", on.Live("Utf8Encoder.GetBytes"));
        c.True("780 encoder idiom on: the stock Encoder.GetBytes(ReadOnlySpan, Span, bool) is not marked", !on.Marked("]System.Text.Encoder.GetBytes(ReadOnlySpan`1<char>,Span`1<uint8>,bool)"));
        NoRuleViolations(c, "780", on);
        // (the call the idiom replaced has a Bottom return, so the stock call that comes back if the guard fails later is not one
        // whose return is still Top: the code after it stays executable, f794's StreamWriter.Flush; IL2NATIVE_NO_REPLACED_RETURNS=1: Top)
        var encoder = on.Ctx!.SystemModule.GetType("System.Text"u8, "Encoder"u8)!.GetMethods().First(m => m.ToString()!.Contains("GetBytes(ReadOnlySpan`1<char>,Span`1<uint8>,bool)", StringComparison.Ordinal));
        c.True($"780 encoder idiom on: the replaced Encoder.GetBytes's return is Bottom ({on.R.Value(new Cell('r', encoder))})", on.R.Value(new Cell('r', encoder)).State == Val.S.Bottom);

        // 781: the same program with the rule off (IL2NATIVE_NO_CONSOLE_IDIOM=1), and with every idiom off (NoIdioms)
        var off = With(v => ConsoleIdiom.TextOff = v, true, ConsoleIdiom.TextOff, () => With(v => ConsoleIdiom.Off = v, true, ConsoleIdiom.Off, () => Reach(fw, "i781", Hello)));
        c.True("781 encoder idiom off: Utf8Encoder.GetBytes is not marked", !off.Marked("Utf8Encoder.GetBytes"));
        c.True("781 encoder idiom off: the stock encoder is live", off.Live("]System.Text.Encoder.GetBytes(ReadOnlySpan`1<char>,Span`1<uint8>,bool)"));
        var none = Reach(fw, "i781b", Hello, idioms: false);
        c.True($"781 every idiom off marks more ({none.Methods} methods against {on.Methods})", none.Methods > on.Methods && !none.Marked("Utf8Encoder.GetBytes"));
        NoRuleViolations(c, "781", off);

        // 782: the guard fails late: an encoding other than UTF-8's is made at the end of a chain of calls longer than the way to
        // Console's encoder. The idiom applied while the encodings were still all UTF-8's (Top: the optimistic end), then the
        // import is made again and gives the helper up: the stock encoder is live, the helper is not, and the only loss the check
        // sees from the rule is the replacement's
        var late = Reach(fw, "i782", """
            using System.Text;
            static class Program
            {
                static int L12() { var e = new UTF32Encoding(); return e.GetByteCount("ab"); }
                static int L11() => L12() + 1; static int L10() => L11() + 1; static int L9() => L10() + 1; static int L8() => L9() + 1;
                static int L7() => L8() + 1; static int L6() => L7() + 1; static int L5() => L6() + 1; static int L4() => L5() + 1;
                static int L3() => L4() + 1; static int L2() => L3() + 1; static int L1() => L2() + 1;
                static void Main() { System.Console.WriteLine("x"); System.Console.WriteLine(L1()); }
            }
            """);
        c.True("782 a guard failing late: the stock encoder is live", late.Live("]System.Text.Encoder.GetBytes(ReadOnlySpan`1<char>,Span`1<uint8>,bool)"));
        c.True("782 a guard failing late: StreamWriter.Flush depends on the stock encoder's slot, not on Utf8Encoder.GetBytes",
            late.DependsOn("StreamWriter.Flush(bool,bool)", "Encoder.GetBytes(ReadOnlySpan") && !late.DependsOn("StreamWriter.Flush(bool,bool)", "Utf8Encoder.GetBytes"));
        c.True("782 a guard failing late: Utf8Encoder.GetBytes is not live", !late.Live("Utf8Encoder.GetBytes"));
        NoRuleViolations(c, "782", late);

        // 783: the UTF-8 decoder idiom on and off: UTF8Encoding's GetCharsCommon becomes Utf8Decoder.GetChars
        const string decode = """
            static class Program
            {
                static void Main(string[] args)
                {
                    var b = new byte[] { 0x68, 0xC3, 0xA9, 0xFF, (byte)(args.Length + 0x41) };
                    System.Console.WriteLine(System.Text.Encoding.UTF8.GetString(b));
                }
            }
            """;
        var dec = Reach(fw, "i783", decode);
        c.True("783 decoder idiom on: Utf8Decoder.GetChars is live", dec.Live("Utf8Decoder.GetChars"));
        c.True("783 decoder idiom on: UTF8Encoding.GetCharsCommon is not marked", !dec.Marked("UTF8Encoding.GetCharsCommon"));
        NoRuleViolations(c, "783", dec);
        var decOff = With(v => ConsoleIdiom.DecoderOff = v, true, ConsoleIdiom.DecoderOff, () => Reach(fw, "i783b", decode));
        c.True("783 decoder idiom off: UTF8Encoding.GetCharsCommon is live and Utf8Decoder is not marked", decOff.Live("UTF8Encoding.GetCharsCommon") && !decOff.Marked("Utf8Decoder."));

        // 784: format lowering with a typed hole of the IL (a box of int there): FormatHole.Of<int32> and Concat8, no
        // string.Format; with typed holes off (IL2NATIVE_NO_TYPED_HOLES=1) the call stays string.Format; with format lowering off
        // (IL2NATIVE_NO_FORMAT_LOWERING=1) too
        const string fmt = """
            static class Program
            {
                static void Main(string[] args) { int x = args.Length - 3; System.Console.WriteLine(string.Format("v={0}!", x)); }
            }
            """;
        var holes = Reach(fw, "i784", fmt);
        c.True("784 typed holes on: FormatHole.Of<int32> and Concat8 are live", holes.Live("FormatHole.Of<int32>") && holes.Live("string.Concat8"));
        c.True("784 typed holes on: string.Format(string,object) is not marked", !holes.Marked("string.Format(string,object)"));
        NoRuleViolations(c, "784", holes);
        var noHoles = With(v => Il2Native.IL.Ir.Importer.NoTypedHoles = v, true, Il2Native.IL.Ir.Importer.NoTypedHoles, () => Reach(fw, "i784b", fmt));
        c.True("784 typed holes off: string.Format(string,object) is live, FormatHole is not marked", noHoles.Live("string.Format(string,object)") && !noHoles.Marked("FormatHole.Of"));
        var noFmt = With(v => Il2Native.IL.Ir.Importer.NoFormatLowering = v, true, Il2Native.IL.Ir.Importer.NoFormatLowering, () => Reach(fw, "i784c", fmt));
        c.True("784 format lowering off: string.Format(string,object) is live", noFmt.Live("string.Format(string,object)") && !noFmt.Marked("FormatHole.Of"));

        // 785: a typed hole by the facts: a field that holds null and a boxed int (stored by code found later than the format's
        // import): the hole is a null hole while the field is null (or Top), then FormatHole.Of<int32>; only gains code
        const string field = """
            sealed class Holder { public object V; }
            static class Program
            {
                static Holder H = new Holder();
                static void Set3() => H.V = 7; static void Set2() => Set3(); static void Set1() => Set2();
                static void Main() { System.Console.WriteLine(string.Format("[{0}]", H.V)); Set1(); System.Console.WriteLine(string.Format("[{0}]", H.V)); }
            }
            """;
        var byFacts = Reach(fw, "i785", field);
        c.True("785 a hole typed by the facts: FormatHole.Of<int32> is live, string.Format(string,object) is not marked", byFacts.Live("FormatHole.Of<int32>") && !byFacts.Marked("string.Format(string,object)"));
        NoRuleViolations(c, "785", byFacts);

        // 786: the same field also given a string late: the hole's value goes to Bottom, the format is given up (a replacement
        // lost: Concat8 and FormatHole.Of<int32>), string.Format is live
        var mixed = Reach(fw, "i786", field.Replace("static void Set3() => H.V = 7;", "static void Set3() { H.V = 7; S9(); } static void S9() => S8(); static void S8() => S7(); static void S7() => S6(); static void S6() => H.V = \"s\";"));
        c.True("786 a hole that goes to Bottom late: string.Format(string,object) is live", mixed.Live("string.Format(string,object)"));
        c.True("786 a hole that goes to Bottom late: Main depends on string.Format, not on FormatHole.Of<int32> or Concat8",
            mixed.DependsOn("Program.Main", "string.Format(string,object)") && !mixed.DependsOn("Program.Main", "FormatHole.Of") && !mixed.DependsOn("Program.Main", "Concat8"));
        NoRuleViolations(c, "786", mixed);

        // 787: the formatting web falls out with typed holes off: hello world reaches no string.Format (the web is entered only
        // through facts its own code produces: the rounds kept it, the engine never enters it), and marks what it marks with
        // typed holes on, but for FormatHole's instances
        // (with the console text rule off, as 780's reach it is compared with)
        var webOff = With(v => ConsoleIdiom.TextOff = v, true, ConsoleIdiom.TextOff, () => With(v => Il2Native.IL.Ir.Importer.NoTypedHoles = v, true, Il2Native.IL.Ir.Importer.NoTypedHoles, () => Reach(fw, "i787", Hello)));
        c.True("787 typed holes off: hello world marks no string.Format", !webOff.Marked("string.Format("));
        c.True("787 typed holes off: no FormatInt32Slow, no ValueListBuilder, no ArrayPool's ThrowNegative", !webOff.Marked("FormatInt32Slow") && !webOff.Marked("ValueListBuilder") && !webOff.Marked("ThrowNegative"));
        // (the program's own methods are named by its assembly, i780 and i787: compared without it)
        static string Plain(MethodNode n) => n.Method.ToString()!.Replace("[i780]", "").Replace("[i787]", "");
        var onNames = on.R.NodesOf<MethodNode>().Select(Plain).Where(n => !n.Contains("FormatHole", StringComparison.Ordinal)).ToHashSet();
        var offNames = webOff.R.NodesOf<MethodNode>().Select(Plain).ToHashSet();
        var more = offNames.Except(onNames).ToList();
        c.True($"787 typed holes off marks nothing typed holes on does not ({more.Count} more" + (more.Count > 0 ? ": " + string.Join(", ", more.Take(3)) : "") + ")", more.Count == 0);

        // 788: SR folding on and off: a stock library's SR.GetResourceString of a constant key is the neutral resource string
        // (no call), and with IL2NATIVE_NO_SR_FOLD=1 the call and its ResourceManager stay
        const string sr = """
            using System;
            using System.Collections.Generic;
            static class Program
            {
                static void Main() { try { new Stack<int>().Pop(); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); } }
            }
            """;
        var srOn = Reach(fw, "i788", sr);
        c.True("788 SR folding on: System.Collections' SR.GetResourceString is not marked", !srOn.R.NodesOf<MethodNode>().Any(n => n.Method.ToString()!.Contains("[System.Collections]System.SR.GetResourceString", StringComparison.Ordinal)));
        NoRuleViolations(c, "788", srOn);
        var srOff = With(v => ResourceStrings.Off = v, true, ResourceStrings.Off, () => Reach(fw, "i788b", sr));
        c.True("788 SR folding off: System.Collections' SR.GetResourceString is live", srOff.R.LiveNodes.OfType<MethodNode>().Any(n => n.Method.ToString()!.Contains("[System.Collections]System.SR.GetResourceString", StringComparison.Ordinal)));

        // 780t: the console text rule (ConsoleIdiom.ApplyText): with every encoding a plain UTF-8, Console's writers are the
        // platform's text writer (System.Console's boundary, EngineTextWriter): the stock StreamWriter, its encoder and the
        // console stream are not reached. Off (IL2NATIVE_NO_CONSOLE_TEXT=1): the stock writer is live, the text writer is not
        var text = Reach(fw, "i780t", Hello);
        c.True("780t console text rule on: the text writer's Write is live", text.Live("System.EngineTextWriter.WriteLine(string)") || text.Live("System.EngineTextWriter.Write("));
        c.True("780t console text rule on: StreamWriter's flush is not marked", !text.Marked("System.IO.StreamWriter.Flush("));
        c.True("780t console text rule on: the console stream's write is not marked", !text.Marked("BrowserConsoleStream.Write("));
        NoRuleViolations(c, "780t", text);
        var textOff = With(v => ConsoleIdiom.TextOff = v, true, ConsoleIdiom.TextOff, () => Reach(fw, "i780u", Hello));
        c.True("780t console text rule off: StreamWriter's flush is live", textOff.Live("System.IO.StreamWriter.Flush("));
        c.True("780t console text rule off: the text writer is not marked", !textOff.Marked("System.EngineTextWriter."));
        NoRuleViolations(c, "780t off", textOff);

        // 789: substitutions on and off: a feature the browser target fixes (Avx2.IsSupported, stubbed false) folds its branch
        // away; a library SR's UsingResourceKeys() is stubbed false, so its switch is never read; with IL2NATIVE_NO_SUBSTITUTIONS=1
        // the stub is not applied: the method's own body reads the switch (GetUsingResourceKeysSwitchValue), and SR folding,
        // which rests on the stub, is off too
        const string sub = """
            static class Program
            {
                static void Heavy() => System.Console.WriteLine("avx2");
                static void Main() { if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) Heavy(); else System.Console.WriteLine("no"); }
            }
            """;
        var subOn = Reach(fw, "i789", sub);
        c.True("789 substitutions on: the branch under a stubbed-false feature is not marked", !subOn.Marked("Program.Heavy"));
        NoRuleViolations(c, "789", subOn);
        c.True("789 substitutions on: no SR reads its UsingResourceKeys switch", !srOn.Marked("SR.GetUsingResourceKeysSwitchValue"));
        var srSubOff = With(v => Substitutions.Off = v, true, Substitutions.Off, () => Reach(fw, "i789b", sr));
        c.True("789 substitutions off: System.Collections' SR reads its switch and GetResourceString is live",
            srSubOff.Live("[System.Collections]System.SR.GetUsingResourceKeysSwitchValue") && srSubOff.Live("[System.Collections]System.SR.GetResourceString"));
    }
}
