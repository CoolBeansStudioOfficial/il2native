#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

/// <summary>Bytes in the data segment, placed when the module is laid out; Relocs are addresses written into them.</summary>
sealed class Blob : IAddress
{
    public byte[] Bytes = [];
    public int Align = 4;
    public List<(int Off, IAddress Addr)> Relocs = [];
    public int Offset;
    /// <summary>IL2NATIVE_IL_REACH: the compiler's methods that made it.</summary>
    public string? Why;
    public int Address => Offset;
    public bool Immortal => true;
}

/// <summary>The IL CoreLib's side of the runtime: the native libraries it provides (il2native.natives.txt), the intrinsics
/// of upstream's methods (by name, as the operation-tree compiler's Driver.IsUpstreamIntrinsic), the type tables
/// behind TypeInfo, delegates, and the array helpers.</summary>
public sealed partial class IlCompiler
{
    readonly List<Blob> _blobs = [];

    internal Blob DataBlob(byte[] bytes, int align, List<(int, IAddress)>? relocs = null)
    {
        LowModule.SerialOnly("a data blob");
        var b = new Blob { Bytes = bytes, Align = align, Relocs = relocs ?? [], Why = s_reachFile ? GeneratedBy() : null };
        _blobs.Add(b);
        return b;
    }

    LowFunction? _trace;
    /// <summary>IL2NATIVE_IL_TRACE's import (a debugging aid): il2native_trace.enter(a, b, c).</summary>
    internal LowFunction TraceImport => _trace ??= Module.AddImport("il2native_trace", "enter", "trace", new LowSig([VK.I32, VK.I32, VK.I32], []));

    static readonly int? s_watch = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_IL_WATCH"), out int w) ? w : null;
    static readonly int s_watchAt = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_IL_WATCH_AT"), out int wa) ? wa : -1;
    LowGlobal? _watchCount;

    /// <summary>IL2NATIVE_IL_WATCH=address (a debugging aid): each event on the object at that address logged through
    /// the trace import as (kind, its count word, the event's number); kind 1 retain, 2 release, 3 allocated, 4 freed.
    /// IL2NATIVE_IL_WATCH_AT=n traps at event n (its stack shows who).</summary>
    internal void WatchEvent(LowBuilder e, int kind, int addrLocal = 0)
    {
        if (s_watch is not int watch) return;
        if (_watchCount == null) { LowModule.SerialOnly("a global"); _watchCount = new LowGlobal("il2native.watch", VK.I32, true, 0); Module.Globals.Add(_watchCount); }
        e.Get(addrLocal); e.I32(watch); e.Op(LOp.I32Eq);
        e.If();
        e.GGet(_watchCount); e.I32(1); e.Op(LOp.I32Add); e.GSet(_watchCount);
        e.I32(kind * 1000); e.Get(addrLocal); e.Load(LOp.I32Load, 4); e.I32(65536); e.Op(LOp.I32Mul); e.Get(addrLocal); e.Load(LOp.I32Load); e.Op(LOp.I32Add); e.Op(LOp.I32Add); e.GGet(_watchCount); e.I32(0); e.Call(TraceImport);
        e.GGet(_watchCount); e.I32(s_watchAt); e.Op(LOp.I32Eq); e.If(); e.Unreachable(); e.End();
        e.End();
    }

    Blob? _emptyTable;
    /// <summary>A table of no entries (its count, 0, then zeros).</summary>
    internal Blob EmptyTable => _emptyTable ??= DataBlob(new byte[16], 4);

    readonly Dictionary<FieldDesc, Blob> _rva = new();

    /// <summary>A field's data (RuntimeHelpers.InitializeArray, CreateSpan): read-only, in the data segment.</summary>
    internal Blob FieldData(FieldDesc f)
    {
        if (_rva.TryGetValue(f, out var b)) return b;
        var ef = (EcmaField)f.GetTypicalFieldDefinition();
        b = DataBlob(ef.GetFieldRvaData(), 8);
        _rva[f] = b;
        return b;
    }

    // ------------------------------------------------------------------ native libraries

    readonly HashSet<string> _libraries = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string, string), (string type, string method)> _pinvokes = new();
    readonly Dictionary<(string, string, string), (string type, string method)> _internalCalls = new();

    /// <summary>Reads the binding table of the runtime-provided native libraries (the framework's il2native.natives.txt).</summary>
    public void LoadNatives(string path)
    {
        _nativePaths.Add(path);
        // (the native libraries beside the framework's table: the browser pack's libraries' own, as WebAssembly side modules)
        FindNativeLibraries([System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!]);
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var p = line.Split('\t');
            switch (p[0])
            {
                case "library": _libraries.Add(Strip(p[1])); break;
                case "pinvoke": _pinvokes[(Strip(p[1]), p[2])] = (p[3], p[4]); break;
                case "internalcall": _internalCalls[(p[1], p[2], p[3])] = (p[4], p[5]); break;
            }
        }
    }

    static string Strip(string lib) => lib.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || lib.EndsWith(".so") ? Path.GetFileNameWithoutExtension(lib) : lib;

    MethodDesc CoreByMetadataName(string type, string method)
    {
        var parts = type.Split('/');
        int dot = parts[0].LastIndexOf('.');
        var t = _ctx.SystemModule.GetType(Encoding.UTF8.GetBytes(dot < 0 ? "" : parts[0][..dot]), Encoding.UTF8.GetBytes(parts[0][(dot + 1)..]));
        foreach (var nested in parts.Skip(1)) t = t.GetNestedType(Encoding.UTF8.GetBytes(nested));
        return t.GetMethods().FirstOrDefault(m => m.GetName() == method) ?? throw new InvalidOperationException($"natives table: CoreLib has no {type}.{method}");
    }

    static string MetadataName(MetadataType t) =>
        t.ContainingType is MetadataType c ? MetadataName(c) + "/" + t.GetName() : (t.GetNamespace().Length > 0 ? t.GetNamespace() + "." : "") + t.GetName();

    /// <summary>A P/Invoke or an internal call: the runtime method that serves it, or the function that throws what
    /// .NET throws when the library or its entry point is missing (SPEC 9: a build warning names it).</summary>
    /// <summary>The CoreLib method that serves a P/Invoke or an internal call, by the natives table, or null.</summary>
    internal MethodDesc? NativeMethod(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return null;
        if (em.IsPInvoke)
        {
            var md = em.GetPInvokeMethodMetadata();
            var entry = string.IsNullOrEmpty(md.Name) ? em.GetName() : md.Name;
            return _pinvokes.TryGetValue((Strip(md.Module), entry), out var target) ? CoreByMetadataName(target.type, target.method) : null;
        }
        if (em.IsInternalCall)
        {
            var key = (((EcmaModule)em.Module).Assembly.GetName().Name!, MetadataName((MetadataType)em.OwningType), em.GetName());
            return _internalCalls.TryGetValue(key, out var target) ? CoreByMetadataName(target.type, target.method) : null;
        }
        return null;
    }

    LowFunction? NativeFunction(MethodDesc m, EcmaMethod em)
    {
        if (em.IsPInvoke)
        {
            var md = em.GetPInvokeMethodMetadata();
            var lib = Strip(md.Module);
            var entry = string.IsNullOrEmpty(md.Name) ? em.GetName() : md.Name;
            if (_pinvokes.TryGetValue((lib, entry), out var target)) return FunctionFor(CoreByMetadataName(target.type, target.method));
            // (a runtime-provided library may have more entry points in a WASM build beside the framework: libSystem.IO.Compression.Native's Brotli)
            if (_libraries.Contains(lib) && LinkedNativeFunction(m, em, md, entry) is { } beside) return beside;
            if (_libraries.Contains(lib)) return Thrower(m, "System", "EntryPointNotFoundException", $"Unable to find an entry point named '{entry}' in shared library '{md.Module}'.");
            if (LinkedNativeFunction(m, em, md, entry) is { } linked) return linked; // (a library shipped as WASM: NativeLibraries.cs)
            Warn(DiagnosticIds.LibraryWithoutWasm, $"P/Invoke into '{md.Module}' ({entry}): the library has no WASM build in {(PackageOf((EcmaModule)em.Module) is { } pkg ? "the package " + pkg : "the assembly " + ((EcmaModule)em.Module).Assembly.GetName().Name)}; the call throws DllNotFoundException", m);
            return Thrower(m, "System", "DllNotFoundException", $"Unable to load shared library '{md.Module}' or one of its dependencies.");
        }
        if (em.IsInternalCall)
        {
            var key = (((EcmaModule)em.Module).Assembly.GetName().Name!, MetadataName((MetadataType)em.OwningType), em.GetName());
            if (_internalCalls.TryGetValue(key, out var target)) return FunctionFor(CoreByMetadataName(target.type, target.method));
            return null;
        }
        return null;
    }

    /// <summary>The type a generic parameter's DeclaringType gives (as .NET's): its type definition, or its method's declaring type; null for other types.</summary>
    static TypeDesc? GenericParameterOwner(TypeDesc t) => t is GenericParameterDesc gp
        ? gp.AssociatedTypeOrMethod switch { TypeDesc owner => owner, MethodDesc m => m.OwningType, _ => null }
        : null;

    LowFunction Thrower(MethodDesc m, string ns, string type, string message)
    {
        var f = Module.AddFunction(m.ToString(), Sig(m));
        var t = (MetadataType)_ctx.SystemModule.GetType(Encoding.UTF8.GetBytes(ns), Encoding.UTF8.GetBytes(type));
        var ctor = t.GetMethods().First(x => x.IsConstructor && x.Signature.Length == 1 && x.Signature[0].IsString);
        Constructed(t);
        var e = new LowBuilder(f);
        int ex = e.AddLocal(VK.I32);
        e.I32(IlContext.InstanceSize(t)); e.Tid(TypeId(t)); e.Call(Rt.AllocObject); e.Set(ex);
        e.Get(ex); e.I32Addr(StringLiteral(message)); e.Call(FunctionFor(ctor));
        e.Get(ex); e.Throw(ExceptionTag);
        return f;
    }

    // ------------------------------------------------------------------ upstream's intrinsics, by name

    /// <summary>Upstream methods the runtime implements (their IL is the JIT's placeholder), as the old compiler did.</summary>
    /// <summary>The CoreLib methods TryUpstreamIntrinsic replaces (keep in step with its cases): their IL is not what
    /// runs, so the constant propagation reads nothing from it (Reach/ProgramFacts.Opaque).</summary>
    static readonly HashSet<string> s_upstreamIntrinsics =
    [
        "System.Double.ConvertToIntegerNative", "System.IO.Stream.HasOverriddenBeginEndRead", "System.IO.Stream.HasOverriddenBeginEndWrite", "System.Numerics.BitOperations.LeadingZeroCount", "System.Numerics.BitOperations.Log2", "System.Numerics.BitOperations.PopCount",
        "System.Numerics.BitOperations.RotateLeft", "System.Numerics.BitOperations.RotateRight", "System.Numerics.BitOperations.TrailingZeroCount", "System.Object.GetType",
        "System.Runtime.CompilerServices.RuntimeHelpers.GetRawData", "System.Runtime.CompilerServices.RuntimeHelpers.IsBitwiseEquatable",
        "System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences", "System.Runtime.CompilerServices.RuntimeHelpers.ObjectHasComponentSize",
        "System.Runtime.CompilerServices.Unsafe.AddByteOffset", "System.Runtime.CompilerServices.Unsafe.AreSame", "System.Runtime.CompilerServices.Unsafe.As",
        "System.Runtime.CompilerServices.Unsafe.AsPointer", "System.Runtime.CompilerServices.Unsafe.AsRef", "System.Runtime.CompilerServices.Unsafe.ByteOffset",
        "System.Runtime.CompilerServices.Unsafe.Copy", "System.Runtime.CompilerServices.Unsafe.CopyBlock", "System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned",
        "System.Runtime.CompilerServices.Unsafe.InitBlock", "System.Runtime.CompilerServices.Unsafe.InitBlockUnaligned", "System.Runtime.CompilerServices.Unsafe.IsAddressGreaterThan",
        "System.Runtime.CompilerServices.Unsafe.IsAddressLessThan", "System.Runtime.CompilerServices.Unsafe.SizeOf", "System.Runtime.CompilerServices.Unsafe.SkipInit",
        "System.Runtime.CompilerServices.Unsafe.SubtractByteOffset", "System.Runtime.CompilerServices.Unsafe.Unbox", "System.Single.ConvertToIntegerNative",
        "System.SpanHelpers.ClearWithoutReferences", "System.SpanHelpers.Memmove", "System.SpanHelpers.memmove", "System.SpanHelpers.memset",
        "System.Threading.Interlocked.CompareExchange", "System.Threading.Interlocked.Exchange", "System.Threading.Interlocked.MemoryBarrier",
        "System.Threading.Volatile.ReadBarrier", "System.Threading.Volatile.WriteBarrier",
    ];

    public static bool IsUpstreamIntrinsic(MethodDesc m) => m.OwningType is MetadataType ot
        && s_upstreamIntrinsicNames.Contains(m.GetName())
        && s_upstreamIntrinsics.Contains((ot.GetNamespace().Length > 0 ? ot.GetNamespace() + "." : "") + ot.GetName() + "." + m.GetName());

    /// <summary>The methods' own names among s_upstreamIntrinsics: most calls are of none, and are answered with no name built.</summary>
    static readonly HashSet<string> s_upstreamIntrinsicNames = new(s_upstreamIntrinsics.Select(x => x[(x.LastIndexOf('.') + 1)..]), StringComparer.Ordinal);

    internal bool TryUpstreamIntrinsic(LowBuilder e, MethodDesc m, Node n, FunctionLowering fl)
    {
        if (m.OwningType is not MetadataType ot || ot.Module != _ctx.SystemModule) return false;
        if (TryActivation(e, m, n, fl)) return true;
        var type = (ot.GetNamespace().Length > 0 ? ot.GetNamespace() + "." : "") + ot.GetName();
        var name = m.GetName();
        TypeDesc? T0() => m.Instantiation.Length > 0 ? m.Instantiation[0] : null;
        switch (type + "." + name)
        {
            // (the assembly of the method that calls it, known here: CoreCLR walks the stack to it. The IR inliner does
            // not splice a body with this call into another method: Ir/Inline.cs's CallsExecutingAssembly)
            case "System.Reflection.Assembly.GetExecutingAssembly" when Inline.IsExecutingAssembly(m):
                _assembliesWanted = true;
                e.I32(fl.Method.GetTypicalMethodDefinition() is EcmaMethod caller ? AssemblyIndex(caller.Module) : 0);
                e.Call(FunctionFor(CoreMethod("System.Reflection", "RuntimeAssembly", "OfIndex")));
                break;
            case "System.Runtime.CompilerServices.Unsafe.AsPointer":
            case "System.Runtime.CompilerServices.Unsafe.AsRef":
                fl.PushArgs(n); break;
            case "System.Runtime.CompilerServices.Unsafe.As":
                fl.PushArgs(n);
                // (As<T>(object): the reference as T, a count of its own unless the plan borrows it, 2.1's forwarding)
                if (n.Kind == VK.Ref && fl.LoadRetains(n)) e.Call(Rt.Retain);
                break;
            case "System.Runtime.CompilerServices.Unsafe.AreSame": fl.PushArgs(n); e.Op(LOp.I32Eq); break;
            case "System.Runtime.CompilerServices.Unsafe.IsAddressGreaterThan": fl.PushArgs(n); e.Op(LOp.I32GtU); break;
            case "System.Runtime.CompilerServices.Unsafe.IsAddressLessThan": fl.PushArgs(n); e.Op(LOp.I32LtU); break;
            case "System.Runtime.CompilerServices.Unsafe.AddByteOffset": fl.PushArgs(n); e.Op(LOp.I32Add); break;
            case "System.Runtime.CompilerServices.Unsafe.SubtractByteOffset": fl.PushArgs(n); e.Op(LOp.I32Sub); break;
            case "System.Runtime.CompilerServices.Unsafe.ByteOffset":
            {
                // (origin, target): target - origin
                fl.PushArgs(n);
                int t = e.AddLocal(VK.I32);
                e.Set(t); e.I32(-1); e.Op(LOp.I32Mul); e.Get(t); e.Op(LOp.I32Add);
                break;
            }
            case "System.Runtime.CompilerServices.Unsafe.Copy":
                if (Kinds.Counted(T0()!)) throw new NotSupportedException($"Unsafe.Copy of {T0()} (counted)");
                fl.PushArgs(n); e.I32(SizeOfAny(T0()!)); e.Emit(LOp.MemoryCopy); break;
            case "System.Runtime.CompilerServices.Unsafe.CopyBlock":
            case "System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned":
                fl.PushArgs(n); e.Emit(LOp.MemoryCopy); break;
            case "System.Runtime.CompilerServices.Unsafe.InitBlock":
            case "System.Runtime.CompilerServices.Unsafe.InitBlockUnaligned":
                fl.PushArgs(n); e.Emit(LOp.MemoryFill); break;
            case "System.Runtime.CompilerServices.Unsafe.SkipInit": fl.PushArgs(n); e.Drop(); break;
            case "System.Runtime.CompilerServices.Unsafe.Unbox": fl.PushArgs(n); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); break;
            case "System.Runtime.CompilerServices.Unsafe.SizeOf": e.I32(SizeOfAny(T0()!)); break;
            case "System.SpanHelpers.memmove": case "System.SpanHelpers.Memmove":
                if (m.HasInstantiation) return false;
                fl.PushArgs(n); e.Emit(LOp.MemoryCopy); break;
            case "System.SpanHelpers.memset": fl.PushArgs(n); e.Emit(LOp.MemoryFill); break;
            case "System.SpanHelpers.ClearWithoutReferences":
            {
                fl.PushArgs(n);
                int len = e.AddLocal(VK.I32);
                e.Set(len); e.I32(0); e.Get(len); e.Emit(LOp.MemoryFill);
                break;
            }
            // (byte and ushort: upstream's "must expand intrinsic" calls itself; the 8- and 16-bit atomics)
            case "System.Threading.Interlocked.Exchange" when m.Signature[1].Category is TypeFlags.Byte or TypeFlags.UInt16:
            {
                // (a null location throws NullReferenceException before the exchange: the location checked, as upstream's)
                fl.PushArgs(n);
                int val = e.AddLocal(VK.I32);
                e.Set(val); e.Call(Rt.NonNull); e.Get(val);
                e.Emit(m.Signature[1].Category == TypeFlags.Byte ? LOp.I32AtomicRmw8XchgU : LOp.I32AtomicRmw16XchgU, 0, m.Signature[1].Category == TypeFlags.Byte ? 0 : 1);
                break;
            }
            case "System.Threading.Interlocked.CompareExchange" when m.Signature[1].Category is TypeFlags.Byte or TypeFlags.UInt16:
            {
                // (location, value, comparand) -> the instruction's (address, expected, replacement)
                fl.PushArgs(n);
                int cmp = e.AddLocal(VK.I32), val = e.AddLocal(VK.I32);
                e.Set(cmp); e.Set(val); e.Call(Rt.NonNull); e.Get(cmp); e.Get(val);
                e.Emit(m.Signature[1].Category == TypeFlags.Byte ? LOp.I32AtomicRmw8CmpxchgU : LOp.I32AtomicRmw16CmpxchgU, 0, m.Signature[1].Category == TypeFlags.Byte ? 0 : 1);
                break;
            }
            case "System.Threading.Interlocked.MemoryBarrier":
            case "System.Threading.Volatile.ReadBarrier":
            case "System.Threading.Volatile.WriteBarrier":
                if (ThreadBuild) e.Emit(LOp.AtomicFence); // (one thread: nothing; threads: Threads.cs)
                break;
            case "System.Runtime.CompilerServices.RuntimeHelpers.GetRawData": fl.PushArgs(n); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); break;
            case "System.Runtime.CompilerServices.RuntimeHelpers.IsBitwiseEquatable":
                e.I32(T0() is { } bt && (bt.IsPrimitive || bt.IsEnum || bt.IsPointer) && bt.Category is not (TypeFlags.Single or TypeFlags.Double) ? 1 : 0); break;
            case "System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences":
                e.I32(Kinds.Counted(T0()!) ? 1 : 0); break;
            case "System.Runtime.CompilerServices.RuntimeHelpers.ObjectHasComponentSize":
            {
                // a string or an array
                fl.PushArgs(n);
                e.Load(LOp.I32Load, 4); e.Call(HasComponentSizeFn()); break;
            }
            // (Stream: whether the exact type overrides BeginRead or EndRead, BeginWrite or EndWrite, as the CLR answers it: ReadAsync and
            // WriteAsync then go through the overrides, not the Read and Write the base class would run)
            case "System.IO.Stream.HasOverriddenBeginEndRead":
            case "System.IO.Stream.HasOverriddenBeginEndWrite":
            {
                bool rd = name == "HasOverriddenBeginEndRead";
                fl.PushArgs(n);
                MethodDesc Slot(string s) => ot.GetMethods().First(x => x.GetName() == s);
                e.Call(OverriddenFn(name, [Slot(rd ? "BeginRead" : "BeginWrite"), Slot(rd ? "EndRead" : "EndWrite")]));
                break;
            }
            case "System.Object.GetType":
                fl.PushArgs(n);
                e.Call(Rt.NonNull); if (CanonActive) e.Call(ExactTidFn); else e.Load(LOp.I32Load, 4); e.Call(FunctionFor(CoreMethod("System", "Type", "FromId")));
                break;
            case "System.Double.ConvertToIntegerNative": case "System.Single.ConvertToIntegerNative":
            {
                fl.PushArgs(n);
                bool d = ot.GetName() == "Double";
                var to = T0()!;
                bool i64 = Kinds.Of(to) == VK.I64, un = !Kinds.IsSigned(to);
                e.Op(i64 ? (d ? (un ? LOp.I64TruncSatF64U : LOp.I64TruncSatF64S) : (un ? LOp.I64TruncSatF32U : LOp.I64TruncSatF32S))
                    : (d ? (un ? LOp.I32TruncSatF64U : LOp.I32TruncSatF64S) : (un ? LOp.I32TruncSatF32U : LOp.I32TruncSatF32S)));
                int sz = Kinds.SizeOf(to);
                if (sz < 4)
                {
                    // clamped to the narrow type's range
                    int t = e.AddLocal(VK.I32);
                    int lo = un ? 0 : -(1 << (sz * 8 - 1)), hi = un ? (1 << (sz * 8)) - 1 : (1 << (sz * 8 - 1)) - 1;
                    e.Set(t);
                    e.Get(t); e.I32(lo); e.Get(t); e.I32(lo); e.Op(LOp.I32GtS); e.Select(); e.Set(t);
                    e.Get(t); e.I32(hi); e.Get(t); e.I32(hi); e.Op(LOp.I32LtS); e.Select();
                }
                break;
            }
            case "System.Numerics.BitOperations.LeadingZeroCount":
            case "System.Numerics.BitOperations.TrailingZeroCount":
            case "System.Numerics.BitOperations.PopCount":
            case "System.Numerics.BitOperations.Log2":
            {
                fl.PushArgs(n);
                bool l = Kinds.Of(m.Signature[0]) == VK.I64;
                if (name == "Log2")
                {
                    // 31 - clz(v | 1) (63 for a 64-bit value)
                    if (l) { e.I64(1); e.Op(LOp.I64Or); e.Op(LOp.I64Clz); e.Op(LOp.I32WrapI64); e.I32(63); }
                    else { e.I32(1); e.Op(LOp.I32Or); e.Op(LOp.I32Clz); e.I32(31); }
                    int t = e.AddLocal(VK.I32);
                    e.Set(t); e.Get(t); e.Op(LOp.I32Xor); // (31 - x == 31 ^ x for x in 0..31)
                    break;
                }
                e.Op(name switch
                {
                    "LeadingZeroCount" => l ? LOp.I64Clz : LOp.I32Clz,
                    "TrailingZeroCount" => l ? LOp.I64Ctz : LOp.I32Ctz,
                    _ => l ? LOp.I64Popcnt : LOp.I32Popcnt,
                });
                if (l) e.Op(LOp.I32WrapI64);
                break;
            }
            case "System.Numerics.BitOperations.RotateLeft":
            case "System.Numerics.BitOperations.RotateRight":
            {
                fl.PushArgs(n);
                bool l = Kinds.Of(m.Signature[0]) == VK.I64;
                if (l) e.Op(LOp.I64ExtendI32U);
                e.Op(name == "RotateLeft" ? (l ? LOp.I64Rotl : LOp.I32Rotl) : (l ? LOp.I64Rotr : LOp.I32Rotr));
                break;
            }
            default: return false;
        }
        fl.SetResult(n);
        return true;
    }

    /// <summary>The runtime's compile-time switches (Rt.No*, the *Break test hooks, the reports): IL2NATIVE_* at compile
    /// time, as the operation-tree compiler bakes them.</summary>
    static bool IsSwitch(string key, out int value)
    {
        value = 0;
        if (!key.StartsWith("Rt.")) return false;
        var name = key[3..];
        string Snake(string s) => string.Concat(s.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + c : char.ToUpperInvariant(c).ToString()));
        string? Env(string s) => Environment.GetEnvironmentVariable("IL2NATIVE_" + s);
        if (name == "NoPlainParts")
        {
            value = Env("NO_PLAIN_PARTS") == "1" || Env("PLAIN_PARTS") != "1" && string.IsNullOrEmpty(Env("PLAIN_PARTS_BREAK")) ? 1 : 0;
            return true;
        }
        if (name is "NodePathBreak" or "PlainPartsBreak") { value = int.TryParse(Env(Snake(name)), out var v) ? v : 0; return true; }
        if (name is "NoOwnedChain" or "NoDropCheck" or "ChainWalk" or "NoNodePath" or "NoFreeList" or "NoArrayReplace" or "NoHotLists" or "HotListsBreak" or "NoFairLocks") { value = (int)Ir.Constants.Switch(name)!.Value; return true; }
        if (name.StartsWith("No") && name.Length > 2 && char.IsUpper(name[2]) || name is "SlotWalkBreak" or "DropCheckBreak" or "DropStats" or "StaleHolds" or "ArenaReport")
        {
            value = Env(Snake(name)) == "1" ? 1 : 0;
            return true;
        }
        return false;
    }

    /// <summary>A generic definition named by a string literal operand ("System.IEquatable`1"), in CoreLib.</summary>
    internal MetadataType GenericDefinition(Node literal)
    {
        if (literal.Op != Opc.LdStr) throw new NotSupportedException("a generic definition named by a string that is not a literal");
        var name = (string)literal.X!;
        int dot = name.LastIndexOf('.');
        return _ctx.SystemModule.GetType(Encoding.UTF8.GetBytes(name[..dot]), Encoding.UTF8.GetBytes(name[(dot + 1)..]));
    }

    /// <summary>A value's size; 0 for a universal value (one over __UniversalCanon: its size is its descriptor's at run time, the universal part's
    /// Kinds.IsUniversal, written here with the type system's own test so this file builds without B).</summary>
    internal static int SizeOfAny(TypeDesc t) => Kinds.Of(t) == VK.Struct
        ? (t.Category is TypeFlags.ValueType or TypeFlags.Nullable && t.IsCanonicalSubtype(CanonicalFormKind.Universal) ? 0 : ((DefType)t).InstanceFieldSize.AsInt)
        : Kinds.SizeOf(t);

    LowFunction? _hasComponentSize;
    LowFunction HasComponentSizeFn() => _hasComponentSize ??= Module.AddFunction("rt.has_component_size", new LowSig([VK.I32], [VK.I32]));

    // ------------------------------------------------------------------ type tables (TypeInfo.*)

    readonly Dictionary<string, LowFunction> _typeTables = new();

    Blob? _typeNames, _programTypes;
    /// <summary>The names of the types the program can ask for by name (TypeInfo.NameTable; Type.GetType(string),
    /// Assembly.GetType): [count], then (minus the name's length, type id) for each reflectable type: the name itself is
    /// the type's FullName, made when a name of that length is looked for.</summary>
    internal Blob NameTableBlob => _typeNames ??= DataBlob(new byte[4], 4);
    /// <summary>The program's types (TypeInfo.ProgramTypes; Assembly.GetTypes of the program): [count], the ids of the
    /// reflectable types of the program's assembly, in metadata order.</summary>
    internal Blob ProgramTypesBlob => _programTypes ??= DataBlob(new byte[4], 4);

    /// <summary>Once the program's types are asked for (Assembly.GetTypes, GetExportedTypes, Module.GetTypes read TypeInfo.ProgramTypes): every
    /// type of the program's assembly is one the program can get a Type object of, as .NET lists them all (generic definitions as such),
    /// and so one Activator can make. True when any is new.</summary>
    bool RequestProgramTypes()
    {
        if (_programTypes == null || (_programModule ?? ProgramModule) is not { } pm) return false;
        bool any = false;
        foreach (var t in pm.GetAllTypes())
        {
            if (t.GetName() == "<Module>" || _typeOfs.Contains(t)) continue;
            Reflectable(t); NoteTypeOf(t);
            any = true;
        }
        return any;
    }

    Blob? _memberTokens;
    /// <summary>The program's members by metadata token (TypeInfo.MemberTokens; Module.ResolveMethod, ResolveField and ResolveMember
    /// of the program's module): [count], then (token, handle) for each method, constructor and field of the program's assembly, by
    /// token; the handle is the member's record entry, as ldtoken's (TokenAddress), 0 when it has none.</summary>
    internal Blob MemberTokensBlob => _memberTokens ??= DataBlob(new byte[4], 4);
    /// <summary>IL2NATIVE_NO_MEMBER_TOKENS=1: the table stays empty (Module.ResolveMethod and ResolveField throw).</summary>
    static readonly bool s_noMemberTokens = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MEMBER_TOKENS") == "1";
    readonly List<(int Token, object Member)> _tokenTable = new();
    /// <summary>The static constructors the token table lists: their records are made (a type's records leave them out otherwise,
    /// MemberRecords.cs), as .cctor with no invoke thunk.</summary>
    readonly HashSet<MethodDesc> _tokenCctors = new();

    /// <summary>Once the program resolves a metadata token of its module (Module.ResolveMethod and the like read TypeInfo.MemberTokens),
    /// every method, constructor and field of the program's assembly can be the answer, as NativeAOT keeps them when an assembly's
    /// metadata is kept whole: each is a member the code takes the handle of (NoteToken), so its record is made. A member of a
    /// generic type's definition has no record of its own and is left out. True when any is new.</summary>
    bool RequestMemberTokens()
    {
        if (_memberTokens == null || s_noMemberTokens || _tokenTable.Count > 0 || (_programModule ?? ProgramModule) is not { } pm) return false;
        foreach (var t in pm.GetAllTypes())
        {
            if (t is not Internal.TypeSystem.Ecma.EcmaType et || et.HasInstantiation) continue;
            foreach (var m in et.GetMethods())
                if (m is Internal.TypeSystem.Ecma.EcmaMethod em && !em.HasInstantiation)
                {
                    if (m.IsStaticConstructor) _tokenCctors.Add(m);
                    _tokenTable.Add((System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(em.Handle), m));
                    NoteToken(m);
                }
            foreach (var f in et.GetFields())
                if (f is Internal.TypeSystem.Ecma.EcmaField ef)
                {
                    _tokenTable.Add((System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(ef.Handle), f));
                    NoteToken(f);
                }
        }
        _tokenTable.Sort((a, b) => a.Token.CompareTo(b.Token));
        // (the records are made only with the table of each type's record: the members' handles are their entries in it)
        TypeTable("meta");
        return _tokenTable.Count > 0;
    }

    void EmitMemberTokens()
    {
        if (_memberTokens == null) return;
        var bytes = new byte[4 + 8 * _tokenTable.Count];
        BitConverter.GetBytes(_tokenTable.Count).CopyTo(bytes, 0);
        var relocs = new List<(int, IAddress)>();
        for (int i = 0; i < _tokenTable.Count; i++)
        {
            var (token, member) = _tokenTable[i];
            BitConverter.GetBytes(token).CopyTo(bytes, 4 + 8 * i);
            relocs.Add((8 + 8 * i, new LateAddr(() => TokenAddress(member))));
        }
        _memberTokens.Bytes = bytes;
        _memberTokens.Relocs = relocs;
    }

    static readonly bool s_noOpenInstanceEntries = Environment.GetEnvironmentVariable("IL2NATIVE_NO_OPEN_INSTANCE_ENTRIES") == "1";
    Blob? _instances;
    /// <summary>The table of generic instances (TypeInfo.Instances, GenericTypeDefinition and MakeGenericType read it):
    /// [count] then per instance of a type the program names [definition id, instance id, argument count, argument ids...].
    /// Filled when the ids are final (EmitTypeTables); the definitions are made reflectable with their instances.</summary>
    internal Blob InstancesTable => _instances ??= DataBlob(new byte[4], 4);

    Blob? _mdArrays;
    /// <summary>The table of the constructed arrays that are not vectors (TypeInfo.MdArrays, DynArrays.ProgramMdArray reads it): [count] then
    /// [element id, rank, array id] each. Only a constructed type can be an object's header (its destroy, copies and casts exist). Filled when the
    /// ids are final (EmitTypeTables).</summary>
    internal Blob MdArraysTable => _mdArrays ??= DataBlob(new byte[4], 4);

    /// <summary>A table by type id, filled when the module's types are known.</summary>
    internal LowFunction TypeTable(string kind) =>
        _typeTables.TryGetValue(kind, out var f) ? f : _typeTables[kind] = Module.AddFunction("rt.type_" + kind + "_by_id", new LowSig([VK.I32], [VK.I32]));

    internal bool TryTypeInfo(LowBuilder e, string name)
    {
        if (name == "MdArrays") { e.I32Addr(MdArraysTable); return true; }
        // (IL2NATIVE_NO_MADE_POINTERS=1: no table; every answer is -2, and DynTypes.PointerFor throws as before)
        if (name == "PointerOf" && s_noMadePointers) { e.Drop(); e.I32(-2); return true; }
        string? kind = name switch
        {
            "FullName" => "name", "Name" => "short_name", "Namespace" => "namespace", "Flags" => "flags", "Flags2" => "flags2",
            "BaseId" => "base", "ElementId" => "element", "Rank" => "rank", "CorElementType" => "cor", "Size" => "size",
            "BoxOffset" => "box_offset", "EnumInfo" => "enum_info", "Interfaces" => "interfaces", "DeclaringId" => "declaring",
            "Attributes" => "attrs", "GenericArgs" => "generic_args", "ArrayOf" => "array_of", "ArrayDeclared" => "array_decl", "PointerOf" => "pointer_of", "AssemblyOf" => "assembly", "Meta" => "meta",
            "Marshaling" => "marshal", "NullableInfo" => "nullable_info", "Variance" => "variance", "Nested" => "nested", "GenericParam" => "generic_param", "GenericParamMethod" => "generic_param_method",
            "DelegateArity" => "delegate_arity",
            _ => null,
        };
        if (kind == null) return false;
        e.Call(TypeTable(kind));
        return true;
    }

    /// <summary>Every type the tables name has an id: bases, elements, interfaces, generic arguments, containing types.</summary>
    void CloseTypeIds()
    {
        // (the types a Type object, an object's GetType() or a type name can be of: the objects' types, typeof's,
        // handles', Rt.TypeIdOf's, then what the tables lead to from those; other ids only serve casts and dispatch,
        // and have no names and empty table entries. IL2NATIVE_NO_REFLECTABLE_TYPES=1, or without the constant
        // propagation that sees typeof: every type)
        bool all = AllReflectable;
        ReflectableClosure(commit: true);
        _allTypesReflectable = all;
        if (Environment.GetEnvironmentVariable("IL2NATIVE_IL_ROUNDS_TRACE") == "1") Console.Error.WriteLine($"reflectable: {(all ? "all" : _reflectable.Count.ToString())} of {_types.Count} types; tables {string.Join(",", _typeTables.Keys)}");
    }

    /// <summary>The reflectable types: the type objects, the constructed types and the types lowering made reflectable, closed
    /// over the tables the program reads (every type with an id in the all-reflectable modes). One computation, two users:
    /// CloseTypeIds (commit: the types get ids and are made reflectable) and the box-from-id round step, BoxFromIdRound (not commit:
    /// the same closure on a copy, nothing changed, the list returned).</summary>
    List<TypeDesc> ReflectableClosure(bool commit)
    {
        bool all = AllReflectable;
        // (the state the closure grows: lowering's own, or a copy of it)
        var types = commit ? _types : new List<TypeDesc>(_types);
        var typeSet = commit ? null : new HashSet<TypeDesc>(_types);
        var refl = commit ? _reflectableOrder : new List<TypeDesc>(_reflectableOrder);
        var reflSet = commit ? null : new HashSet<TypeDesc>(_reflectable);
        void Id(TypeDesc t) { if (commit) TypeId(t); else if (typeSet!.Add(t)) types.Add(t); }
        void Refl(TypeDesc t) { if (commit) { Reflectable(t); return; } Id(t); if (reflSet!.Add(t)) refl.Add(t); }
        if (!all) foreach (var t in Facts.TypeObjects) Refl(t);
        // (the preallocated typeof objects lowering made (RtPrealloc.cs): types the program has a Type object of, even where the
        // fixed point did not mark the typeof (a node lowering asked for late), as Mono.RuntimeStructs or
        // PreserveBaseOverridesAttribute in CoreLib's reflection paths were)
        if (!all) foreach (var t in _rtEntryOrder) Refl(t);
        foreach (var t in _constructedOrder) Refl(t);
        var list = all ? types : refl;
        void Add(TypeDesc t) { Id(t); if (!all) Refl(t); }
        Func<string, bool> table = k => _typeTables.ContainsKey(k) && (k is not ("array_of" or "pointer_of") || !all);
        // (the arrays and pointers of a type among `types`, as of each call, in their order there: an index by element that
        // follows the list as it grows (it only grows), rather than a copy of the whole list per type, which made the
        // closure quadratic (f449: 2.7 GB of copies))
        var byElement = new Dictionary<TypeDesc, List<TypeDesc>>();
        int indexed = 0;
        IEnumerable<TypeDesc> Known(TypeDesc t)
        {
            for (; indexed < types.Count; indexed++)
                if (types[indexed] is ParameterizedType pt)
                {
                    if (!byElement.TryGetValue(pt.ParameterType, out var l)) byElement[pt.ParameterType] = l = [];
                    l.Add(pt);
                }
            return byElement.TryGetValue(t, out var of) ? of.ToArray() : [];
        }
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            TypeObjectRelations(t, table, _instances != null, s_noKnownIndex ? () => new List<TypeDesc>(types) : () => Known(t), Add);
        }
        return list;
    }

    /// <summary>The types a type object of t leads to, that so have type objects too: its base, element, interfaces, generic
    /// arguments, generic definition (with `definitions`), declaring type or generic parameter owner, and the single-dimension
    /// arrays and the pointer types of it among `known()` (each by its table: `table(name)`). One relation, two users: CloseTypeIds (lowering's
    /// reflectable types, by the tables the program reads) and the reach's "a type object of T can exist" (Memory/Solver.cs,
    /// BoxesFromIds: every relation, a superset).</summary>
    /// <summary>IL2NATIVE_NO_KNOWN_INDEX=1: ReflectableClosure copies the whole type list for each type's arrays and pointers
    /// (for measuring; the module is the same).</summary>
    static readonly bool s_noKnownIndex = Environment.GetEnvironmentVariable("IL2NATIVE_NO_KNOWN_INDEX") == "1";

    internal static void TypeObjectRelations(TypeDesc t, Func<string, bool> table, bool definitions, Func<IEnumerable<TypeDesc>> known, Action<TypeDesc> add)
    {
        if (table("base") && t.BaseType is { } b) add(b);
        if (table("element") && t is ParameterizedType p) add(p.ParameterType);
        if (table("interfaces")) foreach (var it in t.RuntimeInterfaces) add(it);
        if (table("generic_args")) foreach (var a in t.Instantiation) add(a);
        // (a function pointer's return and parameter types: its generic_args entry, FunctionPointerReturnAndParameterTypes)
        if (table("generic_args") && t is FunctionPointerType fpt)
        {
            add(fpt.Signature.ReturnType is ByRefType rr ? rr.ParameterType : fpt.Signature.ReturnType);
            for (int i = 0; i < fpt.Signature.Length; i++) add(fpt.Signature[i] is ByRefType pr ? pr.ParameterType : fpt.Signature[i]);
        }
        if (definitions && t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } gi && !gi.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) add(gi.GetTypeDefinition());
        if (table("declaring") && t is MetadataType { ContainingType: { } ct }) add(ct);
        if (table("declaring") && GenericParameterOwner(t) is { } gpo) add(gpo);
        if (table("array_of")) foreach (var x in known()) if (x is ArrayType { IsSzArray: true } a && a.ElementType == t) add(x);
        // (MakePointerType answers with the program's pointer type of a type it can see, so that pointer type is seen too)
        if (table("pointer_of")) foreach (var x in known()) if (x is PointerType pt && pt.ParameterType == t) add(x);
    }

    /// <summary>The box-from-id round (Memory/BoxesFromIds.cs): when a site that makes an object of a type given as a type object was lowered,
    /// every reflectable value type it can make is constructed, or the compile fails here naming the type (a box of it would
    /// have no dispatch case: a trap at run time).</summary>
    void CheckBoxesFromIds()
    {
        bool site = false;
        foreach (var m in _functions.Keys) if (Il2Native.IL.Memory.Solver.IsBoxFromIdSite(m)) { site = true; break; }
        if (!site) return;
        foreach (var t in _allTypesReflectable ? _types : _reflectableOrder)
            if (Il2Native.IL.Memory.Solver.IsBoxableFromId(t) && !_constructed.Contains(t))
                Il2Native.IL.Memory.Solver.BoxFromIdGap($"B11d: a box from a type id can make {t}, but the reach never constructed it");
    }

    /// <summary>The box-from-id round step, after lowering: in Reach (the single compile with no facts) and in
    /// CompileDataflow after LowerPhase. When this lowering lowered a box-from-id site, the boxable value types of the
    /// reflectable closure (ReflectableClosure, CloseTypeIds' own computation) that are not constructed are constructed by
    /// lowering, in a stable order; CompileDataflow roots them (BoxFromIdSeeds) and resumes the engine, so the next lowering
    /// reaches them as constructed, and the request (Solver.RequestRound) stands until then. Both sets only grow, so it ends.
    /// With no facts (IL2NATIVE_NO_SCCP) lowering's construction alone covers them: dispatch and destroy are made from the
    /// constructed types after lowering; with no resume left, a type that declares virtual methods of its own is the gap error instead
    /// (the memory analyses' callee lists are the solve's). What GenerateLate alone makes reflectable is CheckBoxesFromIds' hard error.</summary>
    void BoxFromIdRound()
    {
        if (_solver == null) return;
        bool site = false;
        foreach (var m in _functions.Keys) if (Il2Native.IL.Memory.Solver.IsBoxFromIdSite(m)) { site = true; break; }
        if (!site) return;
        var missing = new List<TypeDesc>();
        foreach (var t in ReflectableClosure(commit: false))
            if (Il2Native.IL.Memory.Solver.IsBoxableFromId(t) && !_constructed.Contains(t) && Il2Native.IL.Memory.Solver.BoxFromIdSeedable(t)) missing.Add(t);
        if (missing.Count == 0) return;
        missing.Sort((a, b) => string.CompareOrdinal(Il2Native.IL.Memory.StableKey.Of(a), Il2Native.IL.Memory.StableKey.Of(b)));
        // (a resume after this lowering: CompileDataflow sets _resumeLeft before LowerPhase, and the engine resumes from the types
        // constructed here; the single compile with no facts has none)
        bool roundAfter = _resumeLeft ?? false;
        foreach (var t in missing)
        {
            // (no round after this one: the memory analyses' callee lists for a Top receiver are the solve's, which never saw t, so
            // a method t declares itself (an override, or an interface's implementation) is missing from them; a hard error (a warning
            // under IL2NATIVE_BOXFROMID_CHECK=warn) and not an analysis silently missing a callee. A type with no
            // method of its own (an enum, a plain struct) runs only its base's methods, which the solve has)
            if (!roundAfter && DeclaresVirtual(t))
            {
                Il2Native.IL.Memory.Solver.BoxFromIdGap($"B11d: a box from a type id can make {t}, which declares virtual methods the solve never saw (lowering made it reflectable after the reach, and no round follows)");
                continue;
            }
            if (s_boxFromIdTrace) Console.Error.WriteLine($"b11d: round {_round}: constructed by lowering, for a box from a type id: {t}");
            Constructed(t);
            // (the types constructed here are the roots CompileDataflow resumes the engine from)
            (BoxFromIdSeeds ??= []).Add(t);
        }
        // (on the dataflow path the request is satisfied by the engine's resume: the next lowering is a fresh compiler whose solver
        // never saw it; if no resume follows, CheckEncodable raises the box-from-id error)
        if (roundAfter)
            _solver.RequestRound($"B11d: a box from a type id can make {missing[0]}, which lowering made reflectable after the reach (the engine's resumes ran out)");
    }

    /// <summary>The type declares a virtual method of its own: an override, or a method that implements an interface's.</summary>
    static bool DeclaresVirtual(TypeDesc t)
    {
        foreach (var m in t.GetMethods()) if (m.IsVirtual) return true;
        return false;
    }

    static readonly bool s_boxFromIdTrace = Environment.GetEnvironmentVariable("IL2NATIVE_BOXFROMID_TRACE") == "1";
    /// <summary>The types BoxFromIdRound constructed for boxes from type ids in this lowering (null: none): the roots CompileDataflow
    /// resumes the engine from.</summary>
    internal List<TypeDesc>? BoxFromIdSeeds;
    /// <summary>On the dataflow path, whether the engine has a resume left after this lowering (CompileDataflow); null on the rounds.</summary>
    internal bool? _resumeLeft;

    static readonly bool s_allReflectable = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFLECTABLE_TYPES") == "1";
    /// <summary>Every type with an id is reflectable (IL2NATIVE_NO_REFLECTABLE_TYPES=1, or no constant propagation): CloseTypeIds's `all`.</summary>
    internal static bool AllReflectable => s_allReflectable || Il2Native.IL.Reach.ProgramFacts.Off;
    readonly HashSet<TypeDesc> _reflectable = [];
    readonly List<TypeDesc> _reflectableOrder = [];
    bool _allTypesReflectable = true;

    internal void Reflectable(TypeDesc t) { if (Wave is { } wave) { wave.Note(Il2Native.IL.Cache.NoteKind.Reflectable, t); return; } TypeId(t); if (_reflectable.Add(t)) _reflectableOrder.Add(t); }

    /// <summary>A type whose name and table entries the program can see.</summary>
    bool IsReflectable(TypeDesc t) => _allTypesReflectable || _reflectable.Contains(t);

    static string ShortName(TypeDesc t) => t switch
    {
        ArrayType a => ShortName(a.ElementType) + (a.IsSzArray ? "[]" : a.Rank == 1 ? "[*]" : "[" + new string(',', a.Rank - 1) + "]"),
        PointerType p => ShortName(p.ParameterType) + "*",
        ByRefType r => ShortName(r.ParameterType) + "&",
        MetadataType m => m.GetName(),
        FunctionPointerType => "", // (CoreCLR: a function pointer's Name is empty)
        _ => t.ToString()!,
    };

    static string NamespaceOf(TypeDesc t)
    {
        while (t is ParameterizedType p) t = p.ParameterType;
        // (a generic parameter: its owner's, as .NET's)
        if (GenericParameterOwner(t) is { } owner) t = owner;
        while (t is MetadataType { ContainingType: { } c }) t = c;
        return t is MetadataType m ? m.GetNamespace() : "";
    }

    /// <summary>A generic parameter GenericParameterAttributes: variance (1 covariant, 2 contravariant) and the special constraints.</summary>
    static int GenericAttributes(GenericParameterDesc g)
    {
        int a = (int)g.Variance;
        if (g.HasReferenceTypeConstraint) a |= 4;
        if (g.HasNotNullableValueTypeConstraint) a |= 8;
        if (g.HasDefaultConstructorConstraint) a |= 16;
        return a;
    }

    readonly Dictionary<TypeDesc, int> _varianceKeys = new();

    /// <summary>An instance of a generic type with variant parameters: [the definition's key, the count, each parameter's variance
    /// (0 none, 1 covariant, 2 contravariant)] (null for any other type): what the run-time assignability follows
    /// (TypeInfo.IsAssignable).</summary>
    Blob? VarianceBlob(TypeDesc t)
    {
        if (t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false } || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return null;
        var def = t.GetTypeDefinition();
        var vs = new int[def.Instantiation.Length];
        bool any = false;
        for (int i = 0; i < vs.Length; i++)
        {
            var v = ((GenericParameterDesc)def.Instantiation[i]).Variance;
            vs[i] = (v & GenericVariance.Covariant) != 0 ? 1 : (v & GenericVariance.Contravariant) != 0 ? 2 : 0;
            any |= vs[i] != 0;
        }
        if (!any) return null;
        if (!_varianceKeys.TryGetValue(def, out var key)) _varianceKeys[def] = key = _varianceKeys.Count + 1;
        return DataBlob([.. BitConverter.GetBytes(key), .. BitConverter.GetBytes(vs.Length), .. vs.SelectMany(BitConverter.GetBytes)], 4);
    }

    /// <summary>A Nullable layout: hasValue offset | value offset &lt;&lt; 16 (0: not one).</summary>
    static int NullableInfoOf(TypeDesc t)
    {
        if (!t.IsNullable || t is not DefType dt || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return 0;
        // (a universal template, Nullable<__UniversalCanon>: no compile-time layout; a made instance's is its run-time one, DynLayout)
        if (IlContext.HasUniversal(t)) return 0;
        int has = -1, val = -1;
        foreach (var f in dt.GetFields())
        {
            if (f.IsStatic) continue;
            if (f.GetName() == "hasValue") has = IlContext.FieldOffset(f);
            else if (f.GetName() == "value") val = IlContext.FieldOffset(f);
        }
        return has < 0 || val < 0 ? 0 : has | val << 16;
    }

    static int CorElementType(TypeDesc t)
    {
        switch (t.Category)
        {
            case TypeFlags.SzArray: return 0x1D;
            case TypeFlags.Array: return 0x14;
            case TypeFlags.Pointer: return 0x0F;
            case TypeFlags.FunctionPointer: return 0x1B;
            case TypeFlags.Boolean: return 0x02; case TypeFlags.Char: return 0x03; case TypeFlags.SByte: return 0x04; case TypeFlags.Byte: return 0x05;
            case TypeFlags.Int16: return 0x06; case TypeFlags.UInt16: return 0x07; case TypeFlags.Int32: return 0x08; case TypeFlags.UInt32: return 0x09;
            case TypeFlags.Int64: return 0x0A; case TypeFlags.UInt64: return 0x0B; case TypeFlags.Single: return 0x0C; case TypeFlags.Double: return 0x0D;
            case TypeFlags.IntPtr: return 0x18; case TypeFlags.UIntPtr: return 0x19; case TypeFlags.Void: return 0x01;
        }
        if (t is GenericParameterDesc gp) return gp.Kind == GenericParameterKind.Type ? 0x13 : 0x1E;
        if (t.IsString) return 0x0E;
        if (t.IsObject) return 0x1C;
        // (an instance of a generic type is GENERICINST; its definition, typeof(List<>), is a class or a value type, as in the runtime: IsTypeDefinition reads this)
        if (t.HasInstantiation && !t.IsGenericDefinition) return 0x15;
        return t.IsValueType ? 0x11 : 0x12;
    }

    static int Flags(TypeDesc t)
    {
        int f = 0;
        if (t.IsValueType) f |= 1;
        if (t.IsEnum) f |= 2;
        if (t.IsArray) f |= 4;
        if (t.IsInterface) f |= 8;
        if (t.HasInstantiation) f |= 16;
        if (t.IsPrimitive && !t.IsEnum) f |= 32;
        return f;
    }

    public static int Flags2(TypeDesc t)
    {
        int f = 0;
        // (an open type, typeof(KeyValuePair<,>) or a signature variable's array: no layout, nothing counted)
        bool counted = t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) ? false : t switch
        {
            ArrayType a => Kinds.Counted(a.ElementType),
            MetadataType { IsValueType: false } c => ((DefType)c).ContainsGCPointers,
            _ => t.IsValueType && Kinds.Counted(t),
        };
        if (counted) f |= 1;
        // (a signature variable, !0 of an open type's generic arguments: the type system cannot say whether it is
        // ByRef-like until a substitution, and asserts if asked; as a generic parameter under .NET, it is not)
        if (t is not SignatureVariable && t.IsByRefLike) f |= 2;
        if (t.HasInstantiation) f |= 4;
        if (t is MetadataType { ContainingType: not null }) f |= 8;
        if (t.IsDelegate) f |= 16;
        if (t.IsPointer) f |= 32;
        if (t.IsGenericDefinition) f |= 64;
        if (t.IsNullable) f |= 128;
        // (a function pointer of an unmanaged calling convention: delegate* unmanaged<...>)
        if (t is FunctionPointerType fp && (fp.Signature.Flags & MethodSignatureFlags.UnmanagedCallingConventionMask) != 0) f |= 256;
        // (an immortal-instance class: MemberwiseClone and GetUninitializedObject mark the object they make immortal, Memory/ImmortalInstances.cs)
        if (Il2Native.IL.Memory.ImmortalInstances.AnyOn && Il2Native.IL.Memory.ImmortalInstances.Marked(t)) f |= 512;
        return f;
    }

    static int Attributes(TypeDesc t)
    {
        if (t is ParameterizedType) return 0x1 | 0x100 | 0x2000;
        if (t is not EcmaType et) return t is MetadataType m2 && m2.GetTypeDefinition() is EcmaType d2 ? (int)d2.Attributes : 0;
        return (int)et.Attributes;
    }

    /// <summary>The tables' bodies: per kind, a table in the data read by the final type id (an id out of range reads
    /// type 0's entry; a by-ref type, Meta.ByRef, its element's).</summary>
    /// <summary>The first single-dimension array type (in order of type ids) of each element type.</summary>
    Dictionary<TypeDesc, TypeDesc> ArrayOfTable()
    {
        if (_arrayOf != null && _arrayOfCount == _typeIds.Count) return _arrayOf;
        var r = new Dictionary<TypeDesc, TypeDesc>();
        foreach (var k in _typeIds.Keys) if (k is ArrayType { IsSzArray: true } a && (s_noUnknownArrays || _constructed.Contains(k))) r.TryAdd(a.ElementType, k); // (one with no code is no array to make)
        _arrayOfCount = _typeIds.Count;
        return _arrayOf = r;
    }
    /// <summary>The first single-dimension array type of each element type that has an id, constructed or not: the type the program names, a Type object and no more.</summary>
    Dictionary<TypeDesc, TypeDesc> ArrayDeclaredTable()
    {
        if (_arrayDeclared != null && _arrayDeclaredCount == _typeIds.Count) return _arrayDeclared;
        var r = new Dictionary<TypeDesc, TypeDesc>();
        foreach (var k in _typeIds.Keys) if (k is ArrayType { IsSzArray: true } a) r.TryAdd(a.ElementType, k);
        _arrayDeclaredCount = _typeIds.Count;
        return _arrayDeclared = r;
    }
    Dictionary<TypeDesc, TypeDesc>? _arrayDeclared;
    int _arrayDeclaredCount;

    /// <summary>The pointer type of each element type that has one with an id (TypeInfo.PointerOf: MakePointerType's answer is the program's own
    /// pointer type when it names one).</summary>
    Dictionary<TypeDesc, TypeDesc> PointerOfTable()
    {
        if (_pointerOf != null && _pointerOfCount == _typeIds.Count) return _pointerOf;
        var r = new Dictionary<TypeDesc, TypeDesc>();
        foreach (var k in _typeIds.Keys) if (k is PointerType p) r.TryAdd(p.ParameterType, k);
        _pointerOfCount = _typeIds.Count;
        return _pointerOf = r;
    }
    Dictionary<TypeDesc, TypeDesc>? _pointerOf;
    int _pointerOfCount;
    /// <summary>IL2NATIVE_NO_MADE_POINTERS=1: MakePointerType of a type whose pointer type the program does not name throws NotSupportedException, as before
    /// (TypeInfo.PointerOf answers -2; no __Canon* template).</summary>
    internal static readonly bool s_noMadePointers = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MADE_POINTERS") == "1";
    Dictionary<TypeDesc, TypeDesc>? _arrayOf;
    int _arrayOfCount;

    void EmitTypeTables(Func<TypeDesc, int> final, int count, TypeDesc?[] byFinal)
    {
        var lists = new Dictionary<string, Blob>();
        Blob Ids(IEnumerable<TypeDesc> types)
        {
            var ids = types.Where(x => _typeIds.ContainsKey(x)).Select(final).ToList();
            var key = string.Join(",", ids);
            if (!lists.TryGetValue(key, out var a))
                lists[key] = a = DataBlob([.. BitConverter.GetBytes(ids.Count), .. ids.SelectMany(BitConverter.GetBytes)], 4);
            return a;
        }
        int IdOr(TypeDesc? t) => t != null && _typeIds.ContainsKey(t) ? final(t) : -1;
        // (a function pointer's [count, return id, parameter ids...]: a byref one as its type's id with Meta.ByRef, -1 for a type with no id)
        Blob FnPtrIds(FunctionPointerType fp)
        {
            var b = new List<byte>(BitConverter.GetBytes(fp.Signature.Length + 1));
            void One(TypeDesc x) => b.AddRange(BitConverter.GetBytes(x is ByRefType br ? (IdOr(br.ParameterType) is var bi and >= 0 ? bi | 0x40000000 : -1) : IdOr(x)));
            One(fp.Signature.ReturnType);
            for (int i = 0; i < fp.Signature.Length; i++) One(fp.Signature[i]);
            return DataBlob([.. b], 4);
        }
        // (a generic parameter's DeclaringType: the generic type it belongs to, or the declaring type of its generic method)
        if (_typeNames != null)
        {
            var nb = new List<byte>();
            int made = 0;
            foreach (var t in _types)
            {
                if (!IsReflectable(t) || t is not MetadataType || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsGenericDefinition) continue;
                var name = TypeName(t);
                // (a generic definition by its FullName, as Type.GetType names it: without its parameters, "List`1", where
                // TypeName has "List`1[T]"; TypeInfo.TypeByPlainName drops them likewise)
                if (t.IsGenericDefinition && name.IndexOf('[') is int pb and > 0) name = name[..pb];
                nb.AddRange(BitConverter.GetBytes(-name.Length)); nb.AddRange(BitConverter.GetBytes(final(t)));
                made++;
            }
            _typeNames.Bytes = [.. BitConverter.GetBytes(made), .. nb];
        }
        if (_programTypes != null)
        {
            var pb = new List<byte>();
            int made = 0;
            if ((_programModule ?? ProgramModule) is { } pm)
                foreach (var t in pm.GetAllTypes())
                {
                    if (t.GetName() == "<Module>" || !_typeIds.ContainsKey(t) || !IsReflectable(t)) continue;
                    pb.AddRange(BitConverter.GetBytes(final(t)));
                    made++;
                }
            _programTypes.Bytes = [.. BitConverter.GetBytes(made), .. pb];
        }
        EmitMemberTokens();
        if (_instances != null)
        {
            var ib = new List<byte>();
            int made = 0;
            foreach (var t in _types)
            {
                // (an instance over a generic method's own parameters, IEnumerable<!!0> as a made method's parameter type, has its definition too: GetGenericTypeDefinition)
                if (t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false } it || (s_noOpenInstanceEntries && it.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) || !IsReflectable(t)) continue;
                var def = it.GetTypeDefinition();
                if (!_typeIds.ContainsKey(def) || Enumerable.Range(0, it.Instantiation.Length).Any(i => !_typeIds.ContainsKey(it.Instantiation[i]))) continue;
                ib.AddRange(BitConverter.GetBytes(final(def))); ib.AddRange(BitConverter.GetBytes(final(t))); ib.AddRange(BitConverter.GetBytes(it.Instantiation.Length));
                for (int i = 0; i < it.Instantiation.Length; i++) ib.AddRange(BitConverter.GetBytes(final(it.Instantiation[i])));
                made++;
            }
            _instances.Bytes = [.. BitConverter.GetBytes(made), .. ib];
        }
        if (_mdArrays != null)
        {
            var mb = new List<byte>();
            int made = 0;
            foreach (var t in _constructedOrder)
            {
                if (t is not ArrayType { IsSzArray: false } at || !_typeIds.ContainsKey(at.ElementType)) continue;
                mb.AddRange(BitConverter.GetBytes(final(at.ElementType))); mb.AddRange(BitConverter.GetBytes(at.Rank)); mb.AddRange(BitConverter.GetBytes(final(at)));
                made++;
            }
            _mdArrays.Bytes = [.. BitConverter.GetBytes(made), .. mb];
        }
        FillAttributeData(final);
        foreach (var (kind, fn) in _typeTables)
        {
            // (no type has a record: the table is not made, and Meta reads 0)
            if (kind == "meta" && _typeAttributes.Count == 0 && _typeMembers.Count == 0) { new LowBuilder(fn).I32(0); continue; }
            if (kind == "marshal" && _marshalWanted.Count == 0) { new LowBuilder(fn).I32(0); continue; }
            Func<TypeDesc, (IAddress?, int)> entry = kind switch
            {
                "name" => t => (StringLiteral(TypeName(t)), 0),
                "short_name" => t => (StringLiteral(ShortName(t)), 0),
                "namespace" => t => (StringLiteral(NamespaceOf(t)), 0),
                "flags" => t => (null, Flags(t)),
                "flags2" => t => (null, Flags2(t)),
                "base" => t => (null, IdOr(t.BaseType)),
                "element" => t => (null, IdOr((t as ParameterizedType)?.ParameterType)),
                "rank" => t => (null, t is ArrayType a ? a.Rank : 0),
                "cor" => t => (null, CorElementType(t)),
                "generic_param_method" => t => (t is GenericParameterDesc { Kind: GenericParameterKind.Method } gm ? new LateAddr(() => _gpMethod.TryGetValue(gm, out var dm) && _entryOf.TryGetValue(dm, out var ef) ? ef() : 0) : null, 0),
                "generic_param" => t => (null, t is GenericParameterDesc g ? g.Index | (GenericAttributes(g) << 16) : -1),
                "size" => t => (null, t is DefType dt && !t.IsInterface && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) ? (t.IsValueType ? SizeOfAny(t) : IlContext.InstanceSize(dt)) : 0),
                "box_offset" => t => (null, t.IsValueType ? IlContext.ObjectHeader : 0),
                "interfaces" => t => (Ids(t.RuntimeInterfaces), 0),
                "generic_args" => t => (t is FunctionPointerType fpt ? FnPtrIds(fpt) : Ids(Enumerable.Range(0, t.Instantiation.Length).Select(i => t.Instantiation[i])), 0),
                "declaring" => t => (null, IdOr((t as MetadataType)?.ContainingType ?? GenericParameterOwner(t))),
                "attrs" => t => (null, Attributes(t)),
                "array_of" => t => (null, IdOr(ArrayOfTable().GetValueOrDefault(t))),
                "array_decl" => t => (null, IdOr(ArrayDeclaredTable().GetValueOrDefault(t))),
                "pointer_of" => t => (null, IdOr(PointerOfTable().GetValueOrDefault(t))),
                "assembly" => t => (null, AssemblyIndexOf(t)),
                "enum_info" => t => (t.IsEnum ? EnumInfo(t) : null, 0),
                "meta" => t => (TypeRecord(t, final), 0),
                "marshal" => t => (MarshalRecord(t, final), 0),
                "nullable_info" => t => (null, NullableInfoOf(t)),
                "variance" => t => (VarianceBlob(t), 0),
                "nested" => t => (Ids(_nested.TryGetValue(t, out var nl) ? nl : []), 0),
                "delegate_arity" => t => (null, t.IsDelegate && !t.IsGenericDefinition && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any) ? DelegateInvokeOf(t).Signature.Length : -1),
                _ => throw new NotSupportedException("type table " + kind),
            };
            var vals = new (IAddress? a, int v)[count];
            // (an open generic type, typeof(List<>), has no layout)
            for (int i = 0; i < count; i++) vals[i] = byFinal[i] is { IsGenericDefinition: true } && kind is "size" or "flags2" or "box_offset" ? (null, kind == "flags2" ? 64 | 4 | (byFinal[i] is MetadataType { IsByRefLike: true } ? 2 : 0) : 0)
                : byFinal[i] is { } t && (IsReflectable(t) || kind is not ("name" or "short_name" or "namespace")) ? entry(t) : (kind is "name" or "short_name" or "namespace" ? (StringLiteral(""), 0) : kind is "interfaces" or "generic_args" or "nested" ? (Ids([]), 0) : (null, kind is "base" or "element" or "declaring" or "array_of" or "pointer_of" or "delegate_arity" ? -1 : 0));
            var blob = new byte[count * 4];
            var relocs = new List<(int, IAddress)>();
            for (int i = 0; i < count; i++)
            {
                if (vals[i].a != null) relocs.Add((i * 4, vals[i].a!));
                else BitConverter.GetBytes(vals[i].v).CopyTo(blob, i * 4);
            }
            var table = DataBlob(blob, 4, relocs);
            var e = new LowBuilder(fn);
            int id = e.AddLocal(VK.I32);
            e.Get(0); e.Set(id);
            // (a by-ref type: its element's entry, except what differs for a by-ref)
            e.Get(0); e.I32(0x40000000); e.Op(LOp.I32And);
            e.If();
            switch (kind)
            {
                case "cor": e.I32(0x10); e.Return(); break;
                case "element": e.Get(0); e.I32(0x3FFFFFFF); e.Op(LOp.I32And); e.Return(); break;
                case "flags2" or "attrs" or "rank" or "size" or "box_offset" or "flags": e.I32(0); e.Return(); break;
                case "base" or "declaring" or "array_of" or "array_decl" or "pointer_of": e.I32(-1); e.Return(); break;
                default: e.Get(0); e.I32(0x3FFFFFFF); e.Op(LOp.I32And); e.Set(id); break;
            }
            e.End();
            // (an id above the program's: a made instance or a made array, DynTypes.cs; it answers some kinds itself, the others as its template or
            // definition does)
            if (_dynEntry != null)
            {
                e.Get(id); e.I32(count); e.Op(LOp.I32GeU); e.If();
                int dk = DynKind(kind);

                if (dk >= 0) { e.I32(dk); e.Get(id); e.Call(_dynEntry!); e.Return(); }
                else { e.Get(id); e.Call(_dynForward!); e.Set(id); }
                e.End();
            }
            e.Get(id); e.I32(count); e.Op(LOp.I32GeU); e.If(); e.I32(0); e.Set(id); e.End();
            e.Get(id); e.I32(2); e.Op(LOp.I32Shl); e.I32Addr(table); e.Op(LOp.I32Add); e.Load(LOp.I32Load);
        }
    }

    readonly Dictionary<TypeDesc, Blob> _enumInfo = new();

    /// <summary>An enum's table: [count][flags][size][unsigned] then 16-byte entries (value as i64, name).</summary>
    Blob EnumInfo(TypeDesc et)
    {
        if (_enumInfo.TryGetValue(et, out var b)) return b;
        var def = (EcmaType)et.GetTypeDefinition();
        bool unsigned = !Kinds.IsSigned(et.UnderlyingType);
        var dedup = new List<(long value, string name)>();
        foreach (var f in def.GetFields())
        {
            if (!f.IsLiteral) continue;
            var ef = (EcmaField)f;
            var reader = ef.MetadataReader;
            var c = reader.GetConstant(reader.GetFieldDefinition(ef.Handle).GetDefaultValue());
            var br = reader.GetBlobReader(c.Value);
            long v = c.TypeCode switch
            {
                System.Reflection.Metadata.ConstantTypeCode.SByte => br.ReadSByte(), System.Reflection.Metadata.ConstantTypeCode.Byte => br.ReadByte(),
                System.Reflection.Metadata.ConstantTypeCode.Int16 => br.ReadInt16(), System.Reflection.Metadata.ConstantTypeCode.UInt16 => br.ReadUInt16(),
                System.Reflection.Metadata.ConstantTypeCode.Int32 => br.ReadInt32(), System.Reflection.Metadata.ConstantTypeCode.UInt32 => br.ReadUInt32(),
                System.Reflection.Metadata.ConstantTypeCode.Int64 => br.ReadInt64(), System.Reflection.Metadata.ConstantTypeCode.UInt64 => (long)br.ReadUInt64(),
                System.Reflection.Metadata.ConstantTypeCode.Char => br.ReadChar(), System.Reflection.Metadata.ConstantTypeCode.Boolean => br.ReadBoolean() ? 1 : 0,
                _ => 0,
            };
            if (!dedup.Any(x => x.value == v)) dedup.Add((v, f.GetName()));
        }
        dedup.Sort((a, c) => ((ulong)a.value).CompareTo((ulong)c.value));
        bool flags = def.HasCustomAttribute("System", "FlagsAttribute");
        var blob = new List<byte>();
        var relocs = new List<(int, IAddress)>();
        void I32b(int v) => blob.AddRange(BitConverter.GetBytes(v));
        I32b(dedup.Count); I32b(flags ? 1 : 0); I32b(Kinds.SizeOf(et.UnderlyingType)); I32b(unsigned ? 1 : 0);
        foreach (var (value, name) in dedup)
        {
            blob.AddRange(BitConverter.GetBytes(value));
            relocs.Add((blob.Count, StringLiteral(name))); I32b(0); I32b(0);
        }
        b = DataBlob([.. blob], 8, relocs);
        _enumInfo[et] = b;
        return b;
    }

    // ------------------------------------------------------------------ arrays (Il2NativeArrays.*)

    static readonly bool s_noSameArrayMove = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SAME_ARRAY_MOVE") == "1";
    readonly Dictionary<string, LowFunction> _arrayFns = new();
    /// <summary>IL2NATIVE_NO_CLEAR_IN_ORDER=1: Array.Clear of references releases them all before the zeros (as before).</summary>
    static readonly bool s_noClearInOrder = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CLEAR_IN_ORDER") == "1";

    /// <summary>A function over an array object, by its type: rank, elem_size, counted, copy, clear, assign.</summary>
    internal LowFunction ArrayFn(string kind) => _arrayFns.TryGetValue(kind, out var f) ? f : _arrayFns[kind] = Module.AddFunction("rt.array_" + kind, kind switch
    {
        "copy" => new LowSig([VK.I32, VK.I32, VK.I32, VK.I32, VK.I32, VK.I32], []),
        "clear" => new LowSig([VK.I32, VK.I32, VK.I32, VK.I32], []),
        "assign" => new LowSig([VK.I32, VK.I32, VK.I32], [VK.I32]),
        _ => new LowSig([VK.I32], [VK.I32]),
    });

    void EmitArrayFns(Func<TypeDesc, int> final)
    {
        var arrays = _constructedOrder.OfType<ArrayType>().ToList();
        foreach (var (kind, fn) in _arrayFns)
        {
            var e = new LowBuilder(fn);
            int tid = e.AddLocal(VK.I32);
            // (copy: the destination's type, its third argument)
            e.Get(kind == "copy" ? 2 : 0); e.Load(LOp.I32Load, 4); e.Set(tid);
            var cases = new List<(TypeDesc, int, Action)>();
            foreach (var a in arrays)
            {
                // (the universal array: DynArrays' functions over its descriptor, Lower/UniversalArrays.cs)
                if (IsUnivArray(a)) { cases.Add((a, final(a), () => EmitUnivArrayFn(e, kind))); continue; }
                var et = a.ElementType;
                int es = SizeOfAny(et);
                cases.Add((a, final(a), () => {
                // (the offset of element 0: a constant, or a rank-generic template's from its rank, CanonicalArrays.cs)
                var d = kind is "copy" or "clear" ? DataAtCase(e, a, tid) : default;
                switch (kind)
                {
                    case "rank" when RankGeneric(a): e.Get(tid); EmitTemplateRankOfId(e); e.I32(1); e.Op(LOp.I32Shl); e.I32(1); e.Op(LOp.I32Or); e.Return(); break;
                    case "rank": e.I32(ArrayLayoutCode(a)); e.Return(); break;
                    case "elem_size": e.I32(es); e.Return(); break;
                    case "counted": e.I32(Kinds.Counted(et) ? 1 : 0); e.Return(); break;
                    case "copy" when _groups is { } g3 && g3.IsInsideElements(a) && Kinds.Of(et) == VK.Struct:
                        // (an array of structs whose references are Inside: element by element, each a struct's copy)
                        Elem(e, 2, 3, es, d); Elem(e, 0, 1, es, d); e.Get(4);
                        e.Call(MoveStructsFn(et)); e.Drop(); e.Return();
                        break;
                    case "assign" when _groups is { } g5 && g5.IsInsideElements(a) && Kinds.Of(et) == VK.Struct && Kinds.Counted(et):
                        // (arr, element address, the new bytes) -> 1: Array.SetValue's store of a struct, linked (CopyAssignFn); other arrays 0
                        e.Get(1); e.Get(2); e.Call(CopyAssignFn(et)); e.I32(1); e.Return();
                        break;
                    case "assign": e.I32(0); e.Return(); break;
                    case "clear" when _groups is { } g4 && g4.IsInsideElements(a) && Kinds.Of(et) == VK.Struct:
                        Elem(e, 0, 1, es, d); e.Get(2); e.Call(ClearStructsFn(et)); e.Return();
                        break;
                    case "copy" when _groups is { } g1 && g1.IsInsideElements(a):
                        // (an array whose elements can close a cycle: element by element, as stores, Lower/Groups.cs)
                        for (int k = 0; k < 5; k++) e.Get(k);
                        d.Push(e);
                        e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", "ArenaArrayCopy"))); e.Return();
                        break;
                    case "clear" when _groups is { } g2 && g2.IsInsideElements(a):
                        for (int k = 0; k < 3; k++) e.Get(k);
                        d.Push(e);
                        e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", "ArenaArrayClear"))); e.Return();
                        break;
                    case "copy" when LockedElements(et):
                        EmitLockedCopy(e, a, et, es, d);
                        e.Return();
                        break;
                    case "clear" when LockedElements(et) && Kinds.Of(et) == VK.Struct:
                        EmitLockedStructClear(e, a, et, es, d);
                        e.Return();
                        break;
                    case "copy":
                        // (src, si, dst, di, length, size): the source's elements counted, the destination's old ones
                        // released, then the bytes moved (overlapping ranges are fine)
                        if (Kinds.Counted(et) && !s_noSameArrayMove)
                        {
                            // (a move within one array, the ranges overlapping (List.RemoveAt, RemoveRange, Insert): each object that goes from a
                            // slot of the source range to a slot of the destination range keeps its count (it gains the copy and loses the
                            // overwritten slot's, the same object by position), so only the ends count: the slots the move overwrites
                            // that nothing is moved from lose theirs, and the slots it vacates that something is moved to are still
                            // there, one more. Retained before released, as for any copy, both before the bytes move)
                            int ab = e.AddLocal(VK.I32), ix = e.AddLocal(VK.I32);
                            e.Get(0); e.Get(2); e.Op(LOp.I32Eq); e.If();
                            {
                                // (onto itself: nothing changes)
                                e.Get(1); e.Get(3); e.Op(LOp.I32Eq); e.If(); e.Return(); e.End();
                                e.Get(1); e.Get(3); e.Op(LOp.I32Sub); e.Set(ab);
                                e.Get(ab); e.I32(0); e.Op(LOp.I32LtS); e.If(); e.I32(0); e.Get(ab); e.Op(LOp.I32Sub); e.Set(ab); e.End();
                                e.Get(ab); e.Get(4); e.Op(LOp.I32LtU); e.If();
                                {
                                    e.Get(3); e.Get(1); e.Op(LOp.I32LtS); e.If();
                                    {
                                        // (to the left: [d, d + k) overwritten, [d + n, s + n) vacated)
                                        e.Get(3); e.Get(4); e.Op(LOp.I32Add); e.Set(ix);
                                        Elem(e, 0, ix, es, d); e.Get(ab); e.Call(Rt.Range(et, true));
                                        Elem(e, 2, 3, es, d); e.Get(ab); e.Call(Rt.Range(et, false));
                                    }
                                    e.Else();
                                    {
                                        // (to the right: [s, s + k) vacated, [s + n, d + n) overwritten)
                                        e.Get(1); e.Get(4); e.Op(LOp.I32Add); e.Set(ix);
                                        Elem(e, 0, 1, es, d); e.Get(ab); e.Call(Rt.Range(et, true));
                                        Elem(e, 2, ix, es, d); e.Get(ab); e.Call(Rt.Range(et, false));
                                    }
                                    e.End();
                                    Elem(e, 2, 3, es, d); Elem(e, 0, 1, es, d); e.Get(4); e.I32(es); e.Op(LOp.I32Mul); e.Emit(LOp.MemoryCopy);
                                    e.Return();
                                }
                                e.End();
                            }
                            e.End();
                        }
                        if (Kinds.Counted(et))
                        {
                            Elem(e, 0, 1, es, d); e.Get(4); e.Call(Rt.Range(et, true));
                            Elem(e, 2, 3, es, d); e.Get(4); e.Call(Rt.Range(et, false));
                        }
                        Elem(e, 2, 3, es, d); Elem(e, 0, 1, es, d); e.Get(4); e.I32(es); e.Op(LOp.I32Mul); e.Emit(LOp.MemoryCopy);
                        e.Return();
                        break;
                    case "clear" when Kinds.Of(et) == VK.Ref && !s_noClearInOrder:
                        // (each slot null before its reference is released: Rt.ClearRange)
                        Elem(e, 0, 1, es, d); e.Get(2); e.Call(Rt.ClearRange(et));
                        e.Return();
                        break;
                    case "clear":
                        if (Kinds.Counted(et)) { Elem(e, 0, 1, es, d); e.Get(2); e.Call(Rt.Range(et, false)); }
                        Elem(e, 0, 1, es, d); e.I32(0); e.Get(2); e.I32(es); e.Op(LOp.I32Mul); e.Emit(LOp.MemoryFill);
                        e.Return();
                        break;
                }
                }));
            }
            EmitIdCases(e, tid, cases);
            if (kind is "copy" or "clear") e.Unreachable(); else e.I32(0);
        }
        if (_hasComponentSize != null)
        {
            var e = new LowBuilder(_hasComponentSize);
            var ids = arrays.Select(final).Append(1).ToList();
            int t = e.AddLocal(VK.I32);
            e.Get(0); e.Set(t);
            EmitIdTest(e, t, ids);
        }
    }

    /// <summary>In the threaded build, an array whose elements hold references another thread may read or store
    /// (ThreadEscape.MayShareElements; IL2NATIVE_NO_LOCKED_REFS=1: none): Array.Copy and Clear go through the places'
    /// locks, reference by reference, as an element's load and store do (rt.load_retain, rt.store_ref). A copy that
    /// counted the source's references after reading them plainly raced with a store into the source that let the old
    /// one go: the copy then counted, and kept, a freed object (List.AddRange of a shared array while another thread
    /// stores into it).</summary>
    bool LockedElements(TypeDesc et) => ThreadBuild && Environment.GetEnvironmentVariable("IL2NATIVE_NO_LOCKED_REFS") != "1" && Kinds.Counted(et) && Rt.SharedElements(et);

    /// <summary>rt.array_copy's locked form (src, si, dst, di, length, size): element by element, backwards when the
    /// ranges overlap with the destination after the source in one array; each reference read and counted under its
    /// place's lock, exchanged into the destination under its own, the old one released; the bytes between copied.</summary>
    void EmitLockedCopy(LowBuilder e, ArrayType a, TypeDesc et, int es, DataAt d)
    {
        int k = e.AddLocal(VK.I32), idx = e.AddLocal(VK.I32), back = e.AddLocal(VK.I32), sa = e.AddLocal(VK.I32), da = e.AddLocal(VK.I32);
        var leaves = Kinds.Of(et) == VK.Ref ? [0] : ReferenceLeaves(et).Select(l => l.Off).OrderBy(o => o).ToList();
        e.Get(0); e.Get(2); e.Op(LOp.I32Eq); e.Get(1); e.Get(3); e.Op(LOp.I32LtS); e.Op(LOp.I32And); e.Set(back);
        var brk = e.Block(); var loop = e.Loop();
        e.Get(k); e.Get(4); e.Op(LOp.I32GeU); e.BrIf(brk);
        e.Get(back); e.If(); e.Get(4); e.I32(1); e.Op(LOp.I32Sub); e.Get(k); e.Op(LOp.I32Sub); e.Set(idx); e.Else(); e.Get(k); e.Set(idx); e.End();
        e.Get(1); e.Get(idx); e.Op(LOp.I32Add); e.Set(sa); Elem(e, 0, sa, es, d); e.Set(sa);
        e.Get(3); e.Get(idx); e.Op(LOp.I32Add); e.Set(da); Elem(e, 2, da, es, d); e.Set(da);
        int at = 0;
        void Gap(int to)
        {
            if (to <= at) return;
            e.Get(da); if (at != 0) { e.I32(at); e.Op(LOp.I32Add); }
            e.Get(sa); if (at != 0) { e.I32(at); e.Op(LOp.I32Add); }
            e.I32(to - at); e.Emit(LOp.MemoryCopy);
        }
        foreach (int off in leaves)
        {
            Gap(off);
            e.Get(da); if (off != 0) { e.I32(off); e.Op(LOp.I32Add); }
            e.Get(sa); if (off != 0) { e.I32(off); e.Op(LOp.I32Add); }
            e.Call(LoadRetainFn);
            e.Call(StoreRefFn); e.Call(Rt.Release);
            at = off + 4;
        }
        Gap(es);
        e.Get(k); e.I32(1); e.Op(LOp.I32Add); e.Set(k); e.Br(loop);
        e.End(); e.End();
    }

    /// <summary>rt.array_clear's locked form for structs with references (a, index, length): each reference exchanged for
    /// null under its place's lock and released, the bytes between zeroed (a fill over a reference would undo another
    /// thread's store meanwhile).</summary>
    void EmitLockedStructClear(LowBuilder e, ArrayType a, TypeDesc et, int es, DataAt d)
    {
        int k = e.AddLocal(VK.I32), ea = e.AddLocal(VK.I32);
        var leaves = ReferenceLeaves(et).Select(l => l.Off).OrderBy(o => o).ToList();
        var brk = e.Block(); var loop = e.Loop();
        e.Get(k); e.Get(2); e.Op(LOp.I32GeU); e.BrIf(brk);
        e.Get(1); e.Get(k); e.Op(LOp.I32Add); e.Set(ea); Elem(e, 0, ea, es, d); e.Set(ea);
        int at = 0;
        void Gap(int to)
        {
            if (to <= at) return;
            e.Get(ea); if (at != 0) { e.I32(at); e.Op(LOp.I32Add); }
            e.I32(0); e.I32(to - at); e.Emit(LOp.MemoryFill);
        }
        foreach (int off in leaves)
        {
            Gap(off);
            e.Get(ea); if (off != 0) { e.I32(off); e.Op(LOp.I32Add); }
            e.I32(0); e.Call(StoreRefFn); e.Call(Rt.Release);
            at = off + 4;
        }
        Gap(es);
        e.Get(k); e.I32(1); e.Op(LOp.I32Add); e.Set(k); e.Br(loop);
        e.End(); e.End();
    }

    /// <summary>The address of element (local i) of the array in local a.</summary>
    static void Elem(LowBuilder e, int a, int i, int es, DataAt data) { e.Get(a); data.Push(e); e.Op(LOp.I32Add); e.Get(i); e.I32(es); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); }
    static void Elem(LowBuilder e, int a, int i, int es, int data = 16) { e.Get(a); e.I32(data); e.Op(LOp.I32Add); e.Get(i); e.I32(es); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); }

    // ------------------------------------------------------------------ delegates

    readonly Dictionary<MethodDesc, LowFunction> _invokes = new(), _thunks = new();

    internal static FieldDesc DelegateFieldOf(TypeDesc d, string name) => DelegateField(d, name);

    static FieldDesc DelegateField(TypeDesc d, string name)
    {
        for (var t = d; t != null; t = t.BaseType)
            foreach (var f in t.GetFields()) if (!f.IsStatic && f.GetName() == name) return f;
        throw new InvalidOperationException($"the delegate type {d} has no field {name}");
    }

    /// <summary>A delegate type's Invoke: each function of its invocation list in order (the last one's result), or its
    /// one function, called with the target first.</summary>
    internal LowFunction DelegateInvoke(MethodDesc invoke)
    {
        if (_invokes.TryGetValue(invoke, out var f)) return f;
        var sig = Sig(invoke);
        f = Module.AddFunction("delegate invoke " + invoke, sig);
        _invokes[invoke] = f;
        var d = invoke.OwningType;
        int target = IlContext.FieldOffset(DelegateField(d, "_target")), fn = IlContext.FieldOffset(DelegateField(d, "_fn")), list = IlContext.FieldOffset(DelegateField(d, "_list"));
        var e = new LowBuilder(f);
        int l = e.AddLocal(VK.I32), i = e.AddLocal(VK.I32), n = e.AddLocal(VK.I32);
        e.Get(0); e.Call(Rt.NonNull); e.Load(LOp.I32Load, list); e.Set(l);
        e.Get(l);
        e.If();
        {
            // the list: all but the last for their effects, the last for the result
            e.Get(l); e.Load(LOp.I32Load, 12); e.I32(1); e.Op(LOp.I32Sub); e.Set(n);
            var brk = e.Block(); var loop = e.Loop();
            e.Get(i); e.Get(n); e.Op(LOp.I32GeU); e.BrIf(brk);
            e.Get(l); e.Get(i); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Load(LOp.I32Load, 16);
            for (int p = 1; p < sig.Params.Length; p++) e.Get(p);
            e.Call(f);
            foreach (var _ in sig.Results) e.Drop();
            e.Get(i); e.I32(1); e.Op(LOp.I32Add); e.Set(i); e.Br(loop);
            e.End(); e.End();
            e.Get(l); e.Get(n); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Load(LOp.I32Load, 16);
            for (int p = 1; p < sig.Params.Length; p++) e.Get(p);
            e.Call(f);
            e.Return();
        }
        e.End();
        e.Get(0); e.Load(LOp.I32Load, target);
        for (int p = 1; p < sig.Params.Length; p++) e.Get(p);
        e.Get(0); e.Load(LOp.I32Load, fn);
        e.CallIndirect(sig);
        return f;
    }

    /// <summary>The function a delegate of this method holds (called with the target first, as Invoke calls it): the
    /// method itself for an instance method of a class; a thunk that drops the target for a static method, or that
    /// passes a boxed struct's data.</summary>
    internal LowFunction DelegateTargetFn(MethodDesc m, bool virtualCall, TypeDesc? delegateType = null)
    {
        var fn = DelegateTargetFn0(m, virtualCall, delegateType);
        // (Delegate.Method: the method a delegate's function calls, kept for the program that asks: DelegateMethods.cs)
        if (LowModule.Wave != null) { if (!_delegateFnMethods.ContainsKey(fn)) LowModule.SerialOnly("a delegate's method"); }
        else _delegateFnMethods.TryAdd(fn, m);
        return fn;
    }

    LowFunction DelegateTargetFn0(MethodDesc m, bool virtualCall, TypeDesc? delegateType)
    {
        // (an instance generic method over type arguments, shared code: a thunk unpacks the closure that is the delegate's target (DynTypes.DynClosure))
        if (!m.Signature.IsStatic && !m.OwningType.IsValueType && m.HasInstantiation && !m.IsGenericMethodDefinition && m.IsCanonicalMethod(CanonicalFormKind.Any) && !virtualCall)
        {
            if (_thunks.TryGetValue(m, out var gf)) return gf;
            var gin = Sig(m);
            gf = Module.AddFunction("delegate thunk " + m, new LowSig(gin.Params, gin.Results));
            _thunks[m] = gf;
            var ge = new LowBuilder(gf);
            ge.Get(0); ge.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "ClosureContext"))); ge.GSet(CanonCtxGlobal());
            ge.Get(0); ge.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "ClosureTarget")));
            for (int p = 1; p < gin.Params.Length; p++) ge.Get(p);
            ge.Call(FunctionFor(m));
            return gf;
        }
        // (an open instance delegate, which IL makes with newobj over a null target: the receiver is Invoke's first
        // argument; a thunk drops the target and calls the method on the receiver, null-checked as a direct call is)
        if (!virtualCall && IsOpenInstanceDelegate(m, delegateType))
        {
            if (_openThunks.TryGetValue(m, out var of)) return of;
            var oin = Sig(m);
            of = Module.AddFunction("open delegate thunk " + m, new LowSig([VK.I32, .. oin.Params], oin.Results));
            _openThunks[m] = of;
            var oe = new LowBuilder(of);
            oe.Get(1); oe.Call(Rt.NonNull);
            for (int p = 2; p <= oin.Params.Length; p++) oe.Get(p);
            oe.Call(FunctionFor(m));
            return of;
        }
        if (!m.Signature.IsStatic && !m.OwningType.IsValueType) { if (virtualCall && m.IsVirtual && !m.IsFinal) { var ds = DispatchFor(m); _delegateVirtual.Add(ds); return ds; } return FunctionFor(m); }
        // (a static method closed over its first argument, an extension method's delegate: the target is that argument)
        if (m.Signature.IsStatic && delegateType != null && delegateType.GetMethods().FirstOrDefault(x => x.GetName() == "Invoke") is { } inv
            && m.Signature.Length == inv.Signature.Length + 1)
            return FunctionFor(m);
        if (_thunks.TryGetValue(m, out var f)) return f;
        var inner = Sig(m);
        var ps = new List<VK>();
        if (m.Signature.IsStatic) ps.Add(VK.I32);
        ps.AddRange(inner.Params);
        f = Module.AddFunction("delegate thunk " + m, new LowSig(ps.ToArray(), inner.Results));
        _thunks[m] = f;
        var e = new LowBuilder(f);
        // (the first call through the delegate runs the declaring type's static constructor, as the call of the method itself does)
        CctorCheckForCall(e, m);
        for (int p = m.Signature.IsStatic ? 1 : 0; p < ps.Count; p++)
        {
            e.Get(p);
            if (p == 0 && !m.Signature.IsStatic) { e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); }
        }
        // (a static method of a template: the delegate's target is the Type of the instance it was made for)
        if (m.Signature.IsStatic && (IlContext.IsCanonTemplate(m.OwningType) || m.HasInstantiation && !m.IsGenericMethodDefinition && m.IsCanonicalMethod(CanonicalFormKind.Any))) { e.Get(0); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "ContextOf"))); e.GSet(CanonCtxGlobal()); }
        e.Call(FunctionFor(m));
        return f;
    }

    readonly Dictionary<MethodDesc, LowFunction> _openThunks = new();

    /// <summary>A delegate over an instance method whose Invoke takes the receiver as its first parameter (an open
    /// instance delegate: Delegate.CreateDelegate's, or IL's newobj with a null target).</summary>
    internal static bool IsOpenInstanceDelegate(MethodDesc m, TypeDesc? delegateType) =>
        !m.Signature.IsStatic && delegateType != null && delegateType.GetMethods().FirstOrDefault(x => x.GetName() == "Invoke") is { } inv
        && inv.Signature.Length == m.Signature.Length + 1;

    LowFunction? _delegateNullThis;
    /// <summary>Throws what the CLR's delegate constructor throws for an instance method with a null target.</summary>
    internal LowFunction DelegateNullThis()
    {
        if (_delegateNullThis != null) return _delegateNullThis;
        var f = _delegateNullThis = Module.AddFunction("rt.delegate_null_this", new LowSig([], []));
        var at = (DefType)_ctx.SystemModule.GetType("System"u8, "ArgumentException"u8);
        var ctor = at.GetMethods().First(x => x.IsConstructor && x.Signature.Length == 1 && x.Signature[0].IsString);
        Constructed(at);
        var e = new LowBuilder(f);
        int o = e.AddLocal(VK.I32);
        e.I32(IlContext.InstanceSize(at)); e.Tid(TypeId(at)); e.Call(Rt.AllocObject); e.Set(o);
        e.Get(o); e.I32Addr(StringLiteral("Delegate to an instance method cannot have null 'this'.")); e.Call(FunctionFor(ctor));
        e.Get(o); e.Throw(ExceptionTag);
        return f;
    }

    readonly Dictionary<string, LowFunction> _throwNew = new();
    /// <summary>Throws a new System.{name}() (its parameterless constructor: .NET's default message).</summary>
    internal LowFunction ThrowNew(string name)
    {
        if (_throwNew.TryGetValue(name, out var f)) return f;
        f = _throwNew[name] = Module.AddFunction("rt.throw_new " + name, new LowSig([], []));
        var at = (DefType)_ctx.SystemModule.GetType("System"u8, System.Text.Encoding.UTF8.GetBytes(name));
        var ctor = at.GetMethods().First(x => x.IsConstructor && x.Signature.Length == 0);
        Constructed(at);
        var e = new LowBuilder(f);
        int o = e.AddLocal(VK.I32);
        e.I32(IlContext.InstanceSize(at)); e.Tid(TypeId(at)); e.Call(Rt.AllocObject); e.Set(o);
        e.Get(o); e.Call(FunctionFor(ctor));
        e.Get(o); e.Throw(ExceptionTag);
        return f;
    }

    internal static bool IsDelegateInvoke(MethodDesc m) => m.OwningType.IsDelegate && m.GetName() == "Invoke" && !m.Signature.IsStatic;
}
