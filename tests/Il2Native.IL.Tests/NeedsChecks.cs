using Il2Native.IL.Lower;
using Il2Native.IL.Reach;
using Il2Native.IL.Types;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

/// <summary>Lowering's dependencies declared to the whole-program fixed point
/// tests 760-769, on programs compiled against the framework with IL2NATIVE_DATAFLOW's engine and its check:
/// <list type="bullet">
/// <item>760: a program whose lowering asks for every kind of helper the IR's shape picks (bounds, divide, overflow, casts,
/// allocation, typeof, a static constructor's check, a P/Invoke's server, string from a span, an exception thrown and caught)
/// compiles with the check as a hard error (no request outside the fixed point) and prints what .NET prints;</item>
/// <item>761: with no lowering needs declared, the same program's requests are found by the check (the check is not empty);</item>
/// <item>762: a program whose memory plan needs the cycle groups' runtime: the plan's helpers are roots after the solve and the
/// engine resumes (2.5); no miss, and the output is .NET's;</item>
/// <item>763: a callee that never returns: its return is Top at the fixed point and lowering reads it as the engine did, so a
/// branch on the returned value is decided by neither, and the code it guards is neither marked nor lowered;</item>
/// <item>764: f794 (DynamicallyAccessedMembers places) lowered from the fixed point: reflection's sources are the engine's, so
/// what reflection asks of a type and writes into a field is in the facts lowering reads, and the output is .NET's;</item>
/// <item>765: a delegate's Invoke has a Bottom return: a method that returns null or what the delegate returns is not folded
/// to null (MethodBaseInvoker.InvokeWithNoArgs, under 764).</item>
/// </list></summary>
static class NeedsChecks
{
    const string Shapes = """
        using System;
        using System.Runtime.CompilerServices;
        static class Holder { public static readonly int[] Table = MakeTable(); static int[] MakeTable() { var t = new int[4]; for (int i = 0; i < 4; i++) t[i] = i * i; return t; } }
        static class P
        {
            [MethodImpl(MethodImplOptions.NoInlining)] static int Div(int a, int b) => a / b;
            [MethodImpl(MethodImplOptions.NoInlining)] static int Add(int a, int b) => checked(a + b);
            [MethodImpl(MethodImplOptions.NoInlining)] static object Pick(int i) => i == 0 ? "text" : (object)i;
            [MethodImpl(MethodImplOptions.NoInlining)] static int At(int[] a, int i) => a[i];
            static void Main(string[] args)
            {
                int n = args.Length + 7;
                Console.WriteLine(Div(n, 2));
                try { Console.WriteLine(Div(n, args.Length)); } catch (DivideByZeroException e) { Console.WriteLine(e.GetType().Name); }
                try { Console.WriteLine(Add(int.MaxValue, n)); } catch (OverflowException e) { Console.WriteLine(e.GetType().Name); }
                try { Console.WriteLine((string)Pick(1)); } catch (InvalidCastException e) { Console.WriteLine(e.GetType().Name); }
                try { Console.WriteLine(At(new int[n], n)); } catch (IndexOutOfRangeException e) { Console.WriteLine(e.GetType().Name); }
                Console.WriteLine(Holder.Table[3]);
                Console.WriteLine(typeof(P).Name);
                var chars = new char[] { 'a', 'b', 'c' };
                Console.WriteLine(new ReadOnlySpan<char>(chars).ToString());
                object boxed = chars[1];
                Console.WriteLine(boxed);
                string? s = args.Length > 5 ? "x" : null;
                try { Console.WriteLine(s!.Length); } catch (NullReferenceException e) { Console.WriteLine(e.GetType().Name); }
            }
        }
        """;
    const string ShapesOut = "3\nDivideByZeroException\nOverflowException\nInvalidCastException\nIndexOutOfRangeException\n9\nP\nabc\nb\nNullReferenceException\n";

    const string Cycle = """
        using System;
        sealed class Node { public Node? Next; public int V; }
        static class P
        {
            static void Main()
            {
                int sum = 0;
                for (int i = 0; i < 10; i++) { var a = new Node { V = i }; var b = new Node { V = 1, Next = a }; a.Next = b; sum += a.Next.V + b.Next!.V; }
                Console.WriteLine(sum);
            }
        }
        """;

    const string Never = """
        using System;
        using System.Runtime.CompilerServices;
        static class P
        {
            [MethodImpl(MethodImplOptions.NoInlining)] static int Fail(string s) => throw new InvalidOperationException(s);
            [MethodImpl(MethodImplOptions.NoInlining)] static string OnlyAfterFail(int v) => "never " + v;
            [MethodImpl(MethodImplOptions.NoInlining)] static void Run() { if (Fail("stop") == 1) Console.WriteLine(OnlyAfterFail(1)); }
            static void Main()
            {
                try { Run(); }
                catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
            }
        }
        """;

    const string DelegateReturn = """
        using System;
        using System.Runtime.CompilerServices;
        static class P
        {
            static Func<object?> F = () => "made";
            [MethodImpl(MethodImplOptions.NoInlining)] static object? Call(int n) { if (n > 5) return null; return F(); }
            static void Main(string[] args) { Console.WriteLine(Call(args.Length) ?? "null"); }
        }
        """;

    const string DamOut = "parameter: A1,B1 | A2,S2\nfield: A3=3,B3=three\ngeneric: Hello,Twice,get_Secret hello from G1 42\nwritten: five nine\nvalue: 2 22\n";

    public static void Run(Checks c)
    {
        c.Section("lowering's dependencies declared to the dataflow engine");
        var dir = RuntimePrograms.Dir();
        if (dir == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }

        CheckGroupAlternatives(c, dir);
        CheckReflectiveVectorWitness(c, dir);
        CheckUniversalVectorWitness(c, dir);
        CheckMetadataRankWithoutAllocation(c, dir);
        CheckPreinitBoxWitness(c, dir);
        CheckBoxSiteIdentity(c, dir);
        CheckCanonicalCastDependencies(c, dir);

        // The stub has no cycle-group runtime. A default planned build must not restart
        // merely to discover its already configured keeper family.
        var stub = Path.Combine(Build.Dir, "needs-stub-fw");
        Directory.CreateDirectory(stub);
        var stubLibrary = Path.Combine(stub, "System.Private.CoreLib.dll");
        if (!File.Exists(stubLibrary)) File.Copy(Build.CoreLib(), stubLibrary);
        var (singleScan, single) = Compile(stub, "n759_no_plan_feedback",
            "static class P { static void Main() { } }", cm => cm.DataflowCheck = "1");
        c.True("759 the configured keeper family needs no return from solve to scan",
            singleScan != null && single!.DataflowResumes == 0 && single.DataflowRequests == 0);

        var (shapes, sc) = Compile(dir, "n760", Shapes, cm => cm.DataflowCheck = "1");
        c.True($"760 every helper the IR's shape asks for is declared ({sc?.DataflowPrimaryMisses} misses)", shapes != null && sc!.DataflowMisses == 0);
        if (shapes != null) c.Eq("760 the program prints what .NET prints", EndToEnd.Run(shapes, "n760", false), ShapesOut);

        var (_, nc) = Compile(dir, "n761", Shapes, cm => { cm.DataflowCheck = null; cm.DataflowNoNeeds = true; });
        c.True($"761 with no lowering needs declared the check finds the requests ({nc?.DataflowRequests} by marked code or generated parts, in any lowering: the engine resumes from some)", nc != null && nc.DataflowRequests > 0);

        var (cycle, cc) = Compile(dir, "n762", Cycle, cm => cm.DataflowCheck = "1");
        c.True($"762 the plan's helpers are roots after the solve: the engine resumed ({cc?.DataflowResumes}) and nothing was missed", cycle != null && cc!.DataflowResumes >= 1 && cc.DataflowMisses == 0);
        if (cycle != null) c.Eq("762 the program prints what .NET prints", EndToEnd.Run(cycle, "n762", false), "55\n");

        var list = Path.Combine(Build.Dir, "n763.funcs");
        var old = Environment.GetEnvironmentVariable("IL2NATIVE_IL_LIST_FUNCS");
        Environment.SetEnvironmentVariable("IL2NATIVE_IL_LIST_FUNCS", list);
        byte[]? never;
        try { (never, _) = Compile(dir, "n763", Never, cm => cm.DataflowCheck = "1"); }
        finally { Environment.SetEnvironmentVariable("IL2NATIVE_IL_LIST_FUNCS", old); }
        var funcs = File.Exists(list) ? File.ReadAllText(list) : "";
        var mine = string.Join(", ", funcs.Split('\n').Where(l => l.Contains("[n763]")).Select(l => l.Trim()));
        c.True($"763 a callee that never returns: the code a branch on its return guards is not lowered ({mine})", never != null && funcs.Contains("P.Fail(") && !funcs.Contains("OnlyAfterFail"));
        if (never != null) c.Eq("763 the program prints what .NET prints", EndToEnd.Run(never, "n763", false), "stop\n");

        var (dam, _) = Compile(dir, "n764", File.ReadAllText(Build.Here("FrameworkPrograms/f794_dam_places.cs")), cm => { });
        c.True("764 f794 lowered from the fixed point compiles", dam != null);
        if (dam != null) c.Eq("764 f794 lowered from the fixed point prints what .NET prints", EndToEnd.Run(dam, "n764", false), DamOut);

        var (del, _) = Compile(dir, "n765", DelegateReturn, cm => cm.DataflowCheck = "1");
        c.True("765 a method returning null or a delegate's return compiles with the check", del != null);
        if (del != null) c.Eq("765 the delegate's return is not folded to null", EndToEnd.Run(del, "n765", false), "made\n");

        var nullable = File.ReadAllText(Build.Here("FrameworkPrograms/f138_dynamic_invoke_nullable.cs"));
        var (dyn, dc) = Compile(dir, "n766_delegates", nullable, cm => cm.DataflowCheck = "1");
        c.True("766 dynamic delegate conversion makes no late lowering requests, including abandoned rounds",
            dyn != null && dc!.DataflowRequests == 0);
        if (dyn != null) c.Eq("766 dynamic invocation and nullable conversion match .NET",
            EndToEnd.Run(dyn, "n766_delegates", false), Build.Oracle("n766_delegates_dotnet", nullable));

        const string arityOnly = """
            using System;
            delegate int D(int? v);
            static class P
            {
                static int Take(int? v) => v.GetValueOrDefault();
                static void Main() => Console.WriteLine(Il2Native.Runtime.Rt.DelegateArity(new D(Take)));
            }
            """;
        var (arity, ac) = Compile(dir, "n767_delegate_arity", arityOnly, cm => { cm.DataflowCheck = "1"; cm.KeepLowerer = true; });
        c.True("767 asking only for delegate arity needs no conversion or invocation thunk",
            arity != null && ac!.DataflowRequests == 0 && ac.Lowerer != null &&
            !ac.Lowerer.Module.Functions.Any(f => f.Name.StartsWith("delegate dynamic ", StringComparison.Ordinal)));
        if (arity != null) c.Eq("767 the arity table still reports the signature's arity",
            EndToEnd.Run(arity, "n767_delegate_arity", false), "1\n");
    }

    static void CheckCanonicalCastDependencies(Checks c, string framework)
    {
        if (!IlContext.CanonEnabled) return;
        const string name = "canonical_cast_dependencies";
        const string source = """
            static class Tests<T> where T : class
            {
                public static object Cast(object value) => (T)value;
                public static bool Test(object value) => value is T;
                public static object Fixed(object value) => (string)value;
            }
            static class P { static void Main() { } }
            """;
        var refs = Directory.GetFiles(framework, "*.dll");
        var dll = Build.Compile(name, [source], refs, dir: Path.Combine(Build.Dir, name));
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var definition = (MetadataType)ctx.Load(name).GetType(""u8, "Tests`1"u8);
        var shared = ctx.GetInstantiatedType(definition, new Instantiation(ctx.CanonType));
        void Check(string methodName, bool instance, bool failure)
        {
            var def = definition.GetMethods().Single(m => m.GetName() == methodName);
            var method = ctx.GetMethodForInstantiatedType(def, shared);
            var scan = MethodSource.Probe(new IlCompiler(ctx, TestConfiguration.BuildTarget()), [method]);
            var helpers = scan.LiveEdges.Where(e => e.From is MethodNode from && from.Method == method &&
                    e.To is RuntimeHelperNode { Helper.OwningType: MetadataType owner } &&
                    owner.Module == ctx.SystemModule && owner.GetNamespace() == "Il2Native.Runtime" && owner.GetName() == "DynTypes")
                .Select(e => ((RuntimeHelperNode)e.To).Helper.GetName()).ToHashSet();
            c.Eq(methodName + " declares shared instance-test helper", helpers.Contains("IsInstance"), instance);
            c.Eq(methodName + " declares shared cast failure only when required", helpers.Contains("CastFailed"), failure);
        }
        Check("Cast", instance: true, failure: true);
        Check("Test", instance: true, failure: false);
        Check("Fixed", instance: false, failure: false);
    }

    static void CheckPreinitBoxWitness(Checks c, string framework)
    {
        if (Il2Native.IL.Lower.Preinit.PreinitManager.Off) return;
        const string name = "n769_preinit_box";
        const string source = """
            using System;
            interface IStamp { int Number(); }
            readonly struct Stamp(int value) : IStamp { public int Number() => value; }
            readonly struct InlineStamp(int value) { public readonly int Value = value; }
            static class Storage
            {
                public static readonly IStamp Value = new Stamp(73);
                public static readonly InlineStamp Inline = new InlineStamp(11);
            }
            static class P { static void Main() => Console.WriteLine(Storage.Value.Number()); }
            """;
        var refs = Directory.GetFiles(framework, "*.dll");
        var dll = Build.Compile(name, [source], refs, dir: Path.Combine(Build.Dir, "box-scan"));
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var module = ctx.Load(name);
        var stamp = module.GetType(""u8, "Stamp"u8);
        var host = new IlCompiler(ctx, TestConfiguration.BuildTarget());
        var scan = MethodSource.Probe(host, [module.EntryPoint!]);
        c.True("769 the initialized boxed value declares its concrete receiver during Scan",
            scan.IsMarked(new ConstructedNode(stamp)) &&
            scan.NodesOf<MethodNode>().Any(n => n.Method.OwningType == stamp && n.Method.GetName() == "Number"));
        c.True("769 an inline value in the same image is not a constructed receiver",
            !scan.IsMarked(new ConstructedNode(module.GetType(""u8, "InlineStamp"u8))));
        var (wasm, _) = Compile(framework, name + "_build", source, _ => { });
        c.True("769 a dispatch on the preinitialized box compiles", wasm != null);
        if (wasm != null)
            c.Eq("769 a dispatch on the preinitialized box matches .NET", EndToEnd.Run(wasm, name, false), Build.Oracle(name + "_oracle", source));
    }

    static void CheckReflectiveVectorWitness(Checks c, string framework)
    {
        var source = File.ReadAllText(Build.Here("FrameworkPrograms/f174_array_createinstance_setvalue.cs"));
        var (wasm, compiler) = Compile(framework, "n768_reflective_vector", source, cm => cm.DataflowCheck = "1");
        c.True("768 a vector element flowing through a Type parameter needs no late allocation or dispatch request",
            wasm != null && compiler!.DataflowRequests == 0);
        if (wasm != null) c.Eq("768 reflective vector creation and enumeration match .NET",
            EndToEnd.Run(wasm, "n768_reflective_vector", false), Build.Oracle("n768_reflective_vector_dotnet", source));

        if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFLECTED_ARRAYS") == "1") return;
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(Directory.GetFiles(framework, "*.dll"));
        ctx.SetCoreLib();
        var create = ctx.GetWellKnownType(WellKnownType.Array).GetMethods().Single(m =>
            m.GetName() == "CreateInstance" && m.Signature.Length == 2 &&
            m.Signature[1].IsWellKnownType(WellKnownType.Int32));
        var query = ctx.SystemModule.GetType("System"u8, "Type"u8)!.GetMethods().First(m => m.GetName() == "MakeArrayType");
        var element = Val.TypeObject(ctx.GetWellKnownType(WellKnownType.Int32));
        var ranked = ctx.GetWellKnownType(WellKnownType.Array).GetMethods().Single(m =>
            m.GetName() == "CreateInstance" && m.Signature.Length == 3 &&
            m.Signature[1].IsWellKnownType(WellKnownType.Int32) &&
            m.Signature[2].IsWellKnownType(WellKnownType.Int32));
        c.True("Scan's ranked array rule distinguishes empty legal allocations from guaranteed failure",
            ArrayTypeNameFacts.KnownReflectiveArrayConstruction(ranked, [element, Val.Of(0), Val.Of(2)]) is { Rank: 2, IsSzArray: false } &&
            ArrayTypeNameFacts.KnownReflectiveArrayConstruction(ranked, [element, Val.Of(2), Val.Of(-1)]) == null &&
            ArrayTypeNameFacts.KnownReflectiveArrayConstruction(ranked, [element, Val.Of(2)]) == null);
        c.True("768 an actual vector allocation has a typed witness; metadata lookup and guaranteed failure do not",
            ArrayTypeNameFacts.KnownReflectiveArrayConstruction(create, [element, Val.Of(0)])?.ElementType == ctx.GetWellKnownType(WellKnownType.Int32) &&
            ArrayTypeNameFacts.KnownReflectiveArrayConstruction(create, [element, Val.Of(-1)]) == null &&
            ArrayTypeNameFacts.KnownReflectiveArrayConstruction(query, [element, Val.Of(0)]) == null);
    }

    static void CheckBoxSiteIdentity(Checks c, string framework)
    {
        const string source = """
            using System;
            namespace System.Runtime.CompilerServices
            {
                internal static class RuntimeHelpers
                {
                    internal static int InternalBoxValue() => 42;
                }
            }
            internal static class P
            {
                static void Main() =>
                    Console.WriteLine(System.Runtime.CompilerServices.RuntimeHelpers.InternalBoxValue());
            }
            """;
        const string name = "box_site_identity";
        var refs = Directory.GetFiles(framework, "*.dll");
        var dll = Build.Compile(name, [source], refs, dir: Path.Combine(Build.Dir, name));
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var shadow = ctx.Load(name).GetType("System.Runtime.CompilerServices"u8, "RuntimeHelpers"u8)
            .GetMethods().Single(m => m.GetName() == "InternalBoxValue");
        var runtime = ctx.SystemModule.GetType("System.Runtime.CompilerServices"u8, "RuntimeHelpers"u8)
            .GetMethods().First(m => m.GetName() == "InternalBoxValue");
        c.True("An unrelated same-name method does not declare runtime boxing",
            !Il2Native.IL.Memory.Solver.IsBoxFromIdSite(shadow));
        c.True("The runtime's actual type-ID boxing method still declares boxing",
            Il2Native.IL.Memory.Solver.IsBoxFromIdSite(runtime));
        var (wasm, _) = Compile(framework, name + "_run", source, _ => { });
        c.True("Ordinary same-name helper compiles", wasm != null);
        if (wasm != null)
            c.Eq("Ordinary same-name helper matches .NET", EndToEnd.Run(wasm, name, false), Build.Oracle(name, source));
    }


    static void CheckUniversalVectorWitness(Checks c, string framework)
    {
        bool universal = IlContext.UniversalActive && !ArrayTypeNameFacts.ScanDynamicTypesDisabled &&
            !ArrayTypeNameFacts.UniversalArraysDisabled && !ArrayTypeNameFacts.ReflectedArraysDisabled;
        bool canonical = ArrayTypeNameFacts.CanonicalVectorFamilyEnabled;
        if (!universal && !canonical) return;
        const string source = """
            using System;
            static class P
            {
                static Type Element(string[] args) => args.Length == 0 ? typeof(string) : typeof(int);
                static void Main(string[] args)
                {
                    var array = Array.CreateInstance(Element(args), 2);
                    Console.WriteLine(array.Length + ":" + array.GetType().GetElementType());
                }
                public static Type Metadata(string[] args) => Element(args).MakeArrayType();
                public static Array Fault(string[] args) => Array.CreateInstance(Element(args), -1);
            }
            """;
        const string name = "unknown_vector_allocation";
        var refs = Directory.GetFiles(framework, "*.dll");
        var dll = Build.Compile(name, [source], refs, dir: Path.Combine(Build.Dir, "universal-vector-scan"));
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var module = ctx.Load(name);
        var type = module.GetType(""u8, "P"u8);
        void CheckWitness(MethodDesc root, bool expect)
        {
            var scan = MethodSource.Probe(new IlCompiler(ctx, TestConfiguration.BuildTarget()), [root]);
            if (universal)
                c.Eq("Universal vector witness: " + root.GetName(), scan.LiveEdges.Any(edge =>
                    Equals(edge.To, new ConstructedNode(ctx.UniversalCanonType.MakeArrayType())) &&
                    edge.Reason == "universal vector for a reachable reflective allocation"), expect);
            if (canonical)
            {
                const string reason = "canonical vector for a reachable reflective allocation";
                c.Eq("Canonical vector witness: " + root.GetName(), scan.LiveEdges.Any(edge =>
                    Equals(edge.To, new ConstructedNode(ctx.CanonType.MakeArrayType())) && edge.Reason == reason), expect);
                c.Eq("Canonical vector runtime witness: " + root.GetName(), scan.LiveEdges.Any(edge =>
                    edge.To is RuntimeHelperNode { Helper: var helper } && helper.GetName() == "NewDynArray" &&
                    edge.Reason == reason), expect);
                if (!ArrayTypeNameFacts.MadePointersDisabled)
                    c.Eq("Canonical pointer vector witness: " + root.GetName(), scan.LiveEdges.Any(edge =>
                        Equals(edge.To, new ConstructedNode(ctx.CanonType.MakePointerType().MakeArrayType())) &&
                        edge.Reason == "canonical pointer vector for a reachable reflective allocation"), expect);
            }
        }
        CheckWitness(module.EntryPoint!, true);
        CheckWitness(type.GetMethods().Single(m => m.GetName() == "Metadata"), false);
        CheckWitness(type.GetMethods().Single(m => m.GetName() == "Fault"), false);
        var (wasm, _) = Compile(framework, name + "_run", source, _ => { });
        c.True("Unknown element vector compiles", wasm != null);
        if (wasm != null)
            c.Eq("Unknown element vector matches .NET", EndToEnd.Run(wasm, name, false), Build.Oracle(name, source));
    }

    static void CheckMetadataRankWithoutAllocation(Checks c, string framework)
    {
        const string source = """
            using System;
            sealed class MetadataRankOnly {}
            sealed class FrozenRankOnly {}
            static class Program
            {
                static void Main(string[] args)
                {
                    var type = typeof(MetadataRankOnly).MakeArrayType(2 + args.Length);
                    Console.WriteLine(type.FullName + ":" + type.GetArrayRank());
                    var exact = typeof(FrozenRankOnly).MakeArrayType(7);
                    Console.WriteLine(exact.FullName + ":" + exact.GetArrayRank());
                }
            }
            """;
        const string name = "metadata_rank_without_allocation";
        var (wasm, compiler) = Compile(framework, name, source, cm => cm.KeepLowerer = true);
        c.True("a rank lookup preserves a metadata record without constructing that array",
            wasm != null && compiler?.Lowerer is { } lower &&
            compiler.FinalTypes.Values.OfType<ArrayType>().Any(a =>
                a.Rank == 2 && a.ElementType is MetadataType element && element.GetName() == "MetadataRankOnly" && lower.HasMetadataOnlyMdArray(a)));
        c.True("a frozen exact rank-seven type gets metadata but no physical layout",
            wasm != null && compiler?.Lowerer is { } exactLower &&
            compiler.FinalTypes.Values.OfType<ArrayType>().Any(a =>
                a.Rank == 7 && a.ElementType is MetadataType element && element.GetName() == "FrozenRankOnly" && exactLower.HasMetadataOnlyMdArray(a)));
        if (wasm != null)
            c.Eq("a metadata-only ranked array lookup matches .NET", EndToEnd.Run(wasm, name, false), Build.Oracle(name, source));
    }

    static void CheckGroupAlternatives(Checks c, string framework)
    {
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(Directory.GetFiles(framework, "*.dll"));
        ctx.SetCoreLib();
        var compiler = new IlCompiler(ctx, TestConfiguration.BuildTarget());
        var engine = new Engine([new LoweringNeedsSource(compiler)]);
        engine.Root(new RootNode("family declaration fixture"), "root");
        var scan = engine.Run();
        var key = new KeyNode(IlCompiler.PlanGroups);
        var methods = scan.Set(IlCompiler.FamilyDeclarations(key.Key)).Cast<MethodDesc>().ToArray();
        if (Il2Native.IL.Memory.StoreKinds.Off)
        {
            c.True("disabled groups declare no runtime alternatives", methods.Length == 0);
            return;
        }
        c.True("scan declares concrete group helper identities without making them live",
            methods.Any(m => m.GetName() == "ArenaLink") && methods.All(m => !scan.IsMarked(new RuntimeHelperNode(m))));
        engine.Root(key, "the selected group family");
        var selected = engine.Run();
        c.True("legacy activation uses precisely the declared identities and leaves the predecessor unchanged",
            !scan.IsMarked(key) && selected.IsMarked(key) && methods.All(m => selected.IsMarked(new RuntimeHelperNode(m))) &&
            selected.Set(IlCompiler.FamilyDeclarations(key.Key)).SequenceEqual(methods));
    }

    /// <summary>A program compiled against the framework with the dataflow engine (null: the compile failed, its error printed).</summary>
    static (byte[]? Wasm, IlCompiler? Compiler) Compile(string dir, string name, string source, Action<IlCompiler> set)
    {
        try
        {
            var refs = Directory.GetFiles(dir, "*.dll");
            var dll = Build.Compile(name, [source], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(dir, "System.Private.CoreLib.dll")).ToArray());
            var ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(refs.Append(dll));
            ctx.SetCoreLib();
            var entry = ctx.Load(name).EntryPoint!;
            var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
            if (File.Exists(Path.Combine(dir, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(dir, "il2native.natives.txt"));
            set(comp);
            return (comp.Compile(entry), comp);
        }
        catch (Exception e) { Console.WriteLine("   " + name + ": " + e.Message.Split('\n').Take(12).Aggregate((a, b) => a + "\n   " + b)); return (null, null); }
    }
}
