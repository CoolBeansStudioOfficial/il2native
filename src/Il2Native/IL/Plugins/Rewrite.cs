#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Plugins;

/// <summary>Where a hook goes: an operation of a method named so that every import of the method finds it again (the
/// compile imports a method more than once: each round, the inliner), by its IL offset, its kind, and its place among
/// the operations of that kind at that offset; an argument by its number.</summary>
readonly record struct SiteKey(Opc Op, int ILOffset, int Ordinal)
{
    /// <summary>The key of an operation of a body in the Node form (the plugins' view of a method).</summary>
    public static SiteKey Of(Body body, Node n) => n.Op == Opc.Arg ? new SiteKey(Opc.Arg, -1, (int)n.I)
        : Of(body.Nodes(), n) ?? throw new ArgumentException($"{n} is not an operation of {body.Method}");

    /// <summary>The operation the key names in a body being imported (none: not there).</summary>
    public FNode Find(FBody body)
    {
        if (Op == Opc.Arg) return Ordinal < body.Args.Count ? body.Args[Ordinal] : default;
        return Find(body.Nodes());
    }

    /// <summary>The key of n among the operations in order: its place among those of its kind at its offset (null: not among them).</summary>
    static SiteKey? Of<T>(IEnumerable<T> nodes, T n) where T : IIrNode<T>
    {
        int k = 0;
        foreach (var x in nodes)
        {
            if (EqualityComparer<T>.Default.Equals(x, n)) return new SiteKey(n.Op, n.ILOffset, k);
            if (x.Op == n.Op && x.ILOffset == n.ILOffset) k++;
        }
        return null;
    }

    T? Find<T>(IEnumerable<T> nodes) where T : IIrNode<T>
    {
        int k = 0;
        foreach (var x in nodes)
            if (x.Op == Op && x.ILOffset == ILOffset) { if (k == Ordinal) return x; k++; }
        return default;
    }
}

enum HookKind { Before, After, Value }

/// <summary>One hook: at an operation, call <see cref="Hook"/> with these arguments (each built from the operation in the body being
/// imported; none: no argument).</summary>
sealed record HookSpec(SiteKey Site, HookKind Kind, MethodDesc Hook, Func<FNode, FBody, FNode>[] Args);

/// <summary>What the plugins of one build registered (version 8): the hooks per method, the modules their generated
/// sources became, the clones, the custom sections and the diagnostics. It is applied to every import of a method
/// (<see cref="Rewrite"/>, from ProgramFacts.Import) and read where the compile roots exports, lowers imports and
/// writes sections (Lower/PluginHooks.cs).</summary>
public sealed class PluginState
{
    readonly Dictionary<MethodDesc, List<HookSpec>> _hooks = new();
    internal readonly List<EcmaModule> Modules = [];
    internal readonly List<(MethodDesc Method, HashSet<MethodDesc> Imports, string Export)> Clones = [];
    internal readonly List<(string Name, byte[] Data)> Sections = [];
    internal readonly List<PluginDiagnostic> Diagnostics = [];
    internal readonly List<(string Name, MethodDesc Method)> Exports = [];
    /// <summary>Each import a clone suppresses, with the clones' bit (one per clone).</summary>
    internal readonly Dictionary<MethodDesc, int> SuppressBits = new();
    /// <summary>The plugin asked for the exports a host keeps and restores an instance with (SPEC 12.2).</summary>
    public bool StateExports { get; internal set; }
    public int HookCount => _hooks.Values.Sum(l => l.Count);
    public IReadOnlyList<PluginDiagnostic> Reported => Diagnostics;

    internal void Add(MethodDesc m, HookSpec h)
    {
        var key = m.GetTypicalMethodDefinition();
        if (!_hooks.TryGetValue(key, out var l)) _hooks[key] = l = [];
        l.Add(h);
    }

    internal bool HasHooks(MethodDesc m) => _hooks.ContainsKey(m.GetTypicalMethodDefinition());

    /// <summary>The method's body with its hooks: each a call node (no IL offset of its own), so every pass after it
    /// sees a call like any other. Several hooks at one operation run in the order they were added.</summary>
    public FBody Rewrite(MethodDesc m, FBody body)
    {
        if (!_hooks.TryGetValue(m.GetTypicalMethodDefinition(), out var hooks)) return body;
        // (every site found first: the hooks added change the ordinals of none of the program's own operations, as
        // their offset is -1, but values intercepted are replaced in the operands)
        var at = hooks.Select(h => (h, n: h.Site.Find(body))).ToList();
        var latest = new Dictionary<int, FNode>();
        var lastArgHook = new Dictionary<int, FNode>();
        var lastAfter = new Dictionary<int, FNode>();   // (hooks after one operation run in the order added)   // (hooks on arguments run in the order added, after the arguments)
        foreach (var (h, n) in at)
        {
            if (n.IsNull) continue;
            switch (h.Kind)
            {
                case HookKind.Before:
                {
                    var call = Call(body, n.Block, h, n);
                    var code = n.Block.Code;
                    Place(code, n.IsPhi ? 0 : code.IndexOf(n), call);
                    break;
                }
                case HookKind.After:
                {
                    var call = Call(body, n.Block, h, n);
                    var code = n.Block.Code;
                    // (after the hooks already after it)
                    int i = lastAfter.TryGetValue(n.Ix, out var prevAfter) ? code.IndexOf(prevAfter) + 1 : n.IsPhi ? 0 : code.IndexOf(n) + 1;
                    Place(code, i, call);
                    lastAfter[n.Ix] = call;
                    break;
                }
                case HookKind.Value:
                {
                    // (a second hook on the same value takes the first one's result)
                    var v = latest.GetValueOrDefault(n.Ix, n);
                    var call = Call(body, v.Block, h, v);
                    var code = v.Block.Code;
                    int i;
                    if (v.Op == Opc.Arg) i = lastArgHook.TryGetValue(v.Block.Ix, out var prev) ? code.IndexOf(prev) + 1 : code.FindLastIndex(x => x.Op == Opc.Arg) + 1;
                    else if (v.IsPhi) i = code.FindLastIndex(x => x.Op == Opc.Const && x.ILOffset == -1) + 1;
                    else i = code.IndexOf(v) + 1;
                    Place(code, i, call);
                    if (v.Op == Opc.Arg) lastArgHook[v.Block.Ix] = call;
                    foreach (var x in body.Nodes())
                        if (x != call) { var xa = x.A; for (int k = 0; k < xa.Count; k++) if (xa[k] == v) xa[k] = call; }
                    latest[n.Ix] = call;
                    break;
                }
            }
        }
        return body;
    }

    /// <summary>Inserts a hook call at <paramref name="at"/>, or after the last of its operands made in the block
    /// (a constant is placed at the block's start, which can be after the place asked for).</summary>
    static void Place(FList<FNode> code, int at, FNode call)
    {
        foreach (var a in call.A) if (a.Block == call.Block && code.IndexOf(a) is var k and >= 0 && k + 1 > at) at = k + 1;
        code.Insert(at, call);
    }

    static FNode Call(FBody body, FBlock b, HookSpec h, FNode at)
    {
        var args = new List<FNode>();
        foreach (var make in h.Args) { var a = make(at, body); if (a.IsNull) continue; if (!a.HasBlock) a.Block = b; args.Add(a); }
        // (an argument made here is an operation of its own, placed before the call)
        var rt = h.Hook.Signature.ReturnType;
        var call = body.NewNode(Opc.Call, rt.IsVoid ? VK.Void : Kinds.Of(rt), rt.IsVoid ? StackType.None : Kinds.StackOf(rt), rt.IsVoid ? null : rt, h.Hook, args.Count);
        call.A.AddRange(args.ToArray());
        call.Sub = (byte)CallKind.Direct; call.Block = b; call.Id = body.NextId(); call.ILOffset = -1;
        return call;
    }
}

/// <summary>Hook arguments: constants and the operation's own operands. A constant is a node in the call's block placed
/// by <see cref="Materialize"/>.</summary>
static class HookArgs
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FBody, SlotUses> s_defUse = new();
    /// <summary>The variables' stores and address-takings of a body being rewritten (kept while it is: the hooks added so far are not in
    /// them, but none is a collection's load or a store).</summary>
    public static SlotUses DefUseOf(FBody body) => s_defUse.GetValue(body, b => new SlotUses(b));

    public static Func<FNode, FBody, FNode> Int(int v, TypeDesc int32) => (at, body) => Pending(body, at, body.NewNode(Opc.Const, VK.I32, StackType.Int32, int32).WithI(v));
    public static Func<FNode, FBody, FNode> Bool(bool v, TypeDesc boolean) => (at, body) => Pending(body, at, body.NewNode(Opc.Const, VK.I32, StackType.Int32, boolean).WithI(v ? 1 : 0));
    public static Func<FNode, FBody, FNode> Null(TypeDesc obj) => (at, body) => Pending(body, at, body.NewNode(Opc.LdNull, VK.Ref, StackType.ObjRef, obj));
    public static Func<FNode, FBody, FNode> Self() => (at, _) => at;
    public static Func<FNode, FBody, FNode> Operand(int i) => (at, _) => at.A[i];
    /// <summary>The operand that names the object a receiver comes from (a field's object), resolved at the site.</summary>
    public static Func<FNode, FBody, FNode> Path(Func<FNode, FBody, FNode> find, TypeDesc obj) => (at, body) => find(at, body) is { IsNull: false, Kind: VK.Ref } n ? n : Pending(body, at, body.NewNode(Opc.LdNull, VK.Ref, StackType.ObjRef, obj));

    /// <summary>A constant for a hook call at <paramref name="at"/>: inserted in its block right before the call goes
    /// in (the call is inserted at or after the operation, the constant right before the operation's place... so it
    /// is put just before the operation itself when the hook runs before, else after it).</summary>
    internal static FNode Pending(FBody body, FNode at, FNode c)
    {
        c.Id = body.NextId(); c.ILOffset = -1; c.Block = at.Block;
        // (placed at the block's start, after its phis and its arguments: a constant depends on nothing)
        var code = at.Block.Code;
        int i = code.FindLastIndex(x => x.Op == Opc.Arg) + 1;
        code.Insert(i, c);
        return c;
    }
}

/// <summary>The stores (VarSt) and address-takings (LocA) of each variable of a flat body: what resolving a collection's receiver reads
/// (PluginContext.ResolveCollection), as DefUse gives them in the Node form.</summary>
sealed class SlotUses : ISlotUses<FNode>
{
    readonly Dictionary<long, List<FNode>> _stores = new();
    readonly Dictionary<long, int> _addresses = new();

    public SlotUses(FBody body)
    {
        foreach (var n in body.Nodes())
        {
            if (n.Op == Opc.VarSt) { if (!_stores.TryGetValue(n.I, out var l)) _stores[n.I] = l = []; l.Add(n); }
            else if (n.Op == Opc.LocA) _addresses[n.I] = _addresses.GetValueOrDefault(n.I) + 1;
        }
    }

    public int AddressCount(int variable) => _addresses.GetValueOrDefault(variable);
    public IEnumerable<FNode> StoresOf(int variable) => _stores.TryGetValue(variable, out var l) ? l : [];
}
