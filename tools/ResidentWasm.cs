#:project ../src/Il2Native/Compiler/Il2Native.Compiler.csproj
#:property PublishAot=false

using Il2Native.Compiler;
using Il2Native.Compiler.Resident;

if (args.Length < 2 || args.Skip(2).Any(x => x is not ("--wasm64" or "--webgpu-plan") &&
    !x.StartsWith("--reference=", StringComparison.Ordinal)))
{
    Console.Error.WriteLine("Usage: dotnet run --file tools/ResidentWasm.cs -- input.dll output [--reference=path.dll ...] [--wasm64] [--webgpu-plan]");
    return 2;
}

try
{
    var source = Path.GetFullPath(args[0]);
    var output = Path.GetFullPath(args[1]);
    var references = args.Skip(2).Where(x => x.StartsWith("--reference=", StringComparison.Ordinal))
        .Select(x => Path.GetFullPath(x["--reference=".Length..])).ToArray();
    if (references.Append(source).Contains(output, StringComparer.OrdinalIgnoreCase))
        throw new ArgumentException("Choose an output path distinct from every input assembly.");
    var inputs = references.Select(File.ReadAllBytes).ToArray();
    var target = new WasmTarget(Width: args.Contains("--wasm64") ? AddressWidth.Bits64 : AddressWidth.Bits32);
    byte[] image = File.ReadAllBytes(source);
    if (args.Contains("--webgpu-plan"))
        File.WriteAllText(output, ResidentCompiler.PrepareWebGpu(image, inputs, target));
    else
        File.WriteAllBytes(output, ResidentCompiler.CompileWasm(image, inputs, target));
    Console.WriteLine($"Wrote {new FileInfo(output).Length} bytes to {output}");
    return 0;
}
catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
