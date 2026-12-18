using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

internal static class TestConfiguration
{
    internal static TargetDetails Browser32 { get; } = new(TargetArchitecture.Wasm32, TargetOS.Browser, TargetAbi.Unknown);
}
