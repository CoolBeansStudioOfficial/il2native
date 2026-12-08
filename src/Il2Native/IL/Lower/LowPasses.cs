#nullable enable
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

/// <summary>The middle end's passes over the whole program in the IR's low stage, before the back end gets it (SPEC 2:
/// every target-independent optimization is the middle end's). Each pass has its IL2NATIVE_NO_* switch.</summary>
static class LowPasses
{
    public static void Run(LowModule m)
    {
    }
}
