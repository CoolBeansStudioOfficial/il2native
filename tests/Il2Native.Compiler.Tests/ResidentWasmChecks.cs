using System.Diagnostics;
using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text.Json;
using Il2Native.Compiler;
using Il2Native.Compiler.Resident;

internal static class ResidentWasmChecks
{
    private sealed record Case(int Expected, uint Status, byte[] Bytes, int Fault, bool Library);

    private static byte[] Entry(Func<int> program)
    {
        byte[] image = File.ReadAllBytes(typeof(ArrayPrograms).Assembly.Location);
        using var pe = new PEReader(new MemoryStream(image));
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(pe.PEHeaders.CorHeaderStartOffset + 20),
            program.Method.MetadataToken);
        return image;
    }

    private static (PeBatch Batch, Case[] Cases) Compile()
    {
        var images = new List<byte[]> { File.ReadAllBytes(typeof(Fixture).Assembly.Location) };
        var results = new List<(int Value, uint Status)> { (Fixture.Main(), 0) };
        images.Add(File.ReadAllBytes(typeof(Radix).Assembly.Location));
        results.Add((Radix.Main(), 0));
        var faults = new Dictionary<int, int>();
        foreach (Func<int> program in new Func<int>[] { ArrayPrograms.Alias, ArrayPrograms.Recursive, ArrayPrograms.LoopAllocation,
            ArrayPrograms.Escape, ArrayPrograms.Returned, ArrayPrograms.ReturnedAlias, ArrayPrograms.ReturnedNull,
            ArrayPrograms.SwitchBorrow, ArrayPrograms.WideBorrow,
            ArrayPrograms.Transfer, ArrayPrograms.CallerAlias, ArrayPrograms.LastUse, ArrayPrograms.RecursiveTransfer,
            ArrayPrograms.Direct, ArrayPrograms.Wrapped, ArrayPrograms.Gaps, ArrayPrograms.StackRoots, ArrayPrograms.LoopAlias,
            ArrayPrograms.Empty, ArrayPrograms.Singleton, ArrayPrograms.Large, ArrayPrograms.Below,
            ArrayPrograms.Above, ArrayPrograms.Missing, ArrayPrograms.EmptyWrite, ArrayPrograms.Negative })
        {
            int value = 0;
            try { value = program(); }
            catch (IndexOutOfRangeException) { faults[images.Count] = WasmArrays.Bounds; }
            catch (NullReferenceException) { faults[images.Count] = WasmArrays.Null; }
            catch (OverflowException) { faults[images.Count] = WasmArrays.Overflow; }
            images.Add(Entry(program));
            results.Add((value, 0));
        }
        faults[images.Count] = WasmArrays.Exhausted;
        images.Add(Entry(ArrayPrograms.Exhaust));
        results.Add((0, 0));
        images.Add(Entry(ArrayPrograms.OtherType));
        results.Add((0, IntegerGraph.Unsupported));
        int library = images.Count;
        images.Add(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Library.dll")));
        results.Add((0, 0));
        foreach (var source in new[] { images[0], images[library] })
        {
            var duplicate = source.ToArray();
            int offset = duplicate.AsSpan().IndexOf("wide_64"u8);
            "bits_λ"u8.CopyTo(duplicate.AsSpan(offset));
            images.Add(duplicate);
            results.Add((0, ExportRoots.Invalid));
            foreach (byte[] malformed in new byte[][] { [0xff], [0xc0, 0x80], [0xed, 0xa0, 0x80], [0xf4, 0x90, 0x80, 0x80] })
            {
                var invalid = source.ToArray();
                malformed.CopyTo(invalid, offset);
                images.Add(invalid);
                results.Add((0, ExportRoots.Invalid));
            }
            var truncated = source.ToArray();
            truncated[offset - 1] = 63;
            images.Add(truncated);
            results.Add((0, ExportRoots.Invalid));
        }
        foreach (var sample in IntegerGraphChecks.Valid())
        {
            images.Add(EntryImages.Build(0, false, maxStack: 8, instructions: sample.Il,
                locals: sample.Locals, callees: sample.Callees));
            results.Add((sample.Result, 0));
        }
        images.Add(EntryImages.Build(42, false, ownerInitializer: true));
        results.Add((0, 11));
        foreach (var (il, status) in IntegerGraphChecks.InvalidCases())
        {
            images.Add(EntryImages.Build(0, false, instructions: il));
            results.Add((0, status));
        }
        var batch = PeBatch.Pack(images.ToArray(), PeHeaderChecks.GraphBudget, new());
        var output = batch.ExecuteScalar();
        var cases = results.Select((test, lane) =>
        {
            if (output.Publication[2 * lane] != test.Status ||
                (output.Publication[2 * lane + 1] == 0) != (test.Status != 0))
                throw new Exception($"Unexpected module publication for lane {lane}: {output.Publication[2 * lane]}");
            return new Case(test.Value, test.Status, test.Status == 0 ? output.Artifact(lane) : [], faults.GetValueOrDefault(lane), lane == library);
        }).ToArray();
        if (output.Diagnostics[0] != cases.Count(c => c.Status != 0))
            throw new Exception("Compilation failures missing from diagnostics");
        return (batch, cases);
    }

    private static readonly int[][] Bits = (from x in new[] { int.MinValue, -65537, -32768, -129, -1, 0, 1, 127, 255, 65535, int.MaxValue }
        from count in new[] { -65, -1, 0, 1, 7, 15, 31, 32, 33, 63, 64, 65 }
        select new[] { x, count, Fixture.Bits(x, count) }).ToArray();
    private static readonly string[][] Wide = (from x in new[] { long.MinValue, -4294967297L, -1, 0, 1, 4294967297L, long.MaxValue }
        from count in new[] { 0, 1, 3 }
        select new[] { x.ToString(), count.ToString(), Fixture.Accumulate(count, x).ToString() }).ToArray();

    private static (PeBatch Batch, byte[] Module) Link()
    {
        var root = Entry(ArrayPrograms.Linked);
        var bridge = File.ReadAllBytes(typeof(Samples.Numeric).Assembly.Location);
        var leaf = File.ReadAllBytes(typeof(Fixture).Assembly.Location);
        var batch = PeBatch.Link(root, [bridge, leaf], new());
        var module = batch.ExecuteScalar().Artifact(0);
        if (!module.SequenceEqual(ResidentCompiler.CompileWasm(root, [leaf, bridge], new())))
            throw new Exception("Reference order affected linked artifact");
        var wrongVersion = leaf.ToArray();
        using (var pe = new PEReader(new MemoryStream(wrongVersion)))
        {
            int identity = pe.PEHeaders.MetadataStartOffset + pe.GetMetadataReader().GetTableMetadataOffset(TableIndex.Assembly);
            wrongVersion[identity + 4] ^= 1;
        }
        if (!module.SequenceEqual(ResidentCompiler.CompileWasm(root, [wrongVersion, leaf, bridge], new())))
            throw new Exception("Unrelated version changed binding");
        foreach (byte[][] refs in new byte[][][] { [bridge], [leaf], [bridge, bridge, leaf], [bridge, wrongVersion], [bridge, leaf[..128]] })
        {
            var result = PeBatch.Link(root, refs, new()).ExecuteScalar();
            if (result.Publication is not [MemberBinding.Unresolved, 0])
                throw new Exception($"Unexpected binding failure {result.Publication[0]}");
        }
        var lanes = PeBatch.LinkBatch([[root, bridge, leaf], [root, bridge, wrongVersion], [root, leaf, bridge]], new());
        var results = lanes.ExecuteScalar();
        if (!results.Artifact(0).SequenceEqual(module) || !results.Artifact(2).SequenceEqual(module) ||
            results.Publication[2] != MemberBinding.Unresolved || results.Publication[3] != 0)
            throw new Exception("Cross-lane binding error");
        return (lanes, module);
    }

    internal static object Vectors()
    {
        var (batch, cases) = Compile();
        var linked = Link();
        return new { upload = ResidentCompiler.Upload(batch), cases, Bits, Wide,
            linked = new { upload = ResidentCompiler.Upload(linked.Batch), linked.Module,
                unresolved = MemberBinding.Unresolved, expected = ArrayPrograms.Linked() } };
    }

    private static void VerifyLifetimePlan()
    {
        const int capacity = PeHeaderChecks.GraphBudget;
        var data = PeBatch.Pack([Entry(ArrayPrograms.LoopAlias)], capacity).ExecuteScalar();
        var graph = new ScalarWords(data.Graph, 0, data.GraphWidth);
        var masks = new uint[capacity];
        var live = new ScalarWords(masks, 0, capacity);
        ReferenceLiveness.Define<uint, ScalarWords>(live, graph, data.GraphWidth, data.Closure);
        int site = Array.FindIndex(masks, mask => mask != 0);
        if (site < 0) throw new Exception("Missing loop lifetime");
        void Check(uint expected)
        {
            var words = new uint[RegisterPlan.Width(capacity)];
            Span<uint> status = stackalloc uint[2];
            RegisterPlan.Define<uint, ScalarWords>(new ScalarWords(words, 0, words.Length), graph, live,
                data.GraphWidth, data.Closure, status);
            if (status[0] != expected || (words[^1] == 0) != (expected != 0))
                throw new Exception("Lifetime verification did not gate publication");
        }
        Check(0);
        masks[site] = 0;
        Check(FrameOwnership.InvalidPlan);
        masks[site] = uint.MaxValue;
        Check(FrameOwnership.InvalidPlan);
    }

    internal static void Run()
    {
        VerifyLifetimePlan();
        var linked = Link().Module;
        int linkedValue = ArrayPrograms.Linked();
        var managed = PeBatch.Pack([File.ReadAllBytes(typeof(Radix).Assembly.Location)]).ExecuteScalar();
        if (managed.Closure[0] != 0 || managed.Graph[^1] != 5)
            throw new Exception("Managed sorter did not close over its five methods");
        var (_, cases) = Compile();
        byte[] image = File.ReadAllBytes(typeof(Fixture).Assembly.Location);
        byte[] module = ResidentCompiler.CompileWasm(image);
        if (!module.SequenceEqual(cases[0].Bytes)) throw new Exception("Placement changed module bytes");
        var shortBuffer = PeBatch.Pack([image], target: new(), outputBytes: 64).ExecuteScalar();
        if (shortBuffer.Publication is not [ResidentWasm.OutputFull, 0] || shortBuffer.Diagnostics[0] != 1)
            throw new Exception("Partial module published");
        byte[] wide = ResidentCompiler.CompileWasm(image, new WasmTarget(Width: AddressWidth.Bits64,
            InitialPages: 2, MaximumPages: 3, Exceptions: FeaturePolicy.Forbidden, BulkMemory: FeaturePolicy.Forbidden));
        // The peak is two 136-element arrays and one 256-element histogram.
        const int peak = 4 * (137 + 137 + 257);
        byte[] sorter = File.ReadAllBytes(typeof(Radix).Assembly.Location);
        byte[] exact = ResidentCompiler.CompileWasm(sorter, new WasmTarget(StackBytes: peak));
        byte[] shortRegion = ResidentCompiler.CompileWasm(sorter, new WasmTarget(StackBytes: peak - 1));
        byte[] rewind = ResidentCompiler.CompileWasm(Entry(ArrayPrograms.LoopAllocation),
            new WasmTarget(StackBytes: 804));
        var limits = new[] {
            (Program: (Func<int>)ArrayPrograms.Returned, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.ReturnedAlias, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.SwitchBorrow, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.WideBorrow, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.Transfer, Bytes: 20004),
            (Program: (Func<int>)ArrayPrograms.CallerAlias, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.LastUse, Bytes: 12004),
            (Program: (Func<int>)ArrayPrograms.RecursiveTransfer, Bytes: 12004),
            (Program: (Func<int>)ArrayPrograms.Direct, Bytes: 20004),
            (Program: (Func<int>)ArrayPrograms.Wrapped, Bytes: 20004),
            (Program: (Func<int>)ArrayPrograms.LoopAlias, Bytes: 32008),
            (Program: (Func<int>)ArrayPrograms.Gaps, Bytes: 20008),
            (Program: (Func<int>)ArrayPrograms.StackRoots, Bytes: 20)
        }.Select(pair => new {
            pair.Bytes, Expected = pair.Program(),
            Fit = ResidentCompiler.CompileWasm(Entry(pair.Program), new WasmTarget(StackBytes: pair.Bytes)),
            Short = ResidentCompiler.CompileWasm(Entry(pair.Program), new WasmTarget(StackBytes: pair.Bytes - 1)),
            Wide = ResidentCompiler.CompileWasm(Entry(pair.Program), new WasmTarget(Width: AddressWidth.Bits64, StackBytes: pair.Bytes))
        }).ToArray();
        int loopValue = ArrayPrograms.LoopAllocation();
        var invalidLayout = PeBatch.Pack([sorter], target: new WasmTarget(StackBase: 0)).ExecuteScalar();
        if (invalidLayout.Publication is not [20, 0]) throw new Exception("Null region base accepted");
        byte[] wideSort = ResidentCompiler.CompileWasm(sorter, new WasmTarget(Width: AddressWidth.Bits64,
            StackBytes: peak, BulkMemory: FeaturePolicy.Forbidden));
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add("""
            const assert = require('node:assert/strict');
            const {linked,linkedValue,Bits,Wide,limits,cases,wide,exact,shortRegion,wideSort,rewind,loopValue} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
            function run(bytes, expected, memory, fault = 0, repeat = 2, limit = 32768) {
                const mod = new WebAssembly.Module(Buffer.from(bytes,'base64'));
                const instance = new WebAssembly.Instance(mod, {env:{memory}});
                assert.equal(WebAssembly.Module.customSections(mod,'il2native').length, 1);
                const e = instance.exports;
                e.start();
                for (let i = 0; i < repeat; i++) {
                    new Uint8Array(memory.buffer).fill(0xa5);
                    assert.equal(e.main(), expected);
                    assert.equal(e.fault?.value ?? 0, fault);
                    if (fault) assert.ok(e.faultOffset.value > 0 || e.faultMethod.value > 0);
                    const bytes = new Uint8Array(memory.buffer);
                    assert.equal(bytes[32767], 0xa5);
                    if (limit < 32768) assert.equal(bytes[32768 + limit], 0xa5);
                }
            }
            for (const test of cases)
                if (!test.Status && !test.Library) run(test.Bytes, test.Expected, new WebAssembly.Memory({initial:1}), test.Fault, test.Fault ? 150 : 2);
            const batch = new WebAssembly.Instance(new WebAssembly.Module(Buffer.from(cases[1].Bytes,'base64')),
                {env:{memory:new WebAssembly.Memory({initial:1})}}).exports;
            batch.start();
            assert.equal(batch.twice(-21), -42);
            assert.equal(batch.nothing(), undefined);
            assert.equal(batch['δοκιμή'](20), 41);
            for (const test of [cases[0], cases.find(t => t.Library)]) {
                const mod = new WebAssembly.Module(Buffer.from(test.Bytes, 'base64'));
                const e = new WebAssembly.Instance(mod,{env:{memory:new WebAssembly.Memory({initial:1})}}).exports;
                assert.equal('main' in e, !test.Library);
                e.start();
                for (const [x,n,y] of Bits) assert.equal(e['bits_λ'](x,n),y);
                for (const [x,n,y] of Wide) assert.equal(e.wide_64(+n,BigInt(x)),BigInt(y));
            }
            for (const t of limits) {
                run(t.Fit, t.Expected, new WebAssembly.Memory({initial:1}), 0, 3, t.Bytes);
                run(t.Short, 0, new WebAssembly.Memory({initial:1}), 2, 3, t.Bytes - 1);
                run(t.Wide, t.Expected, new WebAssembly.Memory({address:'i64', initial:1n}), 0, 3, t.Bytes);
            }
            run(linked, linkedValue, new WebAssembly.Memory({initial:1}));
            run(exact, cases[1].Expected, new WebAssembly.Memory({initial:1}), 0, 12, 2124);
            run(shortRegion, 0, new WebAssembly.Memory({initial:1}), 2, 12, 2123);
            run(rewind, loopValue, new WebAssembly.Memory({initial:1}), 0, 3, 804);
            run(wideSort, cases[1].Expected, new WebAssembly.Memory({address:'i64', initial:1n}));
            run(wide, cases[0].Expected, new WebAssembly.Memory({address:'i64', initial:2n, maximum:3n}));
            """);
        using var node = Process.Start(start)!;
        JsonSerializer.Serialize(node.StandardInput.BaseStream, new { linked, linkedValue, Bits, Wide, limits, cases, wide, exact, shortRegion, wideSort, rewind, loopValue });
        node.StandardInput.Close();
        if (!node.WaitForExit(10000))
        {
            node.Kill();
            throw new TimeoutException("Resident WASM did not terminate");
        }
        if (node.ExitCode != 0) throw new Exception("Resident WASM execution failed");
        Console.WriteLine($"PASS: resident three-assembly calls = {linkedValue}, overloads, reference order, identity and ambiguity checks.");
        Console.WriteLine($"PASS: {Bits.Length + Wide.Length} resident export comparisons each on executable and library.");
        Console.WriteLine($"PASS: resident WASM {cases.Count(c => c.Status == 0)} wasm32 modules, {limits.Length} exact-fit/short lifetime pairs, {limits.Length + 2} wasm64 fixtures, Main = {cases[0].Expected}, Radix = {cases[1].Expected}.");
    }
}
