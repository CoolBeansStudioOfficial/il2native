using Internal.TypeSystem;
using Il2Native.IL.Ir;
using Il2Native.IL.Lower;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;

namespace Il2Native.IL.Tests;

/// <summary>Values inside the whole-program fixed point, tests 770-779: small
/// programs against the framework, reached by the engine with its monotonicity check on (in log mode, so that every
/// violation is seen). Each fact has a negative twin, where the fact does not hold and .NET's error path stays. What each asserts:
/// <list type="bullet">
/// <item>770: a constant through nine returns (each call with an effect) makes the error path behind it unreached, and
/// hello world's console error path (the errno exception behind a write's result) is not reached either (ranges and native
/// facts); 771: with an input-dependent return the error path is reached;</item>
/// <item>772: a castclass and an isinst whose operand is only ever one exact type are proved; 773: one whose operand is
/// either of two types is kept;</item>
/// <item>774: a constant through a virtual call reaches the only implementation's argument, and through an implementation of
/// two slots (a virtual and an interface method) when both pass it; 775: a second site with another value, or a second slot's
/// site with another value, keeps the error path;</item>
/// <item>776: a format whose argument goes from null to a boxed int, 777: a condition that is Top only behind a callee that
/// always throws: no violation of the check;</item>
/// <item>766: Type's == of two known type objects folds through an argument; its twin, called with two types, keeps both paths;</item>
/// <item>767: a virtual call on a receiver of one exact class is that class's implementation, called directly: an override only
/// such calls would reach is not marked; its twin (a receiver of two classes) keeps both; GetType() is a RuntimeType;</item>
/// <item>768: the receiver of an implementation reached through a slot is one of the constructed types the slot resolves to it
/// on: an implementation one class alone inherits calls on it directly, its twin (inherited by two) keeps both;</item>
/// <item>769: o.GetType().ToString() is the name of the object's type, without the RuntimeType (TypeNameIdiom);</item>
/// <item>778: a type test against a canonical form in shared code is never proved (it filters as object);</item>
/// <item>779: a primitive's method called in a block that runs only once a late condition is known: its receiver is
/// contributed once the block runs, never Bottom before (no contribution rises), and its twin, never run, contributes none.</item>
/// </list>
/// The output of each program is compared with .NET's by FrameworkPrograms f770-f779.</summary>
static class ValuesDataflowChecks
{
    sealed record Reached(Result R, IReadOnlyList<string> Violations, Dictionary<(string Method, int Offset), bool> Casts)
    {
        public bool Marked(string method) => R.NodesOf<MethodNode>().Any(n => n.Method.ToString()!.Contains(method, StringComparison.Ordinal));
        /// <summary>The value of argument i of the marked method whose name has <paramref name="method"/> (Top: none).</summary>
        public Val Arg(string method, int i)
        {
            foreach (var n in R.NodesOf<MethodNode>()) if (n.Method.ToString()!.Contains(method, StringComparison.Ordinal)) return R.Value(new Cell('a', n.Method, i));
            return Val.Top;
        }
        public bool Live(string method) => R.LiveNodes.OfType<MethodNode>().Any(n => n.Method.ToString()!.Contains(method, StringComparison.Ordinal));
        /// <summary>The casts in a method whose name has <paramref name="method"/>: each one's verdict in its last solve.</summary>
        public List<bool> CastsIn(string method) => Casts.Where(kv => kv.Key.Method.Contains(method, StringComparison.Ordinal)).OrderBy(kv => kv.Key.Offset).Select(kv => kv.Value).ToList();
    }

    /// <summary>A reach with the console text rule off (Console's stock StreamWriter), and the switch put back.</summary>
    static T With<T>(Func<T> f)
    {
        bool old = ConsoleIdiom.TextOff;
        ConsoleIdiom.TextOff = true;
        try { return f(); }
        finally { ConsoleIdiom.TextOff = old; }
    }

    /// <summary>A reach with Sccp's type equality fold off, and the switch put back.</summary>
    static T WithNoTypeEquality<T>(Func<T> f)
    {
        bool old = Sccp.NoTypeEqualityFold;
        Sccp.NoTypeEqualityFold = true;
        try { return f(); }
        finally { Sccp.NoTypeEqualityFold = old; }
    }

    static T WithNoTypeNameIdiom<T>(Func<T> f)
    {
        bool old = TypeNameIdiom.Off;
        TypeNameIdiom.Off = true;
        try { return f(); }
        finally { TypeNameIdiom.Off = old; }
    }

    static T WithNoImplReceivers<T>(Func<T> f)
    {
        bool old = DispatchFacts.NoImplReceivers;
        DispatchFacts.NoImplReceivers = true;
        try { return f(); }
        finally { DispatchFacts.NoImplReceivers = old; }
    }

    static T WithNoExactDevirt<T>(Func<T> f)
    {
        bool old = ProgramFacts.NoExactDevirt;
        ProgramFacts.NoExactDevirt = true;
        try { return f(); }
        finally { ProgramFacts.NoExactDevirt = old; }
    }

    /// <summary>The program reached by the engine (as IL2NATIVE_DATAFLOW=1 reaches it), its check in log mode.</summary>
    static Reached Reach(string fw, string name, string source)
    {
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile(name, [source], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var entry = ctx.Load(name).EntryPoint!;
        var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget());
        if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
        var casts = new Dictionary<(string, int), bool>();
        var old = Console.Error;
        Console.SetError(new StringWriter());
        Sccp.CastObserver = (m, at, proved) => { lock (casts) casts[(m.ToString()!, at)] = proved; };
        Result r;
        try { r = MethodSource.Probe(comp, [entry], options: new EngineOptions { Check = true, CheckLog = true, CheckPrint = false }); }
        finally { Sccp.CastObserver = null; Console.SetError(old); }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_VALUES_TESTS_SHOW") is { Length: > 0 } show)
            foreach (var n in r.NodesOf<MethodNode>().Where(n => n.Method.ToString()!.Contains(show, StringComparison.Ordinal)))
            {
                Console.WriteLine($"   {name}: {(r.IsLive(n) ? "live" : "not live")} {n.Method}");
                if (Environment.GetEnvironmentVariable("IL2NATIVE_VALUES_TESTS_READS") == "1") foreach (var rd in r.Reads(n)) Console.WriteLine($"      read {rd.Cell.Kind} {rd.Cell.Key} {rd.Cell.Index} = {rd.Answer}");
            }
        return new Reached(r, r.NotMonotone, casts);
    }

    static string Program(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FrameworkPrograms", file));

    static void Clean(Checks c, string what, Reached r) =>
        c.True(what + ": the check is clean" + (r.Violations.Count > 0 ? " (" + r.Violations[0] + ")" : ""), r.Violations.Count == 0);

    public static void Run(Checks c)
    {
        c.Section("dataflow values: facts inside the fixed point (770-779)");
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }

        // 770/771: nine returns
        var chain = Reach(fw, "v770", Program("f770_values_chain.cs"));
        c.True("770 a constant through nine returns: A8..A0 are marked", chain.Marked("Program.A8()") && chain.Marked("Program.A0()"));
        c.True("770 a constant through nine returns: the error path behind it (FailA) is not marked", !chain.Marked("Program.FailA("));
        c.True("771 twin: an input-dependent return keeps the error path (FailB is marked)", chain.Marked("Program.FailB("));
        Clean(c, "770", chain);
        // (Console's stock writer, whose stream write has the errno path: the console text rule off, IdiomDataflowChecks 780t)
        var hello = With(() => Reach(fw, "v770h", "static class Program { static void Main() { System.Console.WriteLine(42); } }"));
        c.True("770 hello world: the console's errno exception (Interop.GetIOException) is not marked", !hello.Marked("Interop.GetIOException("));
        c.True("770 hello world: the write itself is live", hello.Live("Interop+Sys.Write("));
        c.True("770 hello world: 42's culture path (NumberFormatInfo.GetInstance) is not marked", !hello.Marked("NumberFormatInfo.GetInstance("));
        Clean(c, "770 hello world", hello);

        // 772/773: casts
        var cast = Reach(fw, "v772", Program("f772_values_cast.cs"));
        var a = cast.CastsIn("Program.CastA(");
        c.True("772 a cast proved: CastA's castclass and isinst are proved" + $" ({string.Join(",", a)})", a.Count == 2 && a.All(x => x));
        var b = cast.CastsIn("Program.CastB(");
        c.True("773 twin: CastB's castclass (a Dog or a Cat) is kept" + $" ({string.Join(",", b)})", b.Count == 1 && !b[0]);
        Clean(c, "772", cast);

        // 774/775: a constant through dispatch
        var disp = Reach(fw, "v774", Program("f774_values_dispatch.cs"));
        c.True("774 a constant through a virtual call: Sq.Run's error path (FailC) is not marked", disp.Marked("Sq.Run(") && !disp.Marked("Program.FailC("));
        c.True("774 through two slots of one implementation: Both.Go's error path (FailE) is not marked", disp.Marked("Both.Go(") && !disp.Marked("Program.FailE("));
        c.True("775 twin: a second site with another value keeps P2.Run's error path (FailD)", disp.Marked("Program.FailD("));
        c.True("775 twin: a second slot's site with another value keeps Mixed.Go's error path (FailF)", disp.Marked("Program.FailF("));
        Clean(c, "774", disp);

        // 776/777: the check stays clean
        Clean(c, "776 a format argument from null to a boxed int", Reach(fw, "v776", Program("f776_values_format_box.cs")));
        var top = Reach(fw, "v777", Program("f777_values_top_throw.cs"));
        Clean(c, "777 a condition Top behind a callee that always throws", top);
        c.True("777 the callee is marked and live", top.Live("Program.Never("));

        // 778: canonical filters. The importer makes each instantiation's body here (Is<Dog>, Is<string>), so the proofs it
        // gives are of exact types and must be the true ones; a canonical target (shared code, the universal canon and
        // the run-time types over it) is never proved, whatever the operand
        var canon = Reach(fw, "v778", Program("f778_values_canonical_filters.cs"));
        c.Eq("778 Is<Dog>(a Dog) proved, Is<string>(a Dog) kept", string.Join(",", canon.CastsIn("Program.Is<Dog>").Concat(canon.CastsIn("Program.Is<string>"))), "True,False");
        c.Eq("778 IsList<string>(a List<string>) proved, IsList<object>(a List<string>) kept", string.Join(",", canon.CastsIn("Program.IsList<string>").Concat(canon.CastsIn("Program.IsList<object>"))), "True,False");
        c.True("778 no type test in a canonical body is proved", canon.Casts.Where(kv => kv.Key.Method.Contains("__Canon", StringComparison.Ordinal)).All(kv => !kv.Value));
        {
            var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(Directory.GetFiles(fw, "*.dll"));
            ctx.SetCoreLib();
            var str = ctx.GetWellKnownType(Internal.TypeSystem.WellKnownType.String);
            var list = (Internal.TypeSystem.MetadataType)ctx.SystemModule.GetType("System.Collections.Generic"u8, "List`1"u8);
            var exact = Val.Exact(str);
            c.True("778 a cast of an exact string to __Canon is not proved", !Sccp.CastProven(exact, ctx.CanonType));
            c.True("778 a cast of an exact string to __UniversalCanon is not proved", !Sccp.CastProven(exact, ctx.UniversalCanonType));
            c.True("778 a cast of an exact List<string> to List<__Canon> is not proved", !Sccp.CastProven(Val.Exact(list.MakeInstantiatedType(str)), list.MakeInstantiatedType(ctx.CanonType)));
            c.True("778 a cast of an exact List<__Canon> to object is not proved (its instances are made at run time)", !Sccp.CastProven(Val.Exact(list.MakeInstantiatedType(ctx.CanonType)), ctx.GetWellKnownType(Internal.TypeSystem.WellKnownType.Object)));
            c.True("778 the same casts of exact types are proved", Sccp.CastProven(exact, ctx.GetWellKnownType(Internal.TypeSystem.WellKnownType.Object)) && Sccp.CastProven(Val.Exact(list.MakeInstantiatedType(str)), list.MakeInstantiatedType(str)));
            c.Eq("778 a canonical parameter filters a dispatched value as object (not exact)", DispatchFacts.Declared(exact, ctx.CanonType).ToString(), Val.NonNull.ToString());
        }
        Clean(c, "778", canon);

        // 766: Type's == of two known type objects folds (Sccp.TypeEquality): Pick(typeof(A)) never reaches B.Boom, and a provider
        // asked for one format type never reaches its other branch; Either, called with both, keeps both
        var teq = Reach(fw, "v766", Program("f766_values_type_equality.cs"));
        Clean(c, "766", teq);
        c.True("766 typeof(A) == typeof(B) through an argument folds: B.Boom and C.Other are not marked", !teq.Marked("B.Boom(") && !teq.Marked("C.Other(") && teq.Live("Program.Pick("));
        c.True("766 twin: Either is called with both types, both paths stay (D.NotA is live)", teq.Live("Program.Either(") && teq.Live("D.NotA("));
        var teqOff = WithNoTypeEquality(() => Reach(fw, "v766n", Program("f766_values_type_equality.cs")));
        c.True("766 IL2NATIVE_NO_TYPE_EQUALITY_FOLD: B.Boom is marked", teqOff.Marked("B.Boom("));
        // 767: devirtualization by exact type (ProgramFacts.Devirtualize): every Speak receiver is a Dog, so Cat.Speak is never marked
        // though Cat is constructed; Eat's receiver is a Dog or a Cat (the twin: both live); GetType().ToString() is RuntimeType's
        var dvt = Reach(fw, "v767", Program("f767_values_exact_devirt.cs"));
        Clean(c, "767", dvt);
        c.True("767 Speak on an exact Dog: Dog.Speak live, Cat.Speak not marked", dvt.Live("Dog.Speak(") && !dvt.Marked("Cat.Speak(") && dvt.Live("Cat..ctor("));
        c.True("767 twin: Eat on a Dog or a Cat keeps both", dvt.Live("Dog.Eat(") && dvt.Live("Cat.Eat("));
        // (with the type name idiom the RuntimeType's ToString becomes TypeInfo.ObjectTypeName: the devirtualization is seen without it)
        var dvtNames = WithNoTypeNameIdiom(() => Reach(fw, "v767t", Program("f767_values_exact_devirt.cs")));
        c.True("767 GetType() is a RuntimeType: Noisy.ToString is not marked, RuntimeType.ToString is live", !dvtNames.Marked("Noisy.ToString(") && dvtNames.Live("RuntimeType.ToString("));
        c.True("769 GetType().ToString() is the type's name: Noisy.ToString and RuntimeType.ToString are not marked, TypeInfo.ObjectTypeName is live",
            !dvt.Marked("Noisy.ToString(") && !dvt.Marked("RuntimeType.ToString(") && dvt.Live("TypeInfo.ObjectTypeName("));
        var names = Reach(fw, "v769", Program("f769_type_name_idiom.cs"));
        Clean(c, "769", names);
        c.True("769 every GetType().ToString() goes by the name table: RuntimeType.ToString is not marked", !names.Marked("RuntimeType.ToString(") && names.Live("TypeInfo.ObjectTypeName("));
        var namesOff = WithNoTypeNameIdiom(() => Reach(fw, "v769n", Program("f769_type_name_idiom.cs")));
        c.True("769 IL2NATIVE_NO_TYPE_NAME_IDIOM: RuntimeType.ToString is live", namesOff.Live("RuntimeType.ToString("));
        // 768: an implementation's receiver from the constructed types the slot resolves to it on (DispatchFacts.Arguments)
        var recvImpl = Reach(fw, "v768", Program("f768_values_impl_receivers.cs"));
        Clean(c, "768", recvImpl);
        c.True("768 Shape.Describe, which only Square inherits, calls Square.Name directly: Circle.Name is not marked", recvImpl.Live("Square.Name(") && !recvImpl.Marked("Circle.Name("));
        c.True("768 twin: Animal.Greet is inherited by Dog and Cow, both sounds live", recvImpl.Live("Dog.Sound(") && recvImpl.Live("Cow.Sound("));
        var recvOff = WithNoImplReceivers(() => Reach(fw, "v768n", Program("f768_values_impl_receivers.cs")));
        c.True("768 IL2NATIVE_NO_IMPL_RECEIVERS: Circle.Name is marked", recvOff.Marked("Circle.Name("));
        c.True("767 an interface call on an exact sealed class: Named.Name live", dvt.Live("Named.Name("));
        var dvtOff = WithNoExactDevirt(() => Reach(fw, "v767n", Program("f767_values_exact_devirt.cs")));
        c.True("767 IL2NATIVE_NO_EXACT_DEVIRT: Cat.Speak is marked", dvtOff.Marked("Cat.Speak("));
        // 779: a receiver in a block that runs late (DispatchFacts.Contribute: no receiver recorded, no contribution)
        var recv = Reach(fw, "v779", Program("f779_values_receiver_branch.cs"));
        Clean(c, "779 a primitive's receiver in a block that starts to run late", recv);
        c.True("779 the late block runs: Program.G0 and the long's ToString are live", recv.Live("Program.G0(") && recv.Live("int64.ToString()"));
        c.True("779 twin: the block behind H8's false never runs, so the short's CompareTo is not marked from it", !recv.Marked("int16.CompareTo(int16)"));
        // 779: Sccp.Bin's folds in the same program. Fail's argument is the meet over the calls made in code that runs: 5..8, the
        // twins, when Fail(1)..Fail(4) sit behind folded conditions (1..8 without the folds)
        c.Eq("779 Never() & dead, AllOnes() | x, Zero() * x and [5, 1000] & 0x40000000 fold; their twins keep Fail(5..8)", recv.Arg("Program.Fail(", 0).ToString(), "5..8");
        {
            // (the rule itself, on DispatchFacts.Contribute: a call in the final body whose block does not run yet, so no receiver
            // was recorded, contributes nothing to its receiver cell; once its block runs, either its receiver or Bottom)
            var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(Directory.GetFiles(fw, "*.dll"));
            ctx.SetCoreLib();
            var i64 = (MetadataType)ctx.GetWellKnownType(WellKnownType.Int64);
            MethodDesc? toString = null;
            foreach (var m in i64.GetMethods()) if (m.GetName() == "ToString" && m.Signature.Length == 0) toString = m;
            var main = ((MetadataType)ctx.GetWellKnownType(WellKnownType.Object)).GetMethods().First();
            var s = new Il2Native.IL.Memory.MethodSummary(main);
            s.Calls.Add(toString!);
            var receiver = new Cell('a', toString!, -1);
            Result WithReceiverCell(bool declared)
            {
                var engine = new Engine([new ReceiverValueSource(receiver, declared)]);
                engine.Root(new RootNode("receiver-cell test"), "test");
                return engine.Run();
            }
            var unrelated = WithReceiverCell(false);
            c.Eq("779 the real scan publishes its primitive receiver provider", recv.R.Value(DispatchFacts.PrimitiveReceiverProvider), Val.Of(1));
            c.Eq("779 another scan with a receiver cell has no provider", unrelated.Value(DispatchFacts.PrimitiveReceiverProvider), Val.Top);
            var block = new Block();
            var root = new Region { Entry = block };
            block.Region = root;
            var body = new Body { Method = toString!, Root = root };
            body.Regions.Add(root);
            body.Blocks.Add(block);
            var arg = new Node { Id = body.NextId(), Op = Opc.Arg, Kind = VK.Ptr, Type = i64 };
            var read = new Node { Id = body.NextId(), Op = Opc.LdInd, Kind = VK.I64, Type = i64, A = [arg] };
            block.Code.Add(arg);
            block.Code.Add(read);
            Val ReadReceiver(Result provider)
            {
                var oldView = RoundFacts.Current;
                RoundFacts.Current = provider;
                try
                {
                    var oracle = new ProgramFacts
                    {
                        Previous = RoundFacts.FromScanResult(provider),
                    };
                    return Sccp.Solve(body, oracle).ValueOf(read);
                }
                finally { RoundFacts.Current = oldView; }
            }
            c.Eq("779 receiver fold needs a provider in the current phase's inputs", ReadReceiver(unrelated), Val.Bottom);
            c.Eq("779 receiver fold consumes a value when the predecessor supplies the provider", ReadReceiver(WithReceiverCell(true)), Val.Of(7));
            string Contributed(Il2Native.IL.Ir.ImportFacts? f, Func<MethodDesc, bool>? executable)
            {
                var sink = new RecordingSink();
                DispatchFacts.Contribute(s, f, sink, executable);
                return string.Join(";", sink.Values.Where(x => x.Cell == receiver).Select(x => x.Value.ToString()));
            }
            c.Eq("779 a call whose block does not run yet, no receiver recorded: no receiver contribution", Contributed(null, _ => false), "");
            c.Eq("779 the same call once its block runs, no receiver recorded: Bottom", Contributed(null, _ => true), Val.Bottom.ToString());
            c.Eq("779 no final body (every call counts), no receiver recorded: Bottom", Contributed(null, null), Val.Bottom.ToString());
            var f7 = new Il2Native.IL.Ir.ImportFacts();
            f7.Receivers.Add((toString!, Val.Of(7)));
            c.Eq("779 the call with its receiver recorded: the receiver", Contributed(f7, _ => true), Val.Of(7).ToString());
        }
    }

    sealed class ReceiverValueSource(Cell receiver, bool declared) : IDependencySource
    {
        public bool Handles(DepNode n) => n is RootNode;
        public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
        {
            if (declared) sink.Contribute(DispatchFacts.PrimitiveReceiverProvider, Val.Of(1));
            sink.Contribute(receiver, Val.Of(7));
        }
    }

    /// <summary>A sink that keeps the value contributions in order (and drops everything else).</summary>
    sealed class RecordingSink : IDepSink
    {
        public readonly List<(Cell Cell, Val Value)> Values = [];
        public void Static(DepNode target, string reason) { }
        public void Conditional(DepNode condition, DepNode target, string reason) { }
        public void Contribute(Cell c, Val v) => Values.Add((c, v));
        public void ContributeTypes(Cell c, TypeSet t) { }
        public void Add(Cell c, object member) { }
    }
}
