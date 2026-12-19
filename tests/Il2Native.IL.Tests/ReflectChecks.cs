using Il2Native.IL.Lower;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

/// <summary>Reflection, DynamicallyAccessedMembers and generic instantiation inside the whole-program fixed point
/// (Reach/Dataflow/Reflection.cs and Generics.cs): the engine run on FrameworkPrograms
/// f794-f797 (whose output the fw group compares with .NET), and what it marks and does not mark.
/// <list type="bullet">
/// <item>794: DAM on a parameter, a field and a generic parameter keeps the members each names, no others; a field only
/// reflection writes has no value fact;</item>
/// <item>795: GetMethod("name") with a constant name and with a name that flows in as an argument asks for that name only;</item>
/// <item>796: a generic virtual method called on a type constructed later reaches that type's instantiated override, and
/// not the override of a type never constructed;</item>
/// <item>797: MakeGenericType over followed Type values makes those instances; over an argument it cannot follow, the open
/// definition;</item>
/// <item>798: no node of the reflect piece's kinds is processed again with fewer dependencies (the check);</item>
/// <item>799: the same program gives the same graph twice.</item>
/// </list></summary>
static class ReflectChecks
{
    sealed record Reached(Result R, IlContext Ctx);

    /// <summary>A FrameworkPrograms program reached by the engine (with the reflect piece's sources), the check logging. Compiled under
    /// its own assembly name (name + "_reflect"): the fw group compiles the program under its name in this process's directory, and
    /// this group keeps its assembly loaded.</summary>
    static Reached Reach(string fw, string name, string? asName = null)
    {
        asName ??= name + "_reflect";
        return ReachText(fw, File.ReadAllText(Build.Here("FrameworkPrograms/" + name + ".cs")), asName);
    }

    static Reached ReachText(string fw, string src, string asName)
    {
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile(asName, [src], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var entry = ctx.Load(asName).EntryPoint!;
        var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget());
        if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
        var h = (IDataflowHost)comp;
        var rf = new ReflectionSource(h, h.TypeSystem);
        var r = MethodSource.Probe(comp, [entry], rf.Sources, [rf], new EngineOptions { Check = true, CheckLog = true, CheckPrint = false });
        return new Reached(r, ctx);
    }

    static MetadataType T(Reached x, string name, string ns = "") => (MetadataType)x.Ctx.Modules.Select(m => m.GetType(System.Text.Encoding.UTF8.GetBytes(ns), System.Text.Encoding.UTF8.GetBytes(name), NotFoundBehavior.ReturnNull)).First(t => t != null)!;
    static MethodDesc M(TypeDesc t, string name) => t.GetMethods().First(m => m.GetName() == name);
    static bool Marked(Reached x, MethodDesc m) => x.R.IsMarked(new MethodNode(m));
    static IEnumerable<ReflectedNode> Reflected(Reached x, TypeDesc t) => x.R.NodesOf<ReflectedNode>().Where(r => r.Type == t);
    static TypeDesc Inst(Reached x, MetadataType def, params TypeDesc[] args) => x.Ctx.GetInstantiatedType(def, new Instantiation(args));
    static TypeDesc W(Reached x, WellKnownType w) => x.Ctx.GetWellKnownType(w);

    /// <summary>The nodes of the reflect piece's kinds the check found not monotone.</summary>
    static List<string> Mine(Reached x) => x.R.NotMonotone.Where(v => v.StartsWith("flow ") || v.StartsWith("reflected ") || v.StartsWith("generic dam ") || v.StartsWith("gvm ") || v.StartsWith("open generic ") || v == "activation").ToList();

    public static void Run(Checks c)
    {
        c.Section("reflect: reflection and generic instantiation in the dataflow engine (FrameworkPrograms f794-f797)");
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) { c.Info("no framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK): skipped"); return; }
        var mine = new List<string>();

        // 794: DAM on a parameter, a field and a generic parameter
        {
            var x = Reach(fw, "f794_dam_places");
            var p1 = T(x, "P1"); var p3 = T(x, "P3"); var g1 = T(x, "G1"); var w = T(x, "W");
            c.True("794 a DAM parameter: the public fields of the Type passed to it are asked for", Reflected(x, p1).Any(r => ReflectionSource.Decode(r.Members).Kind == QKind.Field) && Reflected(x, T(x, "P2")).Any());
            c.True("794 a DAM parameter keeps fields, not methods", !Marked(x, M(p1, "M1")));
            c.True("794 a DAM field: the properties of the Type stored in it are reachable", Marked(x, M(p3, "get_A3")) && Marked(x, M(p3, "get_B3")));
            c.True("794 a DAM field keeps properties, not other methods", !Marked(x, M(p3, "Unused")));
            var methodsG1 = x.R.NodesOf<GenericDamNode>().FirstOrDefault(n => n.Instance is MethodDesc md && md.GetName() == "Methods");
            c.True("794 a DAM generic parameter: its instantiation is a node", methodsG1 != null);
            c.True("794 a DAM generic parameter keeps the argument's public methods and its constructor", Marked(x, M(g1, "Hello")) && Marked(x, M(g1, "Twice")) && Marked(x, M(g1, ".ctor")) && x.R.IsMarked(new ConstructedNode(g1)));
            c.True("794 a reflected method's arguments are not known", x.R.Value(new Cell('a', M(g1, "Twice"), 1)).State == Val.S.Bottom);
            var toString = M(W(x, WellKnownType.Object), "ToString");
            c.True("794 a reflected virtual method's slot has no dispatch facts (Invoke dispatches it with arguments no call site holds)", x.R.Value(new Cell('v', toString)).State == Val.S.Bottom);
            c.True("794 a field reflection can write has no value fact", x.R.Value(new Cell('f', w.GetFields().First(f => f.GetName() == "Flag"))).State == Val.S.Bottom
                && x.R.Value(new Cell('w', w.GetFields().First(f => f.GetName() == "Count"))).State == Val.S.Bottom);
            mine.AddRange(Mine(x));
        }

        // A constructor query is not a construction witness. The same query
        // can supply a real constructor through reflection's invocation gate.
        {
            const string lib = """
                using System;
                public sealed class Candidate { public Candidate() { } }
                """;
            const string metadata = """
                static class Program
                {
                    static int Main() => typeof(Candidate).GetConstructor(Type.EmptyTypes) != null ? 0 : 1;
                }
                """;
            const string invoke = """
                static class Program
                {
                    static int Main() => typeof(Candidate).GetConstructor(Type.EmptyTypes)!.Invoke(null) is Candidate ? 0 : 1;
                }
                """;
            var queried = ReachText(fw, lib + "\n" + metadata, "reflectCtorMetadata");
            var q = T(queried, "Candidate");
            c.True("querying ConstructorInfo preserves the record and does not construct the type",
                queried.R.IsMarked(new GeneratedNode(GenKind.ReflectionRecord, q)) &&
                !queried.R.IsMarked(new ConstructedNode(q)) && !Marked(queried, M(q, ".ctor")));
            c.True("constructor metadata does not contribute an opaque receiver or an activation effect",
                queried.R.Value(new Cell('a', M(q, ".ctor"), 0)).State == Val.S.Top &&
                !queried.R.IsMarked(new InitNode(q)));
            var called = ReachText(fw, lib + "\n" + invoke, "reflectCtorInvoked");
            var t = T(called, "Candidate");
            c.True("invoking ConstructorInfo preserves the constructor body and witnesses construction",
                called.R.IsMarked(new ConstructedNode(t)) && Marked(called, M(t, ".ctor")));
            mine.AddRange(Mine(queried)); mine.AddRange(Mine(called));
        }

        // Exact rank-two allocation is a real Scan witness. Neither a
        // Type.MakeArrayType lookup nor a call that must throw constructs it.
        {
            const string source = """
                using System;
                sealed class Allocated {}
                sealed class NamedOnly {}
                sealed class Invalid {}
                static class Program
                {
                    static void Main()
                    {
                        Console.WriteLine(typeof(NamedOnly).MakeArrayType(2).Name);
                        Console.WriteLine(Array.CreateInstance(typeof(Allocated), 1, 2).Length);
                        try { _ = Array.CreateInstance(typeof(Invalid), -1, 2); }
                        catch (ArgumentOutOfRangeException) { Console.WriteLine("invalid"); }
                    }
                }
                """;
            var x = ReachText(fw, source, "reflectFixedRankArray");
            c.True("known rank-two Array.CreateInstance declares its constructed type at Scan",
                x.R.IsLive(new ConstructedNode(T(x, "Allocated").MakeArrayType(2))));
            c.True("an array type lookup and an invalid dimension are not construction witnesses",
                !x.R.IsLive(new ConstructedNode(T(x, "NamedOnly").MakeArrayType(2))) &&
                !x.R.IsLive(new ConstructedNode(T(x, "Invalid").MakeArrayType(2))));
        }

        // The supplied operand can be separated from its IL literal by
        // other argument expressions. SSA, not token proximity, selects rank.
        {
            const string source = """
                using System;
                sealed class Named {}
                static class Program
                {
                    static void Main(string[] args)
                    {
                        var selected = "Named[,,,,]";
                        Console.WriteLine(Type.GetType(selected, false, args.Length != 0)?.Name);
                    }
                }
                """;
            var x = ReachText(fw, source, "reflectTypeNameRank");
            c.True("Scan takes the array rank from the Type.GetType name operand",
                x.R.LiveNodes.OfType<ReflectiveArrayRankDemandNode>().Any(r =>
                    r.Use == ReflectiveArrayRankUse.Metadata && r.Rank == 5));
            c.True("Type.GetType array demand is not a construction witness",
                !x.R.IsLive(new ConstructedNode(T(x, "Named").MakeArrayType(5))));
        }

        {
            const string source = """
                using System;
                sealed class Named {}
                static class Program
                {
                    static void Main(string[] args)
                    {
                        var rank = args.Length == 0 ? 4 : 5;
                        Console.WriteLine(typeof(Named).MakeArrayType(rank).Name);
                        try { _ = typeof(Named).MakeArrayType(33); }
                        catch (TypeLoadException) { Console.WriteLine("invalid"); }
                    }
                }
                """;
            var x = ReachText(fw, source, "reflectMakeArrayTypeRankOperand");
            var ranks = x.R.LiveNodes.OfType<ReflectiveArrayRankDemandNode>()
                .Where(r => r.Source.GetName() == "MakeArrayType" && r.Use == ReflectiveArrayRankUse.Metadata)
                .Select(r => r.Rank).Distinct().Order().ToArray();
            c.True("Scan keeps the SSA rank alternatives and excludes the always-throwing rank",
                ranks.SequenceEqual(new[] { 4, 5 }));
            var named = T(x, "Named");
            var exact = x.R.LiveNodes.OfType<ReflectiveArrayRankDemandNode>().Where(r => r.ExactType?.ElementType == named)
                .Select(r => r.ExactType!.Rank).Distinct().Order().ToArray();
            c.True("Scan records exact metadata identities without constructing them",
                exact.SequenceEqual(new[] { 4, 5 }) && !x.R.IsLive(new ConstructedNode(named.MakeArrayType(4))));
        }

        {
            const string source = """
                using System;
                sealed class Element {}
                static class Program
                {
                    static void Main(string[] args)
                    {
                        int[] lengths = [1, 2, 3, 4, 5];
                        Console.WriteLine(Array.CreateInstance(typeof(Element), lengths).Rank);
                        try { _ = Array.CreateInstance(typeof(Element), -1, 1); }
                        catch (ArgumentOutOfRangeException) { Console.WriteLine("invalid"); }
                    }
                }
                """;
            var x = ReachText(fw, source, "reflectArrayAllocationRankOperand");
            var ranks = x.R.LiveNodes.OfType<ReflectiveArrayRankDemandNode>()
                .Where(r => r.Use == ReflectiveArrayRankUse.Allocation)
                .Select(r => r.Rank).Distinct().Order().ToArray();
            c.True("Scan uses the actual immutable length of the lengths array, not neighboring IL",
                ranks.SequenceEqual(new[] { 5 }));
        }

        // 795: GetMethod with a constant and a flowing name
        {
            var x = Reach(fw, "f795_getmethod_names");
            var g = T(x, "Greeter");
            c.True("795 GetMethod(constant): the method of that name is reached", Marked(x, M(g, "Hello")) && Reflected(x, g).Any(r => r.Name == "Hello"));
            c.True("795 GetMethod(a name passed in): the names the callers pass are asked for", Reflected(x, g).Any(r => r.Name == "Greet") && Reflected(x, g).Any(r => r.Name == "Shout") && Marked(x, M(g, "Greet")) && Marked(x, M(g, "Shout")));
            c.True("795 GetMethod(a name chosen between constants): each", Reflected(x, g).Any(r => r.Name == "Greet") && Reflected(x, g).Any(r => r.Name == "Hello"));
            c.True("795 no query asks for any name, and a method no name names is not reached", !Reflected(x, g).Any(r => r.Name == null && ReflectionSource.Decode(r.Members).Kind == QKind.Method) && !Marked(x, M(g, "Never")));
            mine.AddRange(Mine(x));
        }

        // 796: a GVM called on a type constructed late
        {
            var x = Reach(fw, "f796_gvm_late_type");
            var visit = M(T(x, "Visitor"), "Visit");
            var i32 = W(x, WellKnownType.Int32);
            MethodDesc Of(string type, string method, params TypeDesc[] args) => x.Ctx.GetInstantiatedMethod(M(T(x, type), method), new Instantiation(args));
            c.True("796 the generic virtual call is a GvmUseNode", x.R.IsMarked(new GvmUseNode(visit, new Instantiation(i32))));
            c.True("796 the override on the type constructed late is reached, for each instantiation", Marked(x, Of("Late", "Visit", i32)) && Marked(x, Of("Late", "Visit", W(x, WellKnownType.String))) && Marked(x, Of("Later", "Visit", i32)));
            c.True("796 a two-argument generic virtual method and a generic interface method", Marked(x, Of("Late", "Pair", i32, W(x, WellKnownType.Double))) && Marked(x, Of("Shower", "Show", W(x, WellKnownType.Char))));
            c.True("796 the override on a type never constructed is not reached", !Marked(x, Of("NeverMade", "Visit", i32)));
            c.True("796 each override found is in the slot's implementation set", x.R.Set(new Cell('i', x.Ctx.GetInstantiatedMethod(visit, new Instantiation(i32)))).Count >= 2);
            mine.AddRange(Mine(x));
        }

        // A shared generic method discovered via MakeGenericMethod is not executable
        // until the runtime invoker is reached. The retained body then declares its cast.
        if (IlContext.CanonEnabled)
        {
            const string prefix = """
                using System;
                static class OpenCall
                {
                    public static object Cast<T>(object input) where T : class => (T)input;
                    static int Main(string[] args)
                    {
                        var arg = Type.GetType(args.Length == 0 ? "System.String" : args[0])!;
                        var method = typeof(OpenCall).GetMethod(nameof(Cast))!.MakeGenericMethod(new Type[] { arg });
                """;
            const string suffix = """
                    }
                }
                """;
            var metadata = ReachText(fw, prefix + "\nreturn method.GetGenericArguments().Length;\n" + suffix, "reflectOpenMetadata");
            var invoked = ReachText(fw, prefix + "\nreturn method.Invoke(null, new object[] { \"x\" }) is string ? 0 : 1;\n" + suffix, "reflectOpenInvoked");
            MethodDesc Shared(Reached x) => InstantiationSource.BindOpenReflectedMethod(M(T(x, "OpenCall"), "Cast"))!;
            var metaBody = Shared(metadata);
            var executableBody = Shared(invoked);
            c.True("open MakeGenericMethod metadata does not root a shared body",
                metadata.R.IsMarked(new OpenGenericNode(M(T(metadata, "OpenCall"), "Cast"))) && !metadata.R.IsLive(new MethodNode(metaBody)));
            c.True("reflection invocation marks its shared body and its cast failure helper in Scan",
                invoked.R.IsLive(new ReflectedInvocationNode(executableBody)) && invoked.R.IsLive(new MethodNode(executableBody)) &&
                invoked.R.LiveEdges.Any(e => e.From is MethodNode from && from.Method == executableBody &&
                    e.To is RuntimeHelperNode { Helper: var helper } &&
                    helper.OwningType == T(invoked, "DynTypes", "Il2Native.Runtime") && helper.GetName() == "CastFailed"));
        }

        // 797: MakeGenericType
        string graph1;
        {
            var x = Reach(fw, "f797_make_generic_type_flow");
            var box = T(x, "Box`1"); var pair = T(x, "Pair`2");
            bool Made(TypeDesc t) => x.R.IsMarked(new GeneratedNode(GenKind.ReflectionRecord, t));
            c.True("797 MakeGenericType of a constant definition over a typeof: that instance", Made(Inst(x, box, W(x, WellKnownType.Int32))));
            c.True("797 an argument chosen at run time: each it can be", Made(Inst(x, box, W(x, WellKnownType.Int64))) && Made(Inst(x, box, W(x, WellKnownType.String))));
            c.True("797 two arguments, and a definition and argument passed in", Made(Inst(x, pair, W(x, WellKnownType.Byte), W(x, WellKnownType.Char))) && Made(Inst(x, box, W(x, WellKnownType.Double))));
            c.True("797 Activator makes the made types: constructed, their overrides reached", x.R.IsMarked(new ConstructedNode(Inst(x, box, W(x, WellKnownType.Int64)))) && Marked(x, M(Inst(x, box, W(x, WellKnownType.Int64)), "ToString")));
            var typeId = M(T(x, "RuntimeType", "System"), "get_TypeId");
            c.True("797 the activation switch takes the Type's id: RuntimeType.get_TypeId, its receiver not known", Marked(x, typeId) && x.R.Value(new Cell('a', typeId, 0)).State == Val.S.Bottom);
            c.True("797 an argument the flow cannot follow: the open definition", x.R.IsMarked(new OpenGenericNode(box)) && !x.R.IsMarked(new OpenGenericNode(pair)));
            mine.AddRange(Mine(x));
            var sw = new StringWriter(); x.R.WriteGraph(sw); graph1 = sw.ToString();
        }

        c.True("798 no node of the reflect kinds lost a dependency when processed again" + (mine.Count > 0 ? ": " + string.Join("; ", mine.Take(5)) : ""), mine.Count == 0);

        {
            // (typeof's FromId argument is Range[0, Meta.ByRef-1]: with Sccp's mask fold the by-ref test in FromId folds, so a program
            // that only takes typeof never reaches ByRefOf; IL2NATIVE_NO_MASK_FOLD=1 gives the branch back)
            var x = ReachText(fw, "static class Program { static int Main() => typeof(Program).Name.Length + typeof(int).Name.Length; }", "r798b");
            var rt = x.Ctx.SystemModule.GetType("System"u8, "RuntimeType"u8)!;
            var fromId = M(rt, "FromId");
            var arg = x.R.Value(new Cell('a', fromId, 0));
            c.True($"798 typeof's FromId argument is a range below Meta.ByRef ({arg})", arg.ToString() == "0..1073741823");
            bool maskFold = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MASK_FOLD") != "1";
            c.True($"798 its by-ref branch folds: ByRefOf is {(Marked(x, M(rt, "ByRefOf")) ? "" : "not ")}marked", Marked(x, M(rt, "ByRefOf")) != maskFold);
        }

        {
            var x = Reach(fw, "f797_make_generic_type_flow", "f797_again");
            var sw = new StringWriter(); x.R.WriteGraph(sw);
            c.True("799 the same program gives the same graph twice", sw.ToString().Replace("[f797_again]", "[f797_make_generic_type_flow_reflect]") == graph1);
        }
    }
}
