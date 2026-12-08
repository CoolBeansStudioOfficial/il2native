// ILLink's feature switches (Reach/Substitutions.cs): a static bool property carrying [FeatureSwitchDefinition(name)]
// whose switch has a value becomes a stub returning that value, as ILLink and ILC treat it. Here the switch is
// EventSource.IsSupported, false in browser-wasm's defaults; .NET run without the switch set reads false from AppContext too.
// IL2NATIVE_FEATURE_SWITCH_DEFS_BREAK=1 (the rule broken: the stub returns the opposite value) takes the other branch:
// the module no longer runs as .NET does.
using System;
using System.Diagnostics.CodeAnalysis;

static class Switches
{
    [FeatureSwitchDefinition("System.Diagnostics.Tracing.EventSource.IsSupported")]
    public static bool Tracing => AppContext.TryGetSwitch("System.Diagnostics.Tracing.EventSource.IsSupported", out bool on) && on;
}

static class P
{
    static void Main(string[] args)
    {
        Console.WriteLine(Switches.Tracing ? "tracing on" : "tracing off");
        if (Switches.Tracing) Console.WriteLine("extra " + args.Length);
    }
}
