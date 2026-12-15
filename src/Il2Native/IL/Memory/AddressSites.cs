// Address sites: a store through a ref parameter or a struct method's `this` is placed
// at the method's calls, where the address comes from.
//
// A parameter p of m (struct `this` included) is placed when
//  (a) its callers are known: m is not virtual, nothing outside the IR calls it (TypeSets.ParamStoresAtCalls), it has a
//      held body, and every reference to it in a held body is a direct call, or a newobj of a value type (whose `this` is
//      the newobj's own temporary: a frame);
//  (b) p is used only to read, write and pass on: the uses of every Arg(p), through ldflda chains and Unsafe.As/AsRef,
//      are loads, stores, clears and field accesses on the address, comparisons, and passes as a direct call's argument
//      whose parameter is used the same way (down to 3 calls);
//  (c) every call's argument has an origin (ClassifyAddress): a frame variable, a heap slot (a field, an element, a box),
//      or the caller's own placed parameter (up to 3 callers).
// The site's origins are then the union of its callers' heap addresses; a frame contributes nothing. Why a frame needs no
// hub: a struct reaches the heap from a frame variable only by a later copy of the struct (a StFld or StElem of the struct
// value, an StObj, a boxing), and each of those is a store site of its own (Groups' LeafTargets and StructNode).
//
// The predicate reads only the IR (the calls, the parameter's uses, the address's opcodes), so Groups (OriginOf) and the type
// sets give one answer. Calls are keyed by the method they name, as TypeSets' AddrParam variables are, so a shared canonical
// body's callers are the calls that name it, on both sides alike.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>Where an address points, from the IR alone: a heap slot (At: the ldflda/ldelema/unbox/array data reference
/// that names it), a frame variable or a static (no object's slot), a parameter of the method (At: the Arg), or
/// nothing the analysis places.</summary>
public enum AddrKind : byte { Heap, Frame, Param, Unknown }

/// <summary>A placed parameter: its callers' heap addresses (each with the method it is in: a node of its flat body), or why it is not placed.</summary>
public sealed record AddressSite(bool Placed, string Why, IReadOnlyList<(MethodDesc Caller, FNode Addr)> Heap)
{
    public static readonly AddressSite None = new(false, "off", []);
}

public sealed partial class ProgramSolution
{
    const int AddressSitesDepth = 3;

    /// <summary>The address's kind, the switch Groups.OriginOf reads too (either form: the solve's flat bodies, the groups' Node ones).
    /// Heap's node is the access that names the slot; an Unsafe.Add over an element's address stays that array's element (the base node
    /// is the element access). At is none (null, the default handle) for a frame, a static and an unknown address.</summary>
    public static (AddrKind Kind, T At) ClassifyAddress<T>(T a, int depth = 0) where T : IIrNode<T> => ClassifyAddress(a, out _, depth);

    /// <summary>As above; <paramref name="moved"/>: the address was moved along the elements (Unsafe.Add), so it names
    /// the array's elements but not one access's slot.</summary>
    public static (AddrKind Kind, T At) ClassifyAddress<T>(T a, out bool moved, int depth = 0) where T : IIrNode<T>
    {
        moved = false;
        if (depth > 8) return (AddrKind.Unknown, default!);
        switch (a.Op)
        {
            case Opc.LocA: return (AddrKind.Frame, default!);
            case Opc.LdSFldA: return (AddrKind.Frame, default!); // (a static: a root, not an object's slot)
            case Opc.LdFldA when a.X is FieldDesc f && !f.IsStatic && a.ArgCount > 0:
                if (a.Arg(0).Kind == VK.Ref) return (AddrKind.Heap, a);
                // (a field of a struct the address points at: the same slot as the struct's)
                return ClassifyAddress(a.Arg(0), out moved, depth + 1);
            case Opc.LdElemA when a.ArgCount > 0: return (AddrKind.Heap, a);
            case Opc.Unbox when a.ArgCount > 0 && a.X is TypeDesc: return (AddrKind.Heap, a);
            case Opc.Arg when IsAddress(a): return (AddrKind.Param, a);
            case Opc.Call when a.X is MethodDesc cm:
                if (IsArrayDataRef(cm) && a.ArgCount == 1) return (AddrKind.Heap, a);
                if (cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && ut.GetNamespace() == "System.Runtime.CompilerServices" && a.ArgCount > 0 && IsAddress(a.Arg(0)))
                {
                    if (cm.GetName() is "As" or "AsRef" && a.ArgCount == 1) return ClassifyAddress(a.Arg(0), out moved, depth + 1);
                    // (moved along an array's elements: the same array's)
                    if (cm.GetName() is "Add" or "Subtract" or "AddByteOffset" or "SubtractByteOffset" && ClassifyAddress(a.Arg(0), out _, depth + 1) is { Kind: AddrKind.Heap } h && IsElementAccess(h.At))
                    { moved = true; return (AddrKind.Heap, h.At); }
                }
                return (AddrKind.Unknown, default!);
            case Opc.CastClass or Opc.IsInst when a.ArgCount > 0: return ClassifyAddress(a.Arg(0), out moved, depth + 1);
            default: return (AddrKind.Unknown, default!);
        }
    }

    static bool IsAddress<T>(T n) where T : IIrNode<T> => n.Kind == VK.Ptr && n.Type is ByRefType;
    static bool IsElementAccess<T>(T at) where T : IIrNode<T> => at.Op == Opc.LdElemA || at.Op == Opc.Call && at.X is MethodDesc m && IsArrayDataRef(m);
    static bool IsArrayDataRef(MethodDesc cm) =>
        cm.HasInstantiation && cm.Instantiation.Length == 1 && cm.GetName() == "GetArrayDataReference" && cm.Signature.Length == 1 && cm.Signature[0] is ArrayType
        && cm.OwningType is MetadataType { } t && t.GetName() == "MemoryMarshal" && t.GetNamespace() == "System.Runtime.InteropServices";

    /// <summary>The library's reference-slot writers (Interlocked.Exchange/CompareExchange, Volatile.Write): Groups and the
    /// type sets place each of their calls at the caller, on the caller's address, so the store in their own body is that
    /// same store counted again (R1).</summary>
    public static bool IsRefSlotWriter(MethodDesc m) => m.OwningType is MetadataType t && t.GetNamespace() == "System.Threading"
        && (t.GetName() == "Interlocked" && m.GetName() is "Exchange" or "CompareExchange" || t.GetName() == "Volatile" && m.GetName() == "Write")
        && m.Signature.Length > 1 && m.Signature[0] is ByRefType;

    /// <summary>The references to each method in the flat bodies (each with the method it is in), in the methods' and the bodies' order.</summary>
    Dictionary<MethodDesc, List<(MethodDesc Caller, FNode Call)>>? _addrCallers;
    readonly ConcurrentDictionary<(MethodDesc, int), AddressSite> _addrSites = new();
    readonly ConcurrentDictionary<(MethodDesc, int), string?> _addrUses = new();

    /// <summary>Builds the index of the references to each method in the flat bodies (the solve calls it before the type
    /// sets, once the bodies are known; the answers after it are pure functions of the IR, memoized).</summary>
    internal void PrepareAddressSites()
    {
        _addrSites.Clear();
        _addrUses.Clear();
        var r = new Dictionary<MethodDesc, List<(MethodDesc, FNode)>>();
        foreach (var m in Methods.Items)
        {
            if (FlatBody(m) is not { } body) continue;
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op is Opc.Call or Opc.NewObj or Opc.LdFtn or Opc.LdVirtFtn && n.X is MethodDesc c)
                    {
                        if (!r.TryGetValue(c, out var l)) r[c] = l = [];
                        l.Add((m, n));
                    }
        }
        _addrCallers = r;
    }

    /// <summary>The parameter's address site (see the file's header). Not placed until PrepareAddressSites ran.</summary>
    public AddressSite AddressSiteOf(MethodDesc m, int index)
    {
        if (_addrCallers == null) return AddressSite.None;
        if (_addrSites.TryGetValue((m, index), out var s)) return s;
        // (a site is made on the compile thread, in the order the solve asks: its callers' depth decides Uses' memo)
        if (InRoundEval) throw new SerialOnly();
        return _addrSites.GetOrAdd((m, index), k => Site(k.Item1, k.Item2, 0, []));
    }

    AddressSite Site(MethodDesc m, int index, int up, HashSet<(MethodDesc, int)> seen)
    {
        if (up > AddressSitesDepth) return new(false, "callers deeper than 3", []);
        // (a recursion adds nothing the outer walk does not add)
        if (!seen.Add((m, index))) return new(true, "recursion", []);
        if (m.IsVirtual) return new(false, "virtual", []);
        if (!ParamStoresAtCalls(m)) return new(false, "external", []);
        if (FlatBody(m) == null) return new(false, "no body", []);
        if (Uses(m, index, 0) is { } esc) return new(false, "escapes: " + esc, []);
        var calls = _addrCallers!.GetValueOrDefault(m);
        if (calls == null || calls.Count == 0) return new(false, "no callers", []);
        var heap = new List<(MethodDesc, FNode)>();
        foreach (var (caller, call) in calls)
        {
            if (call.Op == Opc.NewObj)
            {
                // (a value type's newobj: `this` is the newobj's temporary, a frame; another parameter is an argument)
                if (!m.OwningType.IsValueType) return new(false, "newobj of a class", []);
                if (index == 0) continue;
                if (!SiteArg(call, index - 1, caller, up, seen, heap, out var why0)) return new(false, why0, []);
                continue;
            }
            if (call.Op != Opc.Call || call.Sub != (byte)CallKind.Direct) return new(false, call.Op == Opc.Call ? "dispatched" : "address taken (" + call.Op + ")", []);
            if (!SiteArg(call, index, caller, up, seen, heap, out var why)) return new(false, why, []);
        }
        return new(true, heap.Count == 0 ? "frame" : "heap", heap);
    }

    bool SiteArg(FNode call, int i, MethodDesc caller, int up, HashSet<(MethodDesc, int)> seen, List<(MethodDesc, FNode)> heap, out string why)
    {
        why = "";
        if (i >= call.ArgCount) { why = "arity"; return false; }
        var (kind, at) = ClassifyAddress(call.Arg(i));
        switch (kind)
        {
            case AddrKind.Frame: return true;
            case AddrKind.Heap: heap.Add((caller, at)); return true;
            case AddrKind.Param:
                var s = Site(caller, (int)at.I, up + 1, seen);
                if (!s.Placed) { why = "caller's parameter: " + s.Why; return false; }
                heap.AddRange(s.Heap);
                return true;
            default:
                var a = call.Arg(i);
                why = "caller's address: " + a.Op + (a.Op == Opc.Call && a.X is MethodDesc am ? " " + am.GetName() : "");
                return false;
        }
    }

    /// <summary>Null when the parameter is used only to read, write and pass on (b); else the first other use.</summary>
    string? Uses(MethodDesc m, int index, int down)
    {
        if (_addrUses.TryGetValue((m, index), out var r)) return r;
        return _addrUses.GetOrAdd((m, index), _ => ComputeUses(m, index, down));
    }

    string? ComputeUses(MethodDesc m, int index, int down)
    {
        if (down > AddressSitesDepth) return "passed deeper than 3";
        if (FlatBody(m) is not { } body) return "passed to a method without a body";
        // (each node's users with the operand slot, in the body's order: the users' list FUses gives, a user once per slot)
        var uses = body.Uses;
        string? Walk(FNode x, int depth)
        {
            if (depth > 8) return "deep";
            var us = uses.Of(x);
            for (int ui = 0; ui < us.Length; ui++)
            {
                var u = uses.User(us[ui]);
                // (the slot: a user listed again for its next slot that holds x)
                int j = -1;
                for (int k = 0, seenSlots = 0, before = ui > 0 && us[ui - 1] == us[ui] ? SameRun(us, ui) : 0; k < u.ArgCount; k++)
                    if (u.Arg(k) == x && seenSlots++ == before) { j = k; break; }
                switch (u.Op)
                {
                    case Opc.LdInd or Opc.LdObj or Opc.InitObj or Opc.StInd when j == 0: continue;
                    case Opc.LdFld or Opc.StFld when j == 0: continue;
                    case Opc.Cmp: continue;
                    case Opc.LdFldA when j == 0: if (Walk(u, depth + 1) is { } w) return w; continue;
                    case Opc.Call when u.X is MethodDesc um && um.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && um.GetName() is "As" or "AsRef" && u.ArgCount == 1:
                        if (Walk(u, depth + 1) is { } w2) return w2;
                        continue;
                    case Opc.Call when u.Sub == (byte)CallKind.Direct && u.X is MethodDesc callee:
                        // (passed on: the callee's parameter is used the same way; its stores are its own site's)
                        if (callee.IsVirtual) return "passed to a virtual method";
                        if (Uses(callee, j, down + 1) is { } cw) return "passed on: " + cw;
                        continue;
                }
                return u.Op + (u.Op == Opc.Call && u.X is MethodDesc xm ? " " + xm.GetName() : "");
            }
            return null;
        }
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Arg && n.I == index && Walk(n, 0) is { } why) return why;
        return null;
    }

    /// <summary>How many entries before <paramref name="i"/> in a users' list name the same user (its earlier slots).</summary>
    static int SameRun(ReadOnlySpan<int> us, int i)
    {
        int k = 0;
        while (i - k - 1 >= 0 && us[i - k - 1] == us[i]) k++;
        return k;
    }
}
