using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

internal static class TestConfiguration
{
    internal static TargetDetails Browser32 { get; } = new(TargetArchitecture.Wasm32, TargetOS.Browser, TargetAbi.Unknown);
    internal static Il2Native.IL.Ir.IBackEnd NewBackEnd() => new Il2Native.Wasm.WasmTarget();
    internal static Ir.TargetCapabilities BuildTarget(Ir.IBackEnd? backend = null)
    {
        backend ??= NewBackEnd();
        return Il2NativeCompiler.DescribeTarget(backend, backend.HostGlue("js"));
    }
}
