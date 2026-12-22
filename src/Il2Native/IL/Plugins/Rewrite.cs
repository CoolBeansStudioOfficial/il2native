#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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
    public static SiteKey Of(Body body, Node n)
    {
        if (n.Op == Opc.Arg) return new SiteKey(Opc.Arg, -1, (int)n.I);
        int k = 0;
        foreach (var b in body.Blocks)
            foreach (var x in b.Phis.Concat(b.Code))
            {
                if (x == n) return new SiteKey(n.Op, n.ILOffset, k);
                if (x.Op == n.Op && x.ILOffset == n.ILOffset) k++;
            }
        throw new ArgumentException($"{n} is not an operation of {body.Method}");
    }

    public Node? Find(Body body)
    {
        if (Op == Opc.Arg) return Ordinal < body.Args.Length ? body.Args[Ordinal] : null;
        int k = 0;
        foreach (var b in body.Blocks)
            foreach (var x in b.Phis.Concat(b.Code))
                if (x.Op == Op && x.ILOffset == ILOffset) { if (k == Ordinal) return x; k++; }
        return null;
    }
}

enum HookKind { Before, After, Value }

/// <summary>One hook: at an operation, call <see cref="Hook"/> with these arguments (each built from the operation).</summary>
sealed record HookSpec(SiteKey Site, HookKind Kind, MethodDesc Hook, Func<Node, Body, Node?>[] Args);

/// <summary>What the plugins of one build registered (version 8): the hooks per method, the modules their generated
/// sources became, the clones, the custom sections and the diagnostics. It is applied to every import of a method
/// (<see cref="Rewrite"/>, from ProgramFacts.Import) and read where the compile roots exports, lowers imports and
/// writes sections (Lower/PluginHooks.cs).</summary>
public sealed class PluginState
{
    readonly Dictionary<MethodDesc, List<HookSpec>> _hooks = new();
    internal readonly List<EcmaModule> Modules = [];
    internal readonly List<(MethodDesc Method, HashSet<MethodDesc> Imports, string Export)> Clones = [];
    internal readonly List<(string Name, ImmutableArray<byte> Data)> Sections = [];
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
    public Body Rewrite(MethodDesc m, Body body)
    {
        if (!_hooks.TryGetValue(m.GetTypicalMethodDefinition(), out var hooks)) return body;
        // (every site found first: the hooks added change the ordinals of none of the program's own operations, as
        // their offset is -1, but values intercepted are replaced in the operands)
        var at = hooks.Select(h => (h, n: h.Site.Find(body))).ToList();
        var latest = new Dictionary<Node, Node>();
        var lastArgHook = new Dictionary<Block, Node>();
        var lastAfter = new Dictionary<Node, Node>();   // (hooks after one operation run in the order added)   // (hooks on arguments run in the order added, after the arguments)
        foreach (var (h, n) in at)
        {
            if (n == null) continue;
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
                    int i = lastAfter.TryGetValue(n, out var prevAfter) ? code.IndexOf(prevAfter) + 1 : n.IsPhi ? 0 : code.IndexOf(n) + 1;
                    Place(code, i, call);
                    lastAfter[n] = call;
                    break;
                }
                case HookKind.Value:
                {
                    // (a second hook on the same value takes the first one's result)
                    var v = latest.GetValueOrDefault(n, n);
                    var call = Call(body, v.Block, h, v);
                    var code = v.Block.Code;
                    int i;
                    if (v.Op == Opc.Arg) i = lastArgHook.TryGetValue(v.Block, out var prev) ? code.IndexOf(prev) + 1 : code.FindLastIndex(x => x.Op == Opc.Arg) + 1;
                    else if (v.IsPhi) i = code.FindLastIndex(x => x.Op == Opc.Const && x.ILOffset == -1) + 1;
                    else i = code.IndexOf(v) + 1;
                    Place(code, i, call);
                    if (v.Op == Opc.Arg) lastArgHook[v.Block] = call;
                    foreach (var b in body.Blocks)
                        foreach (var x in b.Phis.Concat(b.Code))
                            if (x != call) for (int k = 0; k < x.A.Length; k++) if (x.A[k] == v) x.A[k] = call;
                    latest[n] = call;
                    break;
                }
            }
        }
        return body;
    }

    /// <summary>Inserts a hook call at <paramref name="at"/>, or after the last of its operands made in the block
    /// (a constant is placed at the block's start, which can be after the place asked for).</summary>
    static void Place(List<Node> code, int at, Node call)
    {
        foreach (var a in call.A) if (a.Block == call.Block && code.IndexOf(a) is var k and >= 0 && k + 1 > at) at = k + 1;
        code.Insert(at, call);
    }

    static Node Call(Body body, Block b, HookSpec h, Node at)
    {
        var args = new List<Node>();
        foreach (var make in h.Args) if (make(at, body) is { } a) { a.Block ??= b; args.Add(a); }
        // (an argument made here is an operation of its own, placed before the call)
        var rt = h.Hook.Signature.ReturnType;
        var call = new Node
        {
            Op = Opc.Call, Kind = rt.IsVoid ? VK.Void : Kinds.Of(rt), SType = rt.IsVoid ? StackType.None : Kinds.StackOf(rt), Type = rt.IsVoid ? null : rt,
            X = h.Hook, A = args.ToArray(), Sub = (byte)CallKind.Direct, Block = b, Id = body.NextId(), ILOffset = -1,
        };
        return call;
    }
}

/// <summary>Hook arguments: constants and the operation's own operands. A constant is a node in the call's block placed
/// by <see cref="Materialize"/>.</summary>
static class HookArgs
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Body, DefUse> s_defUse = new();
    /// <summary>The def-use chains of a body being rewritten (kept while it is: the hooks added so far are not in them,
    /// but none is a collection's load or a store).</summary>
    public static DefUse DefUseOf(Body body) => s_defUse.GetValue(body, b => new DefUse(b));

    public static Func<Node, Body, Node?> Int(int v, TypeDesc int32) => (at, body) => Pending(body, at, new Node { Op = Opc.Const, Kind = VK.I32, SType = StackType.Int32, Type = int32, I = v });
    public static Func<Node, Body, Node?> Bool(bool v, TypeDesc boolean) => (at, body) => Pending(body, at, new Node { Op = Opc.Const, Kind = VK.I32, SType = StackType.Int32, Type = boolean, I = v ? 1 : 0 });
    public static Func<Node, Body, Node?> Null(TypeDesc obj) => (at, body) => Pending(body, at, new Node { Op = Opc.LdNull, Kind = VK.Ref, SType = StackType.ObjRef, Type = obj });
    public static Func<Node, Body, Node?> Self() => (at, _) => at;
    public static Func<Node, Body, Node?> Operand(int i) => (at, _) => at.A[i];
    /// <summary>The operand that names the object a receiver comes from (a field's object), resolved at the site.</summary>
    public static Func<Node, Body, Node?> Path(Func<Node, Body, Node?> find, TypeDesc obj) => (at, body) => find(at, body) is { Kind: VK.Ref } n ? n : Pending(body, at, new Node { Op = Opc.LdNull, Kind = VK.Ref, SType = StackType.ObjRef, Type = obj });

    /// <summary>A constant for a hook call at <paramref name="at"/>: inserted in its block right before the call goes
    /// in (the call is inserted at or after the operation, the constant right before the operation's place... so it
    /// is put just before the operation itself when the hook runs before, else after it).</summary>
    static Node Pending(Body body, Node at, Node c)
    {
        c.Id = body.NextId(); c.ILOffset = -1; c.Block = at.Block;
        // (placed at the block's start, after its phis and its arguments: a constant depends on nothing)
        var code = at.Block.Code;
        int i = code.FindLastIndex(x => x.Op == Opc.Arg) + 1;
        code.Insert(i, c);
        return c;
    }
}
