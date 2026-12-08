#nullable enable
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// Exports (SPEC 11.1.2): a static method marked [UnmanagedCallersOnly(EntryPoint = "name")] in the program's assembly
// becomes a WASM export of that name, its parameters and result WASM numbers. No exception crosses an export: the
// export is wrapped, an exception that escapes it is reported through the host's exception-report import (type,
// message, stack trace: Rt.ReportUnhandled) and the export returns its failure value (zero).
public sealed partial class IlCompiler
{
    /// <summary>Each [UnmanagedCallersOnly(EntryPoint = ...)] method of the module, compiled and exported.</summary>
    void RootExports(EcmaModule module)
    {
        foreach (var (name, m) in ExportMethods(module)) Export(name, m);
    }

    void Export(string name, MethodDesc m) => ExportWrapped(name, FunctionFor(m));

    /// <summary>The function exported as name, wrapped: an exception that escapes it is reported, the result is 0.</summary>
    void ExportWrapped(string name, LowFunction inner)
    {
        var t = inner.Type;
        var f = Module.AddFunction("export " + name, t);
        f.Exports.Add(name);
        var e = new LowBuilder(f);
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        for (int i = 0; i < t.Params.Length; i++) e.Get(i);
        e.Call(inner);
        e.Return();
        e.End();
        e.Unreachable();
        e.End();
        // (the exception reported, then let go; the failure value)
        int ex = e.AddLocal(VK.I32);
        e.Set(ex);
        if (TryCoreMethod("Il2Native.Runtime", "Rt", "ReportUnhandled") is { } report) { e.Get(ex); e.Call(FunctionFor(report)); }
        e.Get(ex); e.Call(Rt.Release);
        foreach (var r in t.Results)
        {
            switch (r)
            {
                case VK.I64: e.I64(0); break;
                case VK.F32: e.F32(BitConverter.Int32BitsToSingle(0)); break;
                case VK.F64: e.F64(0); break;
                default: e.I32(0); break;
            }
        }
    }
}
