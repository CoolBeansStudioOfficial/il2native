using System.Text.Json;
using System.Text.Json.Serialization;

namespace Il2Native.Compiler.Resident;

/// <summary>Compile an assembly set from Main and named UnmanagedCallersOnly roots.</summary>
public static class ResidentCompiler
{
    /// <summary>Prepare the immutable upload for compileResident in resident-wasm.mjs.</summary>
    public static string PrepareWebGpu(byte[] assembly, WasmTarget? target = null)
        => PrepareWebGpu(assembly, [], target);

    public static string PrepareWebGpu(byte[] assembly, IReadOnlyList<byte[]> references, WasmTarget? target)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Serialize(Upload(PeBatch.Link(assembly, references, (target ?? WasmTarget.Default).Bind())), options);
    }

    internal static object Upload(PeBatch batch)
    {
        var d = batch.Diagnostics;
        return new
        {
            plan = new { program = batch.WebGpuProgram(), d.Count, d.WordCount, d.Result, d.Steps },
            arena = batch.Bytes.ToArray(),
            diagnostics = batch.ReportCatalog,
            unknownDiagnostic = ResidentDiagnostics.Unknown
        };
    }

    /// <summary>Execute the complete resident definition on the scalar executor.</summary>
    /// <remarks>For modules with faultable operations, inspect the exported fault
    /// global after each entry or named export. Zero means success. Values 1..5 denote overflow,
    /// region exhaustion, null reference, out of bounds and division by zero. faultMethod is the
    /// zero-based directory index and faultOffset is its IL byte offset.</remarks>
    public static byte[] CompileWasm(byte[] assembly, WasmTarget? target = null)
        => CompileWasm(assembly, [], target);

    public static byte[] CompileWasm(byte[] assembly, IReadOnlyList<byte[]> references, WasmTarget? target)
    {
        return PeBatch.Link(assembly, references, (target ?? WasmTarget.Default).Bind()).ExecuteScalar().Artifact(0);
    }
}
