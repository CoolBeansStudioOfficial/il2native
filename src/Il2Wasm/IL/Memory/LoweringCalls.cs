#nullable enable
using System.Collections.Generic;

namespace Il2Wasm.IL.Memory;

/// <summary>
/// The core library's methods that lowering calls by itself (IlCompiler.CoreMethod and TryCoreMethod): a typeof, Object.GetType and a
/// shared generic's type lookup become a call of Type.FromId (FunctionLowering's TypeOf, Runtime2's GetType, CanonicalLookups), an
/// executing assembly a call of RuntimeAssembly.OfIndex, an array store's check a call of Rt.StoreCheck, and so on. No summary names
/// these calls: the IL has none. So every analysis that walks the summaries' calls misses them, and the thread escape analysis
/// (Memory/Threads.cs) took what they run for the main thread's alone: Type.FromId's RuntimeType.Make counted the type table that
/// RuntimeType.s_byId holds with plain counts, every thread runs it, and a lost increment freed the table under the static (t800, t687).
/// Each method listed here is a worker's root in a threaded build, as a finalizer is: what it runs, the statics it touches and what they
/// hold are then a worker's too, by the analysis' own closure. A name lowering asks for that is not listed fails the build
/// (IlCompiler.CoreMethod and TryCoreMethod), so a new call of lowering's cannot be missed, a name it computes included (Throw, PartRt,
/// ArenaRt, CoreFn); the two lookups outside them check it too (Activation's get_TypeId, NativeLibraries' string converters).
/// By name within the type: every overload. Threads.cs gives Type.FromId edges from its requesters instead of a root.
/// </summary>
public static class LoweringCalls
{
    public static readonly HashSet<(string Ns, string Type, string Name)> All =
    [
        ("System", "Type", "FromId"),
        ("System", "RuntimeType", "get_TypeId"),
        ("System", "ThrowHelper", "ThrowArrayTypeMismatchException"),
        ("System", "Environment", "get_ExitCode"),
        ("System", "Delegate", "NewList"),
        ("System", "Delegate", "DynamicValueArgument"),
        ("System", "Delegate", "DynamicArgumentFailed"),
        ("System.Reflection", "RuntimeAssembly", "OfIndex"),
        ("System.Runtime.InteropServices", "Marshal", "SetLastSystemError"),
        ("System.Runtime.InteropServices", "Marshal", "SetLastPInvokeError"),
        ("System.Runtime.InteropServices", "Marshal", "FreeCoTaskMem"),
        ("System.Runtime.InteropServices", "Marshal", "StringToCoTaskMemUTF8"),
        ("System.Runtime.InteropServices", "Marshal", "StringToCoTaskMemUni"),
        ("System.Runtime.InteropServices", "Marshal", "PtrToStringUTF8"),
        ("System.Runtime.InteropServices", "Marshal", "PtrToStringUni"),
        ("Il2Wasm.Runtime", "CommandLine", "MainArgs"),
        ("Il2Wasm.Runtime", "DynamicCastable", "GetImplementation"),
        ("Il2Wasm.Runtime", "DynamicCastable", "IsImplemented"),
        ("Il2Wasm.Runtime", "DynamicCastable", "StoreFits"),
        ("Il2Wasm.Runtime", "DynamicCastable", "ThrowEntryPointNotFound"),
        ("Il2Wasm.Runtime", "DynamicCastable", "ThrowInvalidCast"),
        // (shift 4 piece B: universal code over descriptors, Lower/UniversalLowering.cs)
        ("Il2Wasm.Runtime", "DynDict", "Of"),
        ("Il2Wasm.Runtime", "DynDict", "Fill"),
        ("Il2Wasm.Runtime", "DynLayout", "ArgDescOfId"),
        ("Il2Wasm.Runtime", "DynLayout", "ReleaseAt"),
        ("Il2Wasm.Runtime", "DynLayout", "RetainAt"),
        ("Il2Wasm.Runtime", "DynLayout", "ArenaClearFields"),
        ("Il2Wasm.Runtime", "DynLayout", "ArenaIsSlotField"),
        ("Il2Wasm.Runtime", "DynLayout", "ArenaVisitFields"),
        ("Il2Wasm.Runtime", "DynLayout", "BoxValue"),
        ("Il2Wasm.Runtime", "DynLayout", "CtxLayout"),
        ("Il2Wasm.Runtime", "DynLayout", "FieldAddress"),
        ("Il2Wasm.Runtime", "DynLayout", "InstanceSize"),
        ("Il2Wasm.Runtime", "DynLayout", "ReleaseFields"),
        ("Il2Wasm.Runtime", "DynLayout", "RetainFields"),
        ("Il2Wasm.Runtime", "DynLayout", "StaticAddress"),
        ("Il2Wasm.Runtime", "DynLayout", "UnboxValue"),
        ("Il2Wasm.Runtime", "DynTypes", "Allocate"),
        ("Il2Wasm.Runtime", "DynTypes", "ArrayFor"),
        ("Il2Wasm.Runtime", "DynTypes", "ArrayStore"),
        ("Il2Wasm.Runtime", "DynTypes", "CastFailed"),
        ("Il2Wasm.Runtime", "DynTypes", "CloneArray"),
        ("Il2Wasm.Runtime", "DynTypes", "ClosureContext"),
        ("Il2Wasm.Runtime", "DynTypes", "ClosureTarget"),
        ("Il2Wasm.Runtime", "DynTypes", "ContextFor"),
        ("Il2Wasm.Runtime", "DynTypes", "ContextObject"),
        ("Il2Wasm.Runtime", "DynTypes", "ContextOf"),
        ("Il2Wasm.Runtime", "DynTypes", "EnsureStatics"),
        ("Il2Wasm.Runtime", "DynTypes", "Entry"),
        ("Il2Wasm.Runtime", "DynTypes", "FatPointer"),
        ("Il2Wasm.Runtime", "DynTypes", "Forward"),
        ("Il2Wasm.Runtime", "DynTypes", "IsInstance"),
        ("Il2Wasm.Runtime", "DynTypes", "Lookup"),
        ("Il2Wasm.Runtime", "DynTypes", "LookupGM"),
        ("Il2Wasm.Runtime", "DynTypes", "LookupOn"),
        ("Il2Wasm.Runtime", "DynTypes", "MakeClosure"),
        ("Il2Wasm.Runtime", "DynTypes", "MethodContext"),
        ("Il2Wasm.Runtime", "DynTypes", "NewDynArray"),
        ("Il2Wasm.Runtime", "DynTypes", "NewRefArray"),
        ("Il2Wasm.Runtime", "DynTypes", "ReleaseThreadBlocks"),
        ("Il2Wasm.Runtime", "DynTypes", "StaticBase"),
        ("Il2Wasm.Runtime", "DynTypes", "Unsupported"),
        ("Il2Wasm.Runtime", "FinalizerThread", "Enter"),
        ("Il2Wasm.Runtime", "FinalizerThread", "Escaped"),
        ("Il2Wasm.Runtime", "FinalizerThread", "Leave"),
        ("Il2Wasm.Runtime", "Meta", "AttributeSetter"),
        ("Il2Wasm.Runtime", "ObjectMarks", "Any"),
        ("Il2Wasm.Runtime", "ObjectMarks", "OnDestroy"),
        ("Il2Wasm.Runtime", "ObjectMarks", "OnFinalize"),
        ("Il2Wasm.Runtime", "ObjectMarks", "SetAt"),
        ("Il2Wasm.Runtime", "ObjectMarks", "WeakDying"),
        ("Il2Wasm.Runtime", "RcDiag", "Report"),
        ("Il2Wasm.Runtime", "Rt", "AllocArray"),
        ("Il2Wasm.Runtime", "Rt", "AllocArrayWithHeader"),
        ("Il2Wasm.Runtime", "Rt", "AllocObject"),
        ("Il2Wasm.Runtime", "Rt", "AllocObjectArena"),
        ("Il2Wasm.Runtime", "Rt", "ArenaArrayClear"),
        ("Il2Wasm.Runtime", "Rt", "ArenaArrayCopy"),
        ("Il2Wasm.Runtime", "Rt", "ArenaLink"),
        ("Il2Wasm.Runtime", "Rt", "ArenaLinkAt"),
        ("Il2Wasm.Runtime", "Rt", "ArenaLinkDependent"),
        ("Il2Wasm.Runtime", "Rt", "ArenaLinkFresh"),
        ("Il2Wasm.Runtime", "Rt", "ArenaMove"),
        ("Il2Wasm.Runtime", "Rt", "ArenaPin"),
        ("Il2Wasm.Runtime", "Rt", "ArenaPinElements"),
        ("Il2Wasm.Runtime", "Rt", "ArenaRelease"),
        ("Il2Wasm.Runtime", "Rt", "ArenaReleaseSlow"),
        ("Il2Wasm.Runtime", "Rt", "ArenaRetain"),
        ("Il2Wasm.Runtime", "Rt", "ArenaRetainSlow"),
        ("Il2Wasm.Runtime", "Rt", "ArenaUnlink"),
        ("Il2Wasm.Runtime", "Rt", "ArenaUnlinkAt"),
        ("Il2Wasm.Runtime", "Rt", "ArenaUnlinkDependent"),
        ("Il2Wasm.Runtime", "Rt", "ArenaUnlinkFresh"),
        ("Il2Wasm.Runtime", "Rt", "ArenaVisit"),
        ("Il2Wasm.Runtime", "Rt", "ArenaVisitElement"),
        ("Il2Wasm.Runtime", "Rt", "FMod"),
        ("Il2Wasm.Runtime", "Rt", "FreeObject"),
        ("Il2Wasm.Runtime", "Rt", "FreeObjectArena"),
        ("Il2Wasm.Runtime", "Rt", "HeapUsed"),
        ("Il2Wasm.Runtime", "Rt", "InitFrameObject"),
        ("Il2Wasm.Runtime", "Rt", "LinkSite"),
        ("Il2Wasm.Runtime", "Rt", "LoadRetainSlow"),
        ("Il2Wasm.Runtime", "Rt", "MemStatsReport"),
        ("Il2Wasm.Runtime", "Rt", "OnAsyncCatch"),
        ("Il2Wasm.Runtime", "Rt", "OnCatch"),
        ("Il2Wasm.Runtime", "Rt", "OnThrow"),
        ("Il2Wasm.Runtime", "Rt", "PartAttach"),
        ("Il2Wasm.Runtime", "Rt", "PartDetach"),
        ("Il2Wasm.Runtime", "Rt", "PartListAttach"),
        ("Il2Wasm.Runtime", "Rt", "PartListDetachAll"),
        ("Il2Wasm.Runtime", "Rt", "PartListDetachAt"),
        ("Il2Wasm.Runtime", "Rt", "PartListDetachItem"),
        ("Il2Wasm.Runtime", "Rt", "PartListSlotAttach"),
        ("Il2Wasm.Runtime", "Rt", "PartListSlotDetach"),
        ("Il2Wasm.Runtime", "Rt", "PartReleaseSlow"),
        ("Il2Wasm.Runtime", "Rt", "PartRetainSlow"),
        ("Il2Wasm.Runtime", "Rt", "RaiseFirstChance"),
        ("Il2Wasm.Runtime", "Rt", "RegionExchange"),
        ("Il2Wasm.Runtime", "Rt", "ReportUnhandled"),
        ("Il2Wasm.Runtime", "Rt", "RunDeferredDestroys"),
        ("Il2Wasm.Runtime", "Rt", "StoreCheck"),
        ("Il2Wasm.Runtime", "Rt", "StoreLockAtIf"),
        ("Il2Wasm.Runtime", "Rt", "StoreLockIf"),
        ("Il2Wasm.Runtime", "Rt", "StoreUnlockIf"),
        ("Il2Wasm.Runtime", "Rt", "UpStore"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "CannotCreate"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "DivideByZero"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "IndexOutOfRange"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "InvalidCast"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "InvocationFailed"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "NullReference"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "OutOfMemory"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "Overflow"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "PlatformNotSupported"),
        ("Il2Wasm.Runtime", "ThrowHelpers", "TypeInitFailed"),
        ("Il2Wasm.Runtime", "Threads", "LiveCount"),
        ("Il2Wasm.Runtime", "Threads", "ParkAll"),
        ("Il2Wasm.Runtime", "Threads", "ParkedCount"),
        ("Il2Wasm.Runtime", "Threads", "ResumeAll"),
        ("Il2Wasm.Runtime", "Threads", "Run"),
        ("Il2Wasm.Runtime", "WeakSlots", "ExchangeDependent"),
        ("Il2Wasm.Runtime", "WeakSlots", "LinkDependent"),
        ("Il2Wasm.Runtime", "WeakSlots", "VisitDependents"),
    ];

    /// <summary>IL2WASM_NO_LOWERING_ROOTS=1: as before, for comparisons: the list's methods are no roots, Type.FromId gets no edges
    /// (Memory/Threads.cs), and a late import's requester is the late method itself (IlCompiler.CompileMethodCore), which the
    /// analysis' closure never reaches.</summary>
    public static readonly bool Off = System.Environment.GetEnvironmentVariable("IL2WASM_NO_LOWERING_ROOTS") == "1";

    /// <summary>The method is one of the list's (by its owning type's namespace and name, and its own name).</summary>
    public static bool Contains(Internal.TypeSystem.MethodDesc m) =>
        m.OwningType is Internal.TypeSystem.MetadataType t && Listed(t.GetNamespace(), t.GetName(), m.GetName());

    /// <summary>The name is listed.</summary>
    public static bool Listed(string ns, string type, string name) => All.Contains((ns, type, name));
}
