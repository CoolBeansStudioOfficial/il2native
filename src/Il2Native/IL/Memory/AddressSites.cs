// Address sites (shift 2, coord shift-2-hubs 02:54): a store through a ref parameter or a struct method's `this` is placed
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
//
// IL2NATIVE_NO_ADDRESS_SITES=1: no parameter is placed (the stores through parameters are nothing-places, as before).
// IL2NATIVE_ADDRESS_SITES_BREAK=1: every placed parameter's origin taken as a frame (the negative tests leak).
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

/// <summary>A placed parameter: its callers' heap addresses (each with the method it is in), or why it is not placed.</summary>
public sealed record AddressSite(bool Placed, string Why, IReadOnlyList<(MethodDesc Caller, Node Addr)> Heap)
{
    public static readonly AddressSite None = new(false, "off", []);
}

public sealed partial class ProgramSolution
{
    public static readonly bool NoAddressSites = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ADDRESS_SITES") == "1";
    public static readonly bool AddressSitesBreak = Environment.GetEnvironmentVariable("IL2NATIVE_ADDRESS_SITES_BREAK") == "1";
    const int AddressSitesDepth = 3;

    /// <summary>The address's kind, the switch Groups.OriginOf reads too. Heap's node is the access that names the slot;
    /// an Unsafe.Add over an element's address stays that array's element (the base node is the element access).</summary>
    public static (AddrKind Kind, Node? At) ClassifyAddress(Node a, int depth = 0) => ClassifyAddress(a, out _, depth);

    /// <summary>As above; <paramref name="moved"/>: the address was moved along the elements (Unsafe.Add), so it names
    /// the array's elements but not one access's slot.</summary>
    public static (AddrKind Kind, Node? At) ClassifyAddress(Node a, out bool moved, int depth = 0)
    {
        moved = false;
        if (depth > 8) return (AddrKind.Unknown, null);
        switch (a.Op)
        {
            case Opc.LocA: return (AddrKind.Frame, null);
            case Opc.LdSFldA: return (AddrKind.Frame, null); // (a static: a root, not an object's slot)
            case Opc.LdFldA when a.X is FieldDesc f && !f.IsStatic && a.A.Length > 0:
                if (a.A[0].Kind == VK.Ref) return (AddrKind.Heap, a);
                // (a field of a struct the address points at: the same slot as the struct's)
                return ClassifyAddress(a.A[0], out moved, depth + 1);
            case Opc.LdElemA when a.A.Length > 0: return (AddrKind.Heap, a);
            case Opc.Unbox when a.A.Length > 0 && a.X is TypeDesc: return (AddrKind.Heap, a);
            case Opc.Arg when IsAddress(a): return (AddrKind.Param, a);
            case Opc.Call when a.X is MethodDesc cm:
                if (IsArrayDataRef(cm) && a.A.Length == 1) return (AddrKind.Heap, a);
                if (cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && ut.GetNamespace() == "System.Runtime.CompilerServices" && a.A.Length > 0 && IsAddress(a.A[0]))
                {
                    if (cm.GetName() is "As" or "AsRef" && a.A.Length == 1) return ClassifyAddress(a.A[0], out moved, depth + 1);
                    // (moved along an array's elements: the same array's)
                    if (cm.GetName() is "Add" or "Subtract" or "AddByteOffset" or "SubtractByteOffset" && ClassifyAddress(a.A[0], out _, depth + 1) is { Kind: AddrKind.Heap, At: { } at } && IsElementAccess(at))
                    { moved = true; return (AddrKind.Heap, at); }
                }
                return (AddrKind.Unknown, null);
            case Opc.CastClass or Opc.IsInst when a.A.Length > 0: return ClassifyAddress(a.A[0], out moved, depth + 1);
            default: return (AddrKind.Unknown, null);
        }
    }

    static bool IsAddress(Node n) => n.Kind == VK.Ptr && n.Type is ByRefType;
    static bool IsElementAccess(Node at) => at.Op == Opc.LdElemA || at.Op == Opc.Call && at.X is MethodDesc m && IsArrayDataRef(m);
    static bool IsArrayDataRef(MethodDesc cm) =>
        cm.HasInstantiation && cm.Instantiation.Length == 1 && cm.GetName() == "GetArrayDataReference" && cm.Signature.Length == 1 && cm.Signature[0] is ArrayType
        && cm.OwningType is MetadataType { } t && t.GetName() == "MemoryMarshal" && t.GetNamespace() == "System.Runtime.InteropServices";

    /// <summary>The library's reference-slot writers (Interlocked.Exchange/CompareExchange, Volatile.Write): Groups and the
    /// type sets place each of their calls at the caller, on the caller's address, so the store in their own body is that
    /// same store counted again (R1).</summary>
    public static bool IsRefSlotWriter(MethodDesc m) => m.OwningType is MetadataType t && t.GetNamespace() == "System.Threading"
        && (t.GetName() == "Interlocked" && m.GetName() is "Exchange" or "CompareExchange" || t.GetName() == "Volatile" && m.GetName() == "Write")
        && m.Signature.Length > 1 && m.Signature[0] is ByRefType;

    Dictionary<MethodDesc, List<Node>>? _addrCallers;
    readonly ConcurrentDictionary<(MethodDesc, int), AddressSite> _addrSites = new();
    readonly ConcurrentDictionary<(MethodDesc, int), string?> _addrUses = new();

    /// <summary>Builds the index of the references to each method in the held bodies (the solve calls it before the type
    /// sets, once the held bodies are known; the answers after it are pure functions of the IR, memoized).</summary>
    internal void PrepareAddressSites()
    {
        _addrSites.Clear();
        _addrUses.Clear();
        _addrCallerOf = new Dictionary<Node, MethodDesc>();
        var r = new Dictionary<MethodDesc, List<Node>>();
        foreach (var m in Methods.Items)
        {
            if (HeldBody(m) is not { } body) continue;
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op is Opc.Call or Opc.NewObj or Opc.LdFtn or Opc.LdVirtFtn && n.X is MethodDesc c)
                    {
                        if (!r.TryGetValue(c, out var l)) r[c] = l = [];
                        l.Add(n);
                        _addrCallerOf[n] = m;
                    }
        }
        _addrCallers = r;
    }

    Dictionary<Node, MethodDesc>? _addrCallerOf;

    /// <summary>The parameter's address site (see the file's header). Not placed until PrepareAddressSites ran, and under
    /// IL2NATIVE_NO_ADDRESS_SITES=1.</summary>
    public AddressSite AddressSiteOf(MethodDesc m, int index)
    {
        if (NoAddressSites || _addrCallers == null) return AddressSite.None;
        return _addrSites.TryGetValue((m, index), out var s) ? s : _addrSites.GetOrAdd((m, index), k => Site(k.Item1, k.Item2, 0, []));
    }

    AddressSite Site(MethodDesc m, int index, int up, HashSet<(MethodDesc, int)> seen)
    {
        if (up > AddressSitesDepth) return new(false, "callers deeper than 3", []);
        // (a recursion adds nothing the outer walk does not add)
        if (!seen.Add((m, index))) return new(true, "recursion", []);
        if (m.IsVirtual) return new(false, "virtual", []);
        if (!ParamStoresAtCalls(m)) return new(false, "external", []);
        if (HeldBody(m) == null) return new(false, "no body", []);
        if (Uses(m, index, 0) is { } esc) return new(false, "escapes: " + esc, []);
        var calls = _addrCallers!.GetValueOrDefault(m);
        if (calls == null || calls.Count == 0) return new(false, "no callers", []);
        var heap = new List<(MethodDesc, Node)>();
        foreach (var call in calls)
        {
            var caller = _addrCallerOf![call];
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
        if (AddressSitesBreak) heap.Clear();
        return new(true, heap.Count == 0 ? "frame" : "heap", heap);
    }

    bool SiteArg(Node call, int i, MethodDesc caller, int up, HashSet<(MethodDesc, int)> seen, List<(MethodDesc, Node)> heap, out string why)
    {
        why = "";
        if (i >= call.A.Length) { why = "arity"; return false; }
        var (kind, at) = ClassifyAddress(call.A[i]);
        switch (kind)
        {
            case AddrKind.Frame: return true;
            case AddrKind.Heap: heap.Add((caller, at!)); return true;
            case AddrKind.Param:
                var s = Site(caller, (int)at!.I, up + 1, seen);
                if (!s.Placed) { why = "caller's parameter: " + s.Why; return false; }
                heap.AddRange(s.Heap);
                return true;
            default:
                why = "caller's address: " + call.A[i].Op + (call.A[i].Op == Opc.Call && call.A[i].X is MethodDesc am ? " " + am.GetName() : "");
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
        if (HeldBody(m) is not { } body) return "passed to a method without a body";
        var users = new Dictionary<Node, List<(Node, int)>>();
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) for (int j = 0; j < n.A.Length; j++) { if (!users.TryGetValue(n.A[j], out var l)) users[n.A[j]] = l = []; l.Add((n, j)); }
            foreach (var n in b.Code) for (int j = 0; j < n.A.Length; j++) { if (!users.TryGetValue(n.A[j], out var l)) users[n.A[j]] = l = []; l.Add((n, j)); }
        }
        string? Walk(Node x, int depth)
        {
            if (depth > 8) return "deep";
            foreach (var (u, j) in users.GetValueOrDefault(x) ?? [])
            {
                switch (u.Op)
                {
                    case Opc.LdInd or Opc.LdObj or Opc.InitObj or Opc.StInd when j == 0: continue;
                    case Opc.LdFld or Opc.StFld when j == 0: continue;
                    case Opc.Cmp: continue;
                    case Opc.LdFldA when j == 0: if (Walk(u, depth + 1) is { } w) return w; continue;
                    case Opc.Call when u.X is MethodDesc um && um.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && um.GetName() is "As" or "AsRef" && u.A.Length == 1:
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
}
