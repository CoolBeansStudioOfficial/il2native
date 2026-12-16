using System.Diagnostics;
using System.Buffers.Binary;
using System.Reflection;
using Il2Native.Compiler;

static byte[] Compile()
{
    using var input = File.OpenRead(typeof(Fixture).Assembly.Location);
    return Compilation.CompileWasm(input);
}

var bytes = Compile();
// Verify the optimized fixture still contains a real switch and reject malformed tables.
var dispatch = typeof(Fixture).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!;
var il = dispatch.GetMethodBody()!.GetILAsByteArray()!;
int selector = il.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x02, 0x45]);
if (selector < 0) throw new Exception("Expected ldarg.0 followed by switch");
var image = File.ReadAllBytes(typeof(Fixture).Assembly.Location);
int bodyOffset = image.AsSpan().IndexOf(il);
if (bodyOffset < 0 || image.AsSpan().LastIndexOf(il) != bodyOffset)
    throw new Exception("Expected unique dispatch body");
int count = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(selector + 2));
foreach (var (offset, replacement, diagnostic) in new[]
{
    (2, -1, "Truncated switch table"),
    (6, int.MaxValue, "Invalid switch target"),
    (6, -count * 4, "Invalid branch target")
})
{
    var invalid = (byte[])image.Clone();
    BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(bodyOffset + selector + offset), replacement);
    try
    {
        Compilation.CompileWasm(new MemoryStream(invalid));
        throw new Exception("Malformed switch accepted");
    }
    catch (BadImageFormatException e) when (e.Message == diagnostic) { }
}
// Erasing conv.i8 preserves height but leaves one arm of the join with an int32.
var pick = typeof(Fixture).GetMethod("Pick", BindingFlags.Static | BindingFlags.NonPublic)!;
var pickIL = pick.GetMethodBody()!.GetILAsByteArray()!;
int convert = pickIL.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x04, 0x6a]);
int pickOffset = image.AsSpan().IndexOf(pickIL);
if (convert < 0 || pickOffset < 0 || image.AsSpan().LastIndexOf(pickIL) != pickOffset)
    throw new Exception("Expected a unique mixed-width join");
var mismatched = (byte[])image.Clone();
mismatched[pickOffset + convert + 1] = 0;
try
{
    Compilation.CompileWasm(new MemoryStream(mismatched));
    throw new Exception("Inconsistent stack types accepted");
}
catch (BadImageFormatException e) when (e.Message == "Inconsistent stack types at join") { }

// This runner's entry takes string[] and cannot use the fixture's calling convention.
using (var runner = File.OpenRead(typeof(Program).Assembly.Location))
{
    try
    {
        Compilation.CompileWasm(runner);
        throw new Exception("Unsupported entry signature was accepted");
    }
    catch (NotSupportedException e) when (e.Message == "Unsupported signature element 0x1D")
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
