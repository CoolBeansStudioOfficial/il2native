using System.Diagnostics;
using System.Text.Json;
using Il2Native.Compiler;
using Il2Native.Compiler.Resident;

internal static class ResidentWasmChecks
{
    private sealed record Case(int Expected, uint Status, byte[] Bytes);

    private static (PeBatch Batch, Case[] Cases) Compile()
    {
        var images = new List<byte[]> { File.ReadAllBytes(typeof(Fixture).Assembly.Location) };
        var results = new List<(int Value, uint Status)> { (Fixture.Main(), 0) };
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
                throw new Exception($"Unexpected module publication for lane {lane}");
            return new Case(test.Value, test.Status, test.Status == 0 ? output.Artifact(lane) : []);
        }).ToArray();
        if (output.Diagnostics[0] != cases.Count(c => c.Status != 0))
            throw new Exception("Compilation failures missing from diagnostics");
        return (batch, cases);
    }

    internal static object Vectors()
    {
        var (batch, cases) = Compile();
        return new { upload = ResidentCompiler.Upload(batch), cases };
    }

    internal static void Run()
    {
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
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add("""
            const assert = require('node:assert/strict');
            const {cases,wide} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
            function run(bytes, expected, memory) {
                const mod = new WebAssembly.Module(Buffer.from(bytes,'base64'));
                const instance = new WebAssembly.Instance(mod, {env:{memory}});
                assert.equal(WebAssembly.Module.customSections(mod,'il2native').length, 1);
                instance.exports.start();
                assert.equal(instance.exports.main(), expected);
                assert.equal(instance.exports.main(), expected);
            }
            for (const test of cases)
                if (!test.Status) run(test.Bytes, test.Expected, new WebAssembly.Memory({initial:1}));
            run(wide, cases[0].Expected, new WebAssembly.Memory({address:'i64', initial:2n, maximum:3n}));
            """);
        using var node = Process.Start(start)!;
        JsonSerializer.Serialize(node.StandardInput.BaseStream, new { cases, wide });
        node.StandardInput.Close();
        if (!node.WaitForExit(10000))
        {
            node.Kill();
            throw new TimeoutException("Resident WASM did not terminate");
        }
        if (node.ExitCode != 0) throw new Exception("Resident WASM execution failed");
        Console.WriteLine($"PASS: resident WASM {cases.Count(c => c.Status == 0)} wasm32 modules and wasm64 fixture, Main = {cases[0].Expected}, {module.Length} bytes.");
    }
}
