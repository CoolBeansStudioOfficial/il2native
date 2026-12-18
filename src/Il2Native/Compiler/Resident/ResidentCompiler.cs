using System.Text.Json;
using System.Text.Json.Serialization;

namespace Il2Native.Compiler.Resident;

/// <summary>Compile the reachable integer subset of a single assembly from Main.</summary>
public static class ResidentCompiler
{
    /// <summary>Prepare the immutable upload for compileResident in resident-wasm.mjs.</summary>
    public static string PrepareWebGpu(byte[] assembly, WasmTarget? target = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Serialize(Upload(PeBatch.Pack([assembly], target: target ?? new WasmTarget())), options);
    }

    internal static object Upload(PeBatch batch)
    {
        var d = batch.Diagnostics;
        return new
        {
            plan = new { program = batch.WebGpuProgram(), d.Count, d.WordCount, d.Result, d.Steps },
            arena = batch.Bytes.ToArray()
        };
    }

    /// <summary>Execute the complete resident definition on the scalar executor.</summary>
    public static byte[] CompileWasm(byte[] assembly, WasmTarget? target = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return PeBatch.Pack([assembly], target: target ?? new WasmTarget()).ExecuteScalar().Artifact(0);
    }
}
