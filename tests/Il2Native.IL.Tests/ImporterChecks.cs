using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Tests;

/// <summary>The importer's IR for the IL shapes Roslyn makes: SSA phis at loop heads and at joins with values on the
/// stack, exception regions and their variables, address-taken locals in the frame, the typed stack, and the naive
/// counts Ownership inserts.</summary>
static class ImporterChecks
{
    const string Source = """
        using System;
        public static class M
        {
            public static int Loop(int n) { int s = 0; for (int i = 0; i < n; i++) s += i; return s; }
            public static int Pick(bool b, int x) => Twice(b ? x : 2);
            static int Twice(int v) => v * 2;
            public static int Guarded(int x)
            {
                int r = 1;
                try { r = 10 / x; }
                catch (DivideByZeroException) { r = -1; }
                finally { r += 100; }
                return r;
            }
            public static string Addr(int v) => v.ToString();
            public static string Concat(string a) => a + a;
            public static object Field(Box b) => b.Value;
            public static ref int Forward(Box b) => ref b.Cell;
            public static ref int Address(Box first, Box second) => ref Forward(first);
            public static int Receiver(Box b) => b.Read();
            public static void Store(Box b, object o) { b.Value = o; }
            public static long Wide(int a, long b) => a + b;
            public static int Generic<T>(bool b) => b ? 1 : 2;
            static int Flag;
            static readonly int GuardReadonly = 6;
            public static int GuardPositive => GuardReadonly;
            public static int GuardMutable => Flag;
            public static int GuardComputed => GuardReadonly + 1;
            public static int UseStatics(int n) { Flag = n; return Twice(Flag); }
        }
        public class Box { public object Value; public virtual int Read() => 1; public int Cell; }
        public sealed class GenericVector<T, U>
        {
            public static T[] First(int count) => new T[count];
            public static U[] Second(int count) => new U[count];
        }
        public class Program { public static void Main() { } }
        """;

    static void CheckLexicalTransfers(Checks c)
    {
        c.Section("front end: lexical control transfers before SSA or reachability");
        byte[] multi = [0x16, 0x45, 3, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 0x2a, 0x2a, 0x2a];
        var shape = MethodSourceShape.Read(multi);
        var sw = shape.Transfers[0];
        c.True("switch records the next instruction and the previous offset",
            sw.Kind == TransferKind.Switch && sw.End == 18 && sw.Previous == 0);
        c.True("switch preserves case order and duplicate target edges",
            shape.Targets(sw).SequenceEqual([20, 19, 20]) &&
            shape.Transfers.Skip(1).Select(row => row.End).SequenceEqual([19, 20, 21]));

        c.True("the front end reports small literal returns with their signed values",
            MethodSourceShape.ReadSimpleIntReturn([(byte)ILOpcode.ldc_i4_m1, (byte)ILOpcode.ret]) == -1 &&
            MethodSourceShape.ReadSimpleIntReturn([(byte)ILOpcode.ldc_i4_8, (byte)ILOpcode.ret]) == 8 &&
            MethodSourceShape.ReadSimpleIntReturn([(byte)ILOpcode.ldc_i4_s, 0x80, (byte)ILOpcode.ret]) == -128);
        c.True("the literal return fact does not describe a truncated or different body",
            MethodSourceShape.ReadSimpleIntReturn([(byte)ILOpcode.ldc_i4_0]) == null &&
            MethodSourceShape.ReadSimpleIntReturn([(byte)ILOpcode.ldc_i4_s, 42, (byte)ILOpcode.pop, (byte)ILOpcode.ret]) == null &&
            MethodSourceShape.ReadSimpleIntReturn([(byte)ILOpcode.ldc_i4, 42, 0, 0, 0, (byte)ILOpcode.ret]) == null);

        var branch = MethodSourceShape.Read(new byte[] { 0x16, 0x2d, 1, 0x2a, 0x2a });
        c.True("a short conditional branch records its own fallthrough and target",
            branch.Transfers[0].Kind == TransferKind.WhenTrue && branch.Transfers[0].End == 3 &&
            branch.Targets(branch.Transfers[0]).SequenceEqual([4]) &&
            branch.Transfers[0].InputKind == ConditionalInputKind.None);
        var lexicalCall = MethodSourceShape.Read(new byte[] { 0x28, 1, 0, 0, 6, 0x2d, 1, 0x2a, 0x2a }).Transfers[0];
        var lexicalBox = MethodSourceShape.Read(new byte[] { 0x16, 0x8c, 2, 0, 0, 1, 0x2c, 1, 0x2a, 0x2a }).Transfers[0];
        c.True("branch adjacency preserves a call token without resolving its meaning",
            lexicalCall.Previous == 0 && lexicalCall.InputKind == ConditionalInputKind.Call && lexicalCall.InputToken == 0x06000001);
        c.True("branch adjacency preserves a box token without guessing nullability",
            lexicalBox.Previous == 1 && lexicalBox.InputKind == ConditionalInputKind.Box && lexicalBox.InputToken == 0x01000002);

        bool truncated = false;
        try { _ = MethodSourceShape.Read(new byte[] { 0x45, 2, 0, 0, 0, 1, 0, 0, 0 }); }
        catch (InvalidProgramException) { truncated = true; }
        c.True("a truncated switch cannot publish a control directory", truncated);

        byte[] variables = [0x02, 0x09, 0x0c, 0x0f, 7, 0x10, 8, 0x11, 9, 0x12, 10, 0x13, 11,
            0xfe, 0x09, 0x02, 0x01, 0xfe, 0x0a, 0x03, 0x01, 0xfe, 0x0b, 0x04, 0x01,
            0xfe, 0x0c, 0x05, 0x01, 0xfe, 0x0d, 0x06, 0x01, 0xfe, 0x0e, 0x07, 0x01, 0x2a];
        var filter = new ILExceptionRegion(ILExceptionRegionKind.Filter, 0, 1, 37, 1, 0, 1);
        var withFilter = MethodSourceShape.Read(variables, [filter]);
        c.True("the front-end source keeps exception region boundaries unchanged",
            withFilter.HasFilters && withFilter.ExceptionRegions.Single().Equals(filter));
        c.True("implicit, short and wide storage operands keep class, index and offset in IL order",
            withFilter.VariableUses.SequenceEqual([
                new VariableUse(0, 0, VariableUseKind.ReadArgument), new(1, 3, VariableUseKind.ReadLocal),
                new(2, 2, VariableUseKind.WriteLocal), new(3, 7, VariableUseKind.AddressArgument),
                new(5, 8, VariableUseKind.WriteArgument), new(7, 9, VariableUseKind.ReadLocal),
                new(9, 10, VariableUseKind.AddressLocal), new(11, 11, VariableUseKind.WriteLocal),
                new(13, 258, VariableUseKind.ReadArgument), new(17, 259, VariableUseKind.AddressArgument),
                new(21, 260, VariableUseKind.WriteArgument), new(25, 261, VariableUseKind.ReadLocal),
                new(29, 262, VariableUseKind.AddressLocal), new(33, 263, VariableUseKind.WriteLocal)]));
        c.True("definitions without filters keep only storage writes and address-taking facts",
            MethodSourceShape.Read(variables).VariableUses.SequenceEqual(withFilter.VariableUses.Where(u => !u.IsRead)));

        byte[] handlers = [0xdc, 0x12, 1, 0xfe, 0x16, 2, 0, 0, 1, 0x6f, 1, 0, 0, 6, 0xdc];
        ILExceptionRegion FinallyRegion(int start, int length) => new(ILExceptionRegionKind.Finally, 0, 0, start, length, 0, 0);
        var endings = MethodSourceShape.Read(handlers, [FinallyRegion(0, 1), FinallyRegion(1, 14), FinallyRegion(1, 13)]);
        c.True("a lexical finally candidate never reads beyond the handler boundary",
            endings.FinallyAt(0).Kind == FinallyTailKind.EndFinally &&
            endings.FinallyAt(1) == new FinallyTail(FinallyTailKind.CallThenEndFinally, true, 0x01000002, 0x06000001) &&
            endings.FinallyAt(2).Kind == FinallyTailKind.Other);
    }

    sealed class GeneratedBody(MethodDesc owner, byte[] bytes, Func<int, object>? tokens = null) : MethodIL
    {
        public override MethodDesc OwningMethod => owner;
        public override int MaxStack => 1;
        public override bool IsInitLocals => false;
        internal override byte[] GetILBytes() => bytes;
        public override LocalVariableDefinition[] GetLocals() => [];
        public override ILExceptionRegion[] GetExceptionRegions() => [];
        public override object GetObject(int token, NotFoundBehavior notFoundBehavior) => tokens?.Invoke(token) ?? throw new NotSupportedException();
    }

    static void CheckArrayOperandHints(Checks c, IlContext ctx, EcmaMethod method)
    {
        var element = ctx.GetWellKnownType(WellKnownType.Int32);
        object Token(int token) => token == 0x01000001 ? element : method;
        // b ? 2 : 3 has two predecessors at the call. Neither literal is
        // the lexical operand there, even though 2 occurs immediately before it.
        var merge = new GeneratedBody(method, [0x02, 0x2d, 3, 0x19, 0x2b, 1, 0x18, 0x28, 1, 0, 0, 0x0a, 0x2a], Token);
        var hints = SourceOperandHint.Read(merge, MethodSourceShape.Read(merge));
        int call = hints.IndexOf(new SourceOperandHint(SourceOperandKind.Call, Symbol: method));
        c.True("a branch target resets lexical input candidates before the call",
            call > 0 && hints[call - 1].Kind == SourceOperandKind.Reset);

        // new int[2] with an initialized element keeps a candidate vector length.
        var fill = new GeneratedBody(method, [0x18, 0x8d, 1, 0, 0, 1, 0x25, 0x16, 0x17, 0x9e, 0x28, 1, 0, 0, 0x0a, 0x2a], Token);
        hints = SourceOperandHint.Read(fill, MethodSourceShape.Read(fill));
        call = hints.IndexOf(new SourceOperandHint(SourceOperandKind.Call, Symbol: method));
        c.True("lexical vector initialization retains the length candidate and resolves its element type",
            hints[0] == new SourceOperandHint(SourceOperandKind.Integer, 2) &&
            hints[1] == new SourceOperandHint(SourceOperandKind.NewVector, Symbol: element) &&
            call > 1 && hints[call - 1].Kind == SourceOperandKind.KeepVector);
    }

    static void CheckDefinitionSources(Checks c, IlContext ctx, EcmaMethod method)
    {
        c.Section("front end: one lexical source per metadata definition and build");
        var sources = new DefinitionSources(ctx);
        var i4 = ctx.GetWellKnownType(WellKnownType.Int32);
        var str = ctx.GetWellKnownType(WellKnownType.String);
        var opened = new MethodSourceShape[24];
        Parallel.For(0, opened.Length, i =>
        {
            var target = ctx.GetInstantiatedMethod(method, new Instantiation(i % 2 == 0 ? i4 : str));
            opened[i] = sources.Read(new InstantiatedMethodIL(target, EcmaMethodIL.Create(method)));
        });
        c.True("independent readers and closed arguments receive exactly one published definition source",
            sources.Count == 1 && opened.All(shape => ReferenceEquals(shape, opened[0])));
        var a = sources.Read(new GeneratedBody(method, [0x2a]));
        var b = sources.Read(new GeneratedBody(method, [0x2b, 0, 0x2a]));
        c.True("a shared member identity does not merge distinct generated bodies",
            sources.Count == 1 && a.Transfers[0].Kind == TransferKind.Exit && b.Transfers[0].Kind == TransferKind.Jump);
        sources.Clear();
        c.True("the next lifetime does not keep the old definition entries",
            sources.Count == 0 && !ReferenceEquals(sources.Read(EcmaMethodIL.Create(method)), opened[0]));
    }

    public static void Run(Checks c)
    {
        CheckLexicalTransfers(c);
        var lib = Build.CoreLib();
        var prog = Build.Program("shapes", Source);
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var m = ctx.Load("shapes");
        var type = (MetadataType)m.GetType(""u8, "M"u8);
        var generic = (EcmaMethod)type.GetMethods().Single(x => x.GetName() == "Generic");
        CheckDefinitionSources(c, ctx, generic);
        CheckArrayOperandHints(c, ctx, generic);
        var addressMethod = (EcmaMethod)type.GetMethods().Single(x => x.GetName() == "Address");
        var address = Importer.Import(addressMethod, EcmaMethodIL.Create(addressMethod));
        var addressCall = address.Blocks.SelectMany(b => b.Code).Single(n => n.Op == Opc.Call);
        var field = m.GetType(""u8, "Box"u8).GetFields().Single(f => f.GetName() == "Value");
        var reloadBlock = addressCall.Block;
        var baseValue = new Node
        {
            Op = Opc.LdFld, Kind = VK.Ref, SType = StackType.ObjRef, Type = field.FieldType,
            X = field, A = [address.Args[1]], Block = reloadBlock, Id = address.NextId(),
        };
        reloadBlock.Code.Insert(reloadBlock.Code.IndexOf(addressCall) + 1, baseValue);
        var withReload = Ownership.Analyze(address, new Dictionary<Node, Node> { [addressCall] = baseValue });
        var withoutReload = Ownership.Analyze(address);
        c.True("the analysis reads an explicit reloaded base but does not remember it for another analysis",
            withReload.Bases.TryGetValue(addressCall, out var allBases) && allBases.Contains(baseValue) &&
            withoutReload.Bases.TryGetValue(addressCall, out var naturalBases) && !naturalBases.Contains(baseValue));
        var receiver = (EcmaMethod)type.GetMethods().Single(x => x.GetName() == "Receiver");
        var guardedBody = Importer.Import(receiver, EcmaMethodIL.Create(receiver));
        var guardedCall = guardedBody.Blocks.SelectMany(b => b.Code).Single(n => n.Op == Opc.Call);
        guardedBody.RecordGuardFallback(guardedCall, [ctx.GetWellKnownType(WellKnownType.String)]);
        var guardedCopy = BodyCopy.Of(guardedBody);
        var copiedRow = guardedCopy.Blocks.SelectMany(b => b.Code).Single(n => n.Op == Opc.Call);
        c.True("an exact graph copy carries the guard proof only through its row mapping",
            guardedBody.GuardFallbackTypes(guardedCall)?.Single().IsString == true &&
            guardedCopy.GuardFallbackTypes(copiedRow)?.Single().IsString == true &&
            guardedCopy.GuardFallbackTypes(guardedCall) == null && guardedBody.GuardFallbackTypes(copiedRow) == null);
        var lexical = Build.Program("moduleLexical", """
            .assembly extern System.Private.CoreLib {}
            .assembly moduleLexical {}
            .module moduleLexical.dll
            .class public Box extends [System.Private.CoreLib]System.Object {}
            .class public Program extends [System.Private.CoreLib]System.Object
            {
                .method public static void Main() cil managed
                {
                    .entrypoint
                    .maxstack 1
                    ldtoken [System.Private.CoreLib]System.String
                    pop
                    ldtoken Box
                    pop
                    ldstr "reflection name inventory"
                    pop
                    ret
                }
            }
            """);
        ctx.AddAssemblies([lexical]);
        var lexicalModule = ctx.Load("moduleLexical");
        var sources = new DefinitionSources(ctx);
        GuardCandidateSource? GuardShape(string getter)
        {
            var method = (EcmaMethod)type.GetMethods().Single(m => m.GetName() == "get_" + getter);
            var il = EcmaMethodIL.Create(method);
            return sources.Read(il).GuardCandidate(il);
        }
        c.True("front describes an exact readonly static getter without classifying computed or mutable loads",
            GuardShape("GuardPositive") is { ByteCount: 6, ReadsReadonlyStatic: true } &&
            GuardShape("GuardMutable") is { ReadsReadonlyStatic: false } &&
            GuardShape("GuardComputed") is { ReadsReadonlyStatic: false });
        sources.Clear();
        var metadata = sources.ReadModule(lexicalModule);
        var memberUses = sources.ReadMemberUses((EcmaMethod)type.GetMethods().Single(x => x.GetName() == "UseStatics"));
        c.True("resolved static accesses and the call preserve their source order",
            memberUses.Length == 3 &&
            memberUses[0].Member is FieldDesc f && f.GetName() == "Flag" &&
            ReferenceEquals(memberUses[1].Member, f) &&
            memberUses[2].Member is MethodDesc target && target.GetName() == "Twice" &&
            memberUses[0].Offset < memberUses[1].Offset && memberUses[1].Offset < memberUses[2].Offset);
        c.True("front publishes raw user strings independently of imported method bodies",
            metadata.UserStrings.Contains("reflection name inventory") && sources.Count == 0);
        c.True("front resolves external type tokens but not type definitions in the same module",
            metadata.ExternalTypeTokens.Contains(ctx.GetWellKnownType(WellKnownType.String)) &&
            !metadata.ExternalTypeTokens.Contains(lexicalModule.GetType(""u8, "Box"u8)));
        c.True("readers share the same immutable module source facts within this attempt",
            ReferenceEquals(metadata, sources.ReadModule(lexicalModule)));
        sources.Clear();
        c.True("the next lifetime does not share mutable module source state", !ReferenceEquals(metadata, sources.ReadModule(lexicalModule)));
        c.Eq("published member uses survive release of the front-end cache", memberUses.Length, 3);
        var root = new Region();
        var block = new Block { Region = root };
        root.Entry = block;
        root.Blocks.Add(block);
        var one = new Body { Root = root, RuntimeTargets = [ctx.GetWellKnownType(WellKnownType.String)] };
        one.Regions.Add(root);
        one.Blocks.Add(block);
        var lookup = new Node { Op = Opc.TypeOf, I = 1, Block = block, Id = one.NextId() };
        block.Code.Add(lookup);
        var two = new Body { RuntimeTargets = [ctx.GetWellKnownType(WellKnownType.Int32)] };
        c.True("runtime lookup ids are local to their body, not to a process",
            one.RuntimeTarget(lookup) == ctx.GetWellKnownType(WellKnownType.String) &&
            two.RuntimeTarget(lookup) == ctx.GetWellKnownType(WellKnownType.Int32));
        c.True("ordinary integer operands do not acquire runtime bindings",
            one.RuntimeTarget(new Node { Op = Opc.Const, I = 1 }) == null);
        var copy = BodyCopy.Of(one);
        var copiedLookup = copy.Blocks[0].Code[0];
        c.True("a copied body carries the lookup bindings for its own nodes",
            !ReferenceEquals(copiedLookup, lookup) && copy.RuntimeTarget(copiedLookup) == one.RuntimeTarget(lookup));
        if (IlContext.CanonEnabled)
        {
            var definition = (MetadataType)m.GetType(""u8, "GenericVector\u00602"u8);
            var shared = ctx.GetInstantiatedType(definition, new Instantiation(ctx.CanonType, ctx.CanonType));
            Body SharedVector(string name)
            {
                var original = (EcmaMethod)definition.GetMethods().Single(x => x.GetName() == name);
                var bound = ctx.GetMethodForInstantiatedType(original, shared);
                return Importer.Import(bound, new InstantiatedMethodIL(bound, EcmaMethodIL.Create(original)));
            }
            var second = SharedVector("Second");
            var first = SharedVector("First");
            var x = first.Nodes().Single(n => n.Op == Opc.NewArr);
            var y = second.Nodes().Single(n => n.Op == Opc.NewArr);
            c.True("two real imports each number their first runtime operand locally",
                x.I == 1 && y.I == 1 && first.RuntimeTarget(x) is TypeDesc firstType && second.RuntimeTarget(y) is TypeDesc secondType && firstType != secondType);
        }
        Body Import(string name)
        {
            var md = (EcmaMethod)type.GetMethods().Single(x => x.GetName() == name);
            return Importer.Import(md, EcmaMethodIL.Create(md));
        }
        IEnumerable<Node> All(Body b) => b.Blocks.SelectMany(x => x.Phis.Concat(x.Code));

        c.Section("importer: SSA");
        var loop = Import("Loop");
        var phis = loop.Blocks.SelectMany(b => b.Phis).ToList();
        c.Eq("a counting loop: phis for s and i at its head", phis.Count, 2);
        c.True("the phis are in one block (the loop head) with two predecessors", phis.Select(p => p.Block).Distinct().Count() == 1 && phis[0].Block.Preds.Count == 2);
        c.True("no variables besides SSA values", loop.Vars.Count == 0);

        var pick = Import("Pick");
        var stackPhi = pick.Blocks.SelectMany(b => b.Phis).ToList();
        c.Eq("a value on the stack across a join (b ? x : 2): one phi", stackPhi.Count, 1);
        c.True("the phi feeds the call", All(pick).Any(n => n.Op == Opc.Call && n.A.Contains(stackPhi[0])));

        c.Section("importer: exception regions");
        var g = Import("Guarded");
        c.True("regions: a try in a try (catch inside finally)", g.Regions.Count(r => r.Kind == RegionKind.Try) == 2);
        c.True("a catch with its type and a finally", g.Regions.Any(r => r.Kind == RegionKind.Catch && r.CatchType?.ToString() == "[S.P.CoreLib]System.DivideByZeroException") && g.Regions.Any(r => r.Kind == RegionKind.Finally));
        c.True("the catch's entry takes the exception (CatchVal)", All(g).Any(n => n.Op == Opc.CatchVal));
        c.Eq("r, written in the try, is a variable of its own", g.Vars.Count, 1);
        c.True("leaves out of the try", All(g).Count(n => n.Op == Opc.Leave) >= 2);
        c.True("an endfinally", All(g).Any(n => n.Op == Opc.EndFinally));

        c.Section("importer: addresses, the typed stack");
        var addr = Import("Addr");
        c.True("ldarga: the argument is in the frame", addr.Vars.Count == 1 && addr.Vars[0].InFrame && All(addr).Any(n => n.Op == Opc.LocA));
        var wide = Import("Wide");
        c.True("int32 + int64 is widened first (conv.i8), the add is 64-bit", All(wide).Any(n => n.Op == Opc.Conv && n.Kind == VK.I64) && All(wide).Any(n => n.Op == Opc.Bin && n.Kind == VK.I64));

        c.Section("ownership: naive counting");
        var cat = Import("Concat");
        Ownership.Run(cat);
        c.True("an argument is counted on entry and released after its last use", All(cat).Count(n => n.Op == Opc.Retain) == 1 && All(cat).Count(n => n.Op == Opc.Release && n.A[0].Op == Opc.Arg) == 1);
        c.True("the call's result is returned with its count (a move)", All(cat).Any(n => n.Op == Opc.Ret && (n.Moves & 1) != 0));
        var fld = Import("Field");
        Ownership.Run(fld);
        c.True("a field's value returned: the load counts it, the return takes the count", All(fld).Any(n => n.Op == Opc.Ret && (n.Moves & 1) != 0));
        var st = Import("Store");
        Ownership.Run(st);
        c.True("a stored argument: its entry count moves into the field", All(st).Any(n => n.Op == Opc.StFld && (n.Moves & 2) != 0));

        HugeMethods(c, lib);
    }

    /// <summary>A method of tens of thousands of `if (f) i++;` (runtime test DevDiv_255294 has 65k): the importer's passes
    /// (bool threading) and if-conversion stay linear in it. They tested the block list, or scanned every node, for each
    /// block, and the test timed out at compile.</summary>
    static void HugeMethods(Checks c, string lib)
    {
        c.Section("importer: huge methods stay linear");
        string Method(string name, int n)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"public static int {name}(bool f, bool g) {{ int i = 0, j = 0;\n");
            for (int k = 0; k < n; k++) sb.Append(k % 2 == 0 ? "if (f) i++;\n" : "if (g) j += 3;\n");
            sb.Append("return i + j; }\n");
            return sb.ToString();
        }
        const int Small = 6000, Large = 24000;
        var prog = Build.Program("huge", "public static class H {\n" + Method("Small", Small) + Method("Large", Large) + "}\npublic class Program { public static void Main() { } }\n");
        var hctx = new IlContext(TestConfiguration.Browser32);
        hctx.AddAssemblies([lib, prog]);
        hctx.SetCoreLib();
        var type = (MetadataType)hctx.Load("huge").GetType(""u8, "H"u8);
        (double Ms, int Selects) Time(string name)
        {
            var md = (EcmaMethod)type.GetMethods().Single(x => x.GetName() == name);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var body = Importer.Import(md, EcmaMethodIL.Create(md));
            IfConversion.Run(body);
            sw.Stop();
            int selects = 0;
            foreach (var b in body.Blocks) foreach (var n in b.Code) if (n.Op == Opc.Select) selects++;
            return (sw.Elapsed.TotalMilliseconds, selects);
        }
        Time("Small"); // (warm up the JIT)
        var small = Time("Small");
        var large = Time("Large");
        c.Eq("every if of the large method is a select", large.Selects, Large);
        // (linear: about a second for the large one; the quadratic passes took over 10 minutes for the two. A bound far from both, as a
        // ratio of the two times is noisy on a loaded machine)
        c.True($"{Large} ifs import and convert in under 30 s (small {small.Ms:F0} ms, large {large.Ms:F0} ms)", large.Ms <= 30_000);
    }
}
