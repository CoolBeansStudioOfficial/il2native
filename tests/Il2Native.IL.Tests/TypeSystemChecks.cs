using Il2Native.IL.Types;
using Il2Native.IL.Ir;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Tests;

/// <summary>NativeAOT's type system over a test assembly and the stub CoreLib, for wasm32: layouts, statics, generic
/// instantiation and canonical forms, virtual slots and their resolution (vtables), interface and default methods.</summary>
static class TypeSystemChecks
{
    const string Source = """
        using System;
        public class Ring { public Ring Next; }
        public class A { public byte d; public object c; public long b; public int a; }
        public class B : A { public int e; public string f; }
        public struct S { public byte x; public long y; public object z; }
        public struct Small { public short p; public byte q; }
        public class Gen<T> { public T value; public int n; public static T s_last; }
        public class Stat { public static int i; public static long l; public static object o; public static string t; }
        public class Base { public virtual int M() => 1; public virtual int N() => 2; public virtual string Name => "base"; }
        public class Mid : Base { public override int M() => 3; public new virtual int N() => 4; }
        public sealed class Leaf : Mid { public override int N() => 5; public override string Name => "leaf"; }
        public interface IShape { int Sides(); int Twice() => Sides() * 2; }
        public interface IGen<T> { T Get(); }
        public class Square : IShape, IGen<string> { public int Sides() => 4; public string Get() => "sq"; }
        public class Tri : IShape { public int Sides() => 3; int IShape.Twice() => 7; }
        public static class PreinitEarlier { public static readonly int Value = 41; }
        public static class PreinitLater { public static readonly int Value = 7; }
        public class Program { public static void Main() { } }
        """;

    private sealed class RecordingBackEnd(IBackEnd real) : IBackEnd
    {
        internal int Encodes { get; private set; }
        internal LowModuleView? Consumed { get; private set; }
        internal int Discoveries { get; private set; }
        internal NativeLibraryFiles NativeFiles { get; } = new();
        public BackEndConfiguration Configure() => real.Configure();
        public NativeLibraryFiles FindNativeLibraries(string dir)
        {
            Discoveries++;
            return NativeFiles;
        }
        public BackEndOutput Compile(LowModuleView module, BackEndOptions options)
        {
            Encodes++;
            Consumed = module;
            return real.Compile(module, options);
        }
    }

    public static void Run(Checks c)
    {
        var lib = Build.CoreLib();
        var prog = Build.Program("types", Source);
        var loaded = AssemblyImport.Load(TestConfiguration.Browser32, prog, [], [lib]);
        var ctx = loaded.Context;
        var m = loaded.Main;
        MetadataType T(string name) => (MetadataType)m.GetType(""u8, System.Text.Encoding.UTF8.GetBytes(name));
        FieldDesc F(TypeDesc t, string name) => t.GetFields().Single(f => f.GetName() == name);
        int Off(TypeDesc t, string f) => IlContext.FieldOffset(F(t, f));

        c.Section("type system: wasm32 target");
        var ring = T("Ring");
        if (!Il2Native.IL.Lower.Preinit.PreinitManager.Off)
        {
            var manager = new Il2Native.IL.Lower.Preinit.PreinitManager(ctx, new ProgramFacts().Substitutions);
            var earlier = T("PreinitEarlier");
            var earlierValue = F(earlier, "Value");
            var laterValue = F(T("PreinitLater"), "Value");
            c.True("the initializer publishes a static value for the scan",
                manager.StaticValue(earlierValue) is { } original && original.Equals(Val.Of(41)));
            var freeze = manager.FreezeStaticValues();
            manager.Refuse(earlier, "separate layout validation");
            c.True("an existing scan's static value cannot change after a later refusal",
                manager.StaticValue(earlierValue) == null &&
                freeze.Read(earlierValue) is { } retained && retained.Equals(Val.Of(41)));
            c.True("an initializer outside the frozen scan cannot supply a default value or reopen it",
                freeze.Read(laterValue) is { State: Val.S.Bottom } &&
                manager.StaticValue(laterValue) is { } later && later.Equals(Val.Of(7)));
        }
        var field = F(ring, "Next");
        var early = new Il2Native.IL.Lower.Preinit.PCls((DefType)ring);
        var late = new Il2Native.IL.Lower.Preinit.PArr(ring.MakeArrayType(), [early]);
        early.F[field] = late;
        var statics = new Dictionary<FieldDesc, object?> { [field] = early };
        var graph = Il2Native.IL.Lower.Preinit.PreinitGraph.Collect(statics, _ => true);
        c.True("scan preinitialization declares an aliased cyclic image once in first-encounter order",
            graph.Refusal == null && graph.Objects.SequenceEqual([early, late]));
        statics[field] = late;
        var remaining = Il2Native.IL.Lower.Preinit.PreinitGraph.Collect(statics, _ => true,
            new HashSet<Il2Native.IL.Lower.Preinit.PObj> { early });
        c.True("materialization uses the same walk and does not register already-published objects again",
            remaining.Refusal == null && remaining.Objects.SequenceEqual([late]));
        late.E[0] = new Il2Native.IL.Lower.Preinit.PTypeObj(ring);
        c.True("the shared preinitialization rule rejects an unsupported type object",
            Il2Native.IL.Lower.Preinit.PreinitGraph.Collect(statics, _ => false).Refusal == "a Type object in the data");
        late.E[0] = double.NaN;
        c.True("the shared preinitialization rule checks nested scalar contents",
            Il2Native.IL.Lower.Preinit.PreinitGraph.Collect(statics, _ => true).Refusal == "a NaN in the data");
        var memoryKey = Il2Native.IL.Memory.MemKey.Field(F(ring, "Next"));
        var unknownKey = Il2Native.IL.Memory.MemKey.Field(F(T("A"), "a"));
        var roots = new HashSet<TypeDesc> { ring };
        var facts = new Dictionary<Il2Native.IL.Memory.MemKey, HashSet<TypeDesc>?> { [memoryKey] = roots, [unknownKey] = null };
        var publishedHolds = new Il2Native.IL.Memory.PreinitHoldInputs(facts);
        roots.Clear();
        facts.Clear();
        c.True("solved holder seeds do not query or retain any mutable source sets",
            publishedHolds.Read(memoryKey) is { } saved && saved.Span.SequenceEqual([ring]) && publishedHolds.Read(unknownKey) == null &&
            publishedHolds.Read(Il2Native.IL.Memory.MemKey.Field(F(T("B"), "f"))) is { IsEmpty: true });
        var groupsBeforeSolve = Il2Native.IL.Memory.StoreKinds.For(null, [ring]).Any;
        c.True("the actual front assembly supplies the entry and cannot see middle or backend contracts",
            loaded.Entry == m.EntryPoint && loaded.RootModules.IsEmpty &&
            typeof(IlContext).Assembly.GetName().Name == "Il2Native.Front" &&
            typeof(IlContext).Assembly.GetReferencedAssemblies()
                .Where(a => a.Name?.StartsWith("Il2Native.", StringComparison.Ordinal) == true)
                .Select(a => a.Name).SequenceEqual(["Il2Native.Core"]));

        c.Eq("pointer size", ctx.Target.PointerSize, 4);
        var nativeLayout = new TargetDetails(TargetArchitecture.X64, TargetOS.Linux, TargetAbi.NativeAot);
        var otherLayout = new IlContext(nativeLayout);
        c.Eq("independent explicit layout", otherLayout.Target.PointerSize, 8);
        c.Eq("first layout stays unchanged", ctx.Target.PointerSize, 4);
        c.True("metadata context owns no preinitialization memo", typeof(IlContext).GetField("PreinitState") == null);
        var firstWriter = TestConfiguration.NewBackEnd();
        var secondWriter = TestConfiguration.NewBackEnd();
        var firstTarget = TestConfiguration.BuildTarget(firstWriter);
        var secondTarget = TestConfiguration.BuildTarget(secondWriter);
        var first = new Il2Native.IL.Lower.IlCompiler(ctx, firstTarget);
        var second = new Il2Native.IL.Lower.IlCompiler(ctx, secondTarget);
        Il2Native.IL.Memory.ProgramSolution Solve(Il2Native.IL.Lower.IlCompiler compiler)
        {
            var solver = new Il2Native.IL.Memory.Solver(compiler);
            solver.Root(loaded.Entry!);
            solver.Reach();
            return solver.Solve();
        }
        var firstSolution = Solve(first);
        var site = (loaded.Entry!, loaded.Entry!, 0);
        firstSolution.CloneAudit.Reject(site);
        c.True("a legacy retry reuses the clone audit only within its own attempt",
            Solve(first).CloneAudit.Rejected(site) && !Solve(second).CloneAudit.Rejected(site));
        c.True("each compilation receives only its own target description",
            ReferenceEquals(first.Target, firstTarget) && ReferenceEquals(second.Target, secondTarget) &&
            !ReferenceEquals(first.Target, second.Target));
        bool rejected = false;
        try { _ = new Il2Native.IL.Lower.IlCompiler(otherLayout, firstTarget); }
        catch (ArgumentException ex) { rejected = ex.ParamName == "ctx"; }
        c.True("the build rejects a target with another pointer width", rejected);
        var middleRefs = typeof(Il2Native.IL.Lower.IlCompiler).Assembly.GetReferencedAssemblies();
        c.True("the active middle end cannot reference a callable backend",
            !middleRefs.Any(a => a.Name is "Il2Native.BackEndContract" or "Il2Native.Wasm" or "Il2Native.Driver") &&
            typeof(IBackEnd).Assembly != typeof(LowModule).Assembly);
        c.True("the public composition root is built without the concrete backend",
            typeof(Il2NativeCompiler).Assembly.GetReferencedAssemblies().All(a => a.Name != "Il2Native.Wasm"));
        Internal.TypeSystem.MethodDesc member = T("Base").GetMethods().Single(f => f.GetName() == "M");
        var firstThunk = ((Il2Native.IL.Memory.IReachHost)first).ReflectionThunkOf(member)!;
        var secondThunk = ((Il2Native.IL.Memory.IReachHost)second).ReflectionThunkOf(member)!;
        var firstSymbols = new Il2Native.IL.Cache.SymbolCodec(ctx, first.ReflectionThunks);
        var secondSymbols = new Il2Native.IL.Cache.SymbolCodec(ctx, second.ReflectionThunks);
        var bytes = new Il2Native.IL.Cache.CacheWriter(64);
        firstSymbols.Write(ref bytes, firstThunk);
        var encoded = bytes.ToArray();
        var rereadFirst = new Il2Native.IL.Cache.CacheReader(encoded);
        var rereadSecond = new Il2Native.IL.Cache.CacheReader(encoded);
        c.True("a cached thunk resolves to the declaration of the build that reads it",
            firstThunk != null && secondThunk != null && !ReferenceEquals(firstThunk, secondThunk) &&
            ReferenceEquals(firstThunk, firstSymbols.ReadMethod(ref rereadFirst)) &&
            ReferenceEquals(secondThunk, secondSymbols.ReadMethod(ref rereadSecond)));
        c.True("type-system context takes only the target descriptor",
            typeof(IlContext).GetConstructors().SelectMany(x => x.GetParameters()).Select(x => x.ParameterType)
                .SequenceEqual([typeof(TargetDetails)]));
        var selected = new RecordingBackEnd(firstWriter);
        var fromPublicApi = Il2NativeCompiler.Compile(new CompileOptions
        {
            MainAssembly = prog, Framework = Path.GetDirectoryName(lib)!, Assemblies = [],
        }, selected);
        c.True("the public entry point invokes only its supplied encoder with verified low code",
            fromPublicApi.Success && selected.Encodes == 1 &&
            selected.Consumed is { ValidateAlways: true, ValidationProblems.Length: 0 });
        var recording = new RecordingBackEnd(firstWriter);
        ArtifactSection authored = new("example.payload", [0, 255, 1], "test", "il2native.section:example.payload");
        var lowering = new Il2Native.IL.Lower.IlCompiler(loaded with { ArtifactSections = [authored] }, TestConfiguration.BuildTarget(recording), null);
        var source = Internal.IL.EcmaMethodIL.Create((EcmaMethod)loaded.Entry!);
        c.True("the front publication supplies lexical sources and the middle's program roots",
            loaded.Sources.Read(source).Bytes.Length > 0 && lowering.ProgramModule == m &&
            lowering.ExportModules.SequenceEqual(loaded.RootModules));
        var sideModule = new NativeLibrary { Name = "boundary", Path = "libboundary.wasm" };
        sideModule.Functions["ping"] = new LowSig([VK.I32], [VK.I64]);
        recording.NativeFiles.Libraries.Add(sideModule);
        var nativeInputs = Il2NativeCompiler.PrepareNativeInputs(recording, null, ["app", "app"]);
        sideModule.Functions["ping"].Params[0] = VK.F32;
        sideModule.Functions.Clear();
        recording.NativeFiles.Libraries.Clear();
        var known = nativeInputs.Application.Libraries.Single();
        c.True("native inputs snapshot the signature and read each directory once",
            known.Functions["ping"].Params.SequenceEqual([VK.I32]) && recording.Discoveries == 1);
        lowering.UseNativeInputs(nativeInputs);
        var priorDiagnostic = new Diagnostic(DiagnosticSeverity.Info, "TEST0001", "from the predecessor");
        lowering.Diagnostics.Add(priorDiagnostic);
        var lowered = lowering.Lower(m.EntryPoint);
        c.True("the stub missing a group runtime has the same answer before and after a solve",
            !groupsBeforeSolve && !Il2Native.IL.Memory.StoreKinds.For(null, [ring]).Any);
        lowering.Diagnostics.Clear();
        c.True("lowering and encoding do not need to discover libraries again", recording.Discoveries == 1);
        c.True("the verified low result does not invoke the encoder",
            recording.Encodes == 0 && lowered.Module.ValidateAlways && lowered.Module.ValidationProblems.Length == 0);
        c.True("the low handoff does not carry middle-end callbacks",
            new[] { "Canon", "LeafDestroy", "FlatDestroy" }.All(name => typeof(LowModuleView).GetMember(name).Length == 0) &&
            !lowered.Module.TypeIds.IsEmpty);
        c.True("the sealed low handoff preserves authored bytes without creating a WASM version section",
            ReferenceEquals(lowered.Module.ArtifactSections.Single(), authored) &&
            lowered.Module.Sections.All(s => s.Name != "il2native.version"));
        var emitted = Il2NativeCompiler.Encode(lowered, recording);
        c.True("WASM encoding does not write its section names or flags back into the low module",
            ReferenceEquals(lowered.Module.ArtifactSections.Single(), authored) &&
            lowered.Module.Sections.All(s => s.Name != "il2native.version"));
        c.True("only the driver encodes the exact low module, once",
            recording.Encodes == 1 && recording.Discoveries == 1 && ReferenceEquals(recording.Consumed, lowered.Module) &&
            emitted.Bytes.Length > 0 && emitted.Problems.Count == 0);
        c.True("publication uses the sealed predecessor diagnostics, not the mutable compiler",
            emitted.Diagnostics.Contains(priorDiagnostic) && lowering.Diagnostics.Count == 0);
        c.Eq("IntPtr size", ((DefType)ctx.GetWellKnownType(WellKnownType.IntPtr)).InstanceFieldSize.AsInt, 4);

        c.Section("reach: receiver facts and discovered classes");
        CheckReceiverFacts(c, T("Base").GetMethods().Single(m => m.GetName() == "M"), T("Mid"), T("Leaf"));
        c.Section("type system: instance layout (header 12 bytes, NativeAOT's auto layout)");
        var a = T("A");
        var offs = new[] { "d", "c", "b", "a" }.Select(f => (f, Off(a, f))).ToArray();
        c.Info("A: " + string.Join(", ", offs.Select(x => $"{x.f}@{x.Item2}")) + $", size {IlContext.InstanceSize(a)}");
        c.True("A's fields after the header", offs.All(x => x.Item2 >= IlContext.ObjectHeader));
        c.True("A's long 8-aligned", Off(a, "b") % 8 == 0);
        c.True("A's reference 4-aligned", Off(a, "c") % 4 == 0);
        c.True("A's fields do not overlap", NoOverlap([(Off(a, "d"), 1), (Off(a, "c"), 4), (Off(a, "b"), 8), (Off(a, "a"), 4)]));
        c.True("A's size covers its fields", offs.Max(x => x.Item2) < IlContext.InstanceSize(a));
        var b = T("B");
        c.Info($"B: e@{Off(b, "e")}, f@{Off(b, "f")}, size {IlContext.InstanceSize(b)}");
        c.True("B's fields after A's", Off(b, "e") >= IlContext.InstanceSize(a) - 4 && Off(b, "f") >= IlContext.InstanceSize(a) - 4);
        var s = T("S");
        c.Info($"S: x@{Off(s, "x")}, y@{Off(s, "y")}, z@{Off(s, "z")}, size {s.InstanceFieldSize.AsInt}, align {s.InstanceFieldAlignment.AsInt}");
        c.Eq("S (struct with a long and a reference) size (wasm32 aligns a long to 8, as ARM32)", s.InstanceFieldSize.AsInt, 24);
        c.Eq("Small size", T("Small").InstanceFieldSize.AsInt, 4);
        c.True("S contains GC pointers", s.ContainsGCPointers);
        c.True("Small contains no GC pointers", !T("Small").ContainsGCPointers);

        c.Section("type system: statics");
        var st = T("Stat");
        foreach (var f in st.GetFields()) c.Info($"Stat.{f.GetName()}: {(f.HasGCStaticBase ? "gc" : "plain")} block +{f.Offset.AsInt}");
        c.Eq("Stat plain statics block", st.NonGCStaticFieldSize.AsInt, 16);
        c.Eq("Stat reference statics block", st.GCStaticFieldSize.AsInt, 8);
        c.True("Stat.o and Stat.t in the reference block", F(st, "o").HasGCStaticBase && F(st, "t").HasGCStaticBase && !F(st, "i").HasGCStaticBase);

        c.Section("type system: generic instantiation and canonical forms");
        var gen = T("Gen`1");
        var gInt = gen.MakeInstantiatedType(ctx.GetWellKnownType(WellKnownType.Int32));
        var gLong = gen.MakeInstantiatedType(ctx.GetWellKnownType(WellKnownType.Int64));
        var gStr = gen.MakeInstantiatedType(ctx.GetWellKnownType(WellKnownType.String));
        c.Info($"Gen<int>: value@{Off(gInt, "value")} size {IlContext.InstanceSize(gInt)}; Gen<long>: value@{Off(gLong, "value")} size {IlContext.InstanceSize(gLong)}");
        c.True("Gen<long>'s value 8-aligned", Off(gLong, "value") % 8 == 0);
        c.Eq("Gen<string> canonical form", gStr.ConvertToCanonForm(CanonicalFormKind.Specific).ToString(), "[types]Gen`1<System.__Canon>");
        c.Eq("Gen<int> canonical form (value types are not shared)", gInt.ConvertToCanonForm(CanonicalFormKind.Specific).ToString(), "[types]Gen`1<int32>");
        c.Eq("Gen<int> static s_last size", gInt.NonGCStaticFieldSize.AsInt, 4);
        c.Eq("Gen<string> static s_last in the reference block", gStr.GCStaticFieldSize.AsInt, 4);
        // (the type table's flags2 of !0, an open type's generic argument: not ByRef-like, as a generic parameter under
        // .NET, without asking the type system, which cannot say before a substitution: a Debug build asserted in
        // TypeDesc.InitializeTypeFlags and stopped at its dialog)
        c.Eq("flags2 of a signature variable", Il2Native.IL.Lower.IlCompiler.Flags2(ctx.GetSignatureVariable(0, false)), 0);

        c.Section("type system: virtual slots (vtables) and resolution");
        var leaf = T("Leaf");
        var slots = leaf.EnumAllVirtualSlots().ToList();
        string Res(MethodDesc slot) => leaf.FindVirtualFunctionTargetMethodOnObjectType(slot) is { } r ? $"{((MetadataType)r.OwningType).GetName()}.{r.GetName()}" : "?";
        c.Info("Leaf's slots: " + string.Join("; ", slots.Select(sl => $"{((MetadataType)sl.OwningType).GetName()}.{sl.GetName()} -> {Res(sl)}")));
        var baseT = T("Base");
        MethodDesc Mt(TypeDesc t, string n) => t.GetMethods().Single(x => x.GetName() == n);
        c.Eq("Base.M on a Leaf", Res(Mt(baseT, "M")), "Mid.M");
        c.Eq("Base.N on a Leaf (Mid.N is a new slot)", Res(Mt(baseT, "N")), "Base.N");
        c.Eq("Mid.N on a Leaf", Res(Mt(T("Mid"), "N")), "Leaf.N");
        c.Eq("Base.get_Name on a Leaf", Res(Mt(baseT, "get_Name")), "Leaf.get_Name");
        c.Eq("Leaf's slot count (Object's 4 and Base's 3 and Mid's new N)", slots.Count, 8);

        c.Section("type system: interfaces and default methods");
        var ishape = T("IShape");
        var sq = T("Square");
        var tri = T("Tri");
        c.Eq("IShape.Sides on Square", sq.ResolveInterfaceMethodToVirtualMethodOnType(Mt(ishape, "Sides"))?.ToString(), "[types]Square.Sides()");
        c.Eq("IShape.Twice on Square (not implemented: the default)", sq.ResolveInterfaceMethodToVirtualMethodOnType(Mt(ishape, "Twice")), null);
        var dr = sq.Context.GetVirtualMethodAlgorithmForType(sq).ResolveInterfaceMethodToDefaultImplementationOnType(Mt(ishape, "Twice"), sq, out var impl);
        c.Eq("IShape.Twice on Square's default", $"{dr} {impl}", "DefaultImplementation [types]IShape.Twice()");
        c.Eq("IShape.Twice on Tri (explicit)", tri.ResolveInterfaceMethodToVirtualMethodOnType(Mt(ishape, "Twice"))?.ToString(), "[types]Tri.IShape.Twice()");
        var igenStr = T("IGen`1").MakeInstantiatedType(ctx.GetWellKnownType(WellKnownType.String));
        var getOnIGen = ctx.GetMethodForInstantiatedType(Mt(T("IGen`1"), "Get").GetTypicalMethodDefinition(), igenStr);
        c.Eq("IGen<string>.Get on Square", sq.ResolveInterfaceMethodToVirtualMethodOnType(getOnIGen)?.ToString(), "[types]Square.Get()");
        c.True("Square casts to IGen<string>", sq.CanCastTo(igenStr));
        c.True("Leaf casts to Base", leaf.CanCastTo(baseT));
        c.True("string[] casts to object[] (array covariance)", ctx.GetWellKnownType(WellKnownType.String).MakeArrayType().CanCastTo(ctx.GetWellKnownType(WellKnownType.Object).MakeArrayType()));
        c.True("int[] does not cast to object[]", !ctx.GetWellKnownType(WellKnownType.Int32).MakeArrayType().CanCastTo(ctx.GetWellKnownType(WellKnownType.Object).MakeArrayType()));
    }

    static bool NoOverlap((int off, int size)[] f)
    {
        var o = f.OrderBy(x => x.off).ToArray();
        for (int i = 1; i < o.Length; i++) if (o[i - 1].off + o[i - 1].size > o[i].off) return false;
        return true;
    }
    static void CheckReceiverFacts(Checks c, MethodDesc method, TypeDesc first, TypeDesc second)
    {
        var view = new ReceiverView();
        var arg = new Node { Op = Opc.Arg, I = 0 };
        var phi = new Node { Op = Opc.Phi };
        c.True("a pending caller does not declare a dispatch", !MethodSource.HasReceiver(method, arg, Val.Top, view));
        view.Incoming = Val.Bottom;
        c.True("a live incoming receiver declares the slot despite an empty refined inventory",
            MethodSource.HasReceiver(method, arg, Val.Top, view));
        c.True("the incoming fact is not attributed to an unrelated value",
            !MethodSource.HasReceiver(method, phi, Val.Top, view));
        c.True("the direct call transfers the original formal receiver fact, without inventing a type",
            MethodSource.ReceiverValue(method, arg, Val.Top, view).State == Val.S.Bottom &&
            MethodSource.ReceiverValue(method, arg, Val.Exact(first), view).State == Val.S.Bottom &&
            MethodSource.ReceiverValue(method, phi, Val.Top, view).State == Val.S.Top);
        c.True("an independently known receiver still declares its slot",
            MethodSource.HasReceiver(method, phi, Val.Bottom, view));

        var previous = RoundFacts.Current;
        RoundFacts.Current = view;
        try
        {
            var scan = new RoundFacts { Optimistic = true };
            var plan = new RoundFacts();
            c.True("an empty scan inventory supplies no constructed receiver", scan.Arg(method, 0).State == Val.S.Top);
            view.Constructed = [first];
            c.True("a provisional singleton keeps the scan receiver general", scan.Arg(method, 0).Equals(Val.NonNull));
            c.True("a closed singleton can still specialize during planning", plan.Arg(method, 0).Equals(Val.Exact(first)));
            view.Constructed = [first, second];
            c.True("a late subclass leaves the scan receiver general and weakens the closed result",
                scan.Arg(method, 0).Equals(Val.NonNull) && plan.Arg(method, 0).Equals(Val.NonNull));
            view.Incoming = Val.Exact(first);
            c.True("independent exact call-site evidence still specializes during scan", scan.Arg(method, 0).Equals(Val.Exact(first)));
            var context = (IlContext)method.Context;
            var nestedMethod = first.GetMethods().Single(m => m.GetName() == "M");
            var outer = new Il2Native.IL.Lower.IlCompiler(context, TestConfiguration.BuildTarget());
            var inner = new Il2Native.IL.Lower.IlCompiler(context, TestConfiguration.BuildTarget());
            outer.Facts.Previous = scan;
            inner.Facts.Previous = scan;
            ImportObservations? observedInner = null;
            outer.Facts.Rewrite = (_, body) =>
            {
                observedInner = ((IDataflowHost)inner).ImportObserved(nestedMethod)?.TakeObservations();
                return body;
            };
            var observedOuter = ((IDataflowHost)outer).ImportObserved(method)?.TakeObservations();
            c.True("nested imports retain their own analysis instead of sharing a thread slot",
                observedOuter?.FirstAnalysis?.Body.Method == method &&
                observedInner?.FirstAnalysis?.Body.Method == nestedMethod);
        }
        finally { RoundFacts.Current = previous; }
    }
    sealed class ReceiverView : IFactView
    {
        internal Val Incoming = Val.Top;
        public Val Value(Cell c) => c.Kind == 'a' ? Incoming : Val.Top;
        public TypeSet Types(Cell c) => TypeSet.Top;
        internal IReadOnlyCollection<object> Constructed = [];
        public IReadOnlyCollection<object> Set(Cell c) => c.Kind == 'c' ? Constructed : [];
        public bool IsMarked(DepNode n) => false;
    }
}
