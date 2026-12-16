using System.Diagnostics;
using Il2Native.Compiler;

static byte[] Compile()
{
    using var input = File.OpenRead(typeof(Fixture).Assembly.Location);
    return Compilation.CompileWasm(input);
}

var bytes = Compile();
// This runner's entry takes string[] and cannot use the fixture's calling convention.
using (var runner = File.OpenRead(typeof(Program).Assembly.Location))
{
    try
    {
        Compilation.CompileWasm(runner);
        throw new Exception("Unsupported entry signature was accepted");
    }
    catch (NotSupportedException e) when (e.Message.StartsWith("Expected static int32", StringComparison.Ordinal))
    {
        if (!runner.CanRead) throw new Exception("Compiler closed the caller's stream");
    }
}
Parallel.For(0, 8, _ =>
{
    if (!Compile().SequenceEqual(bytes)) throw new Exception("Non-deterministic module");
});

var node = new ProcessStartInfo("node") { RedirectStandardInput = true, RedirectStandardOutput = true };
node.ArgumentList.Add("-e");
node.ArgumentList.Add("""
    const bytes = require('fs').readFileSync(0);
    const mod = new WebAssembly.Module(bytes);
    const app = new WebAssembly.Instance(mod);
    console.log(app.exports.main());
    """);
using var process = Process.Start(node)!;
process.StandardInput.BaseStream.Write(bytes);
process.StandardInput.Close();
var read = process.StandardOutput.ReadToEndAsync();
if (!process.WaitForExit(5000))
{
    process.Kill();
    throw new TimeoutException("WASM fixture did not terminate");
}
var output = read.GetAwaiter().GetResult();
if (process.ExitCode != 0 || !int.TryParse(output, out int result) || result != Fixture.Main())
    throw new Exception($"Expected {Fixture.Main()}, received {output}");
Console.WriteLine($"PASS: .NET and WASM returned {result}, {bytes.Length} identical bytes across nine compilations.");
