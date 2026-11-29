#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using System.Reflection.Metadata;

// The type flow follows the trimming analysis of ILLink and NativeAOT (dotnet/runtime src/tools/illink/src/ILLink.Shared/TrimAnalysis: HandleCallAction,
// IntrinsicId; src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/Dataflow; MIT, (c) .NET Foundation and Contributors): the reflection intrinsics
// (GetField/GetMethod/... with their names and binding flags, GetNestedType, GetMember, Type.GetType("name"), Type.BaseType, Enum.GetValues,
// Activator), DynamicallyAccessedMembers on parameters, receivers, fields, returns and generic parameters. il2wasm's code, written to that design;
// where it differs: a call it cannot follow warns and keeps the members of the types the program constructs, where ILLink keeps nothing.
namespace Il2Wasm.IL.Reach;

/// <summary>What a reflection query asks for (SPEC 6.6): a kind of member.</summary>
public enum QKind : byte { Field, Property, Method, Ctor, Event, Member, Nested, Array }

/// <summary>A reflection query resolved to a type: the members of Target (null: not known, any type the program
/// constructs) of this kind, the name asked for (null: any name) and the binding scope (Scope: bits 4 instance, 8
/// static, 16 public, 32 non-public, as BindingFlags).</summary>
public readonly record struct MemberQuery(TypeDesc? Target, QKind Kind, string? Name, int Scope);

/// <summary>A place a Type object can be held: a parameter (method, argument index; the receiver is 0), a method's
/// return (index -1) or a field (-2).</summary>
public readonly record struct FlowLoc(object Owner, int Slot);

/// <summary>The Type objects a value can be (the trimming analysis' dataflow, over Type values only): types the code
/// names (typeof), the places it comes from (parameters, fields, returns: filled in by the whole-program solve), the
/// static types of objects whose GetType() it is, or unknown (anything).</summary>
public sealed class FlowExpr
{
    public readonly HashSet<TypeDesc> Types = [];
    public readonly HashSet<FlowLoc> Locs = [];
    public readonly HashSet<TypeDesc> Instances = [];
    /// <summary>Type.BaseType of these (ILLink's Type_get_BaseType: the base types of the types the receiver can be).</summary>
    public readonly List<FlowExpr> BaseOf = [];
    public bool Unknown;
    public static readonly FlowExpr UnknownExpr = new() { Unknown = true };
    public void Add(FlowExpr o)
    {
        Types.UnionWith(o.Types); Locs.UnionWith(o.Locs); Instances.UnionWith(o.Instances); Unknown |= o.Unknown;
        foreach (var b in o.BaseOf) if (!BaseOf.Contains(b)) BaseOf.Add(b);
    }
    /// <summary>The places this expression reads, those under a BaseType included.</summary>
    public IEnumerable<FlowLoc> AllLocs() => Locs.Concat(BaseOf.SelectMany(b => b.AllLocs()));
    public bool IsEmpty => !Unknown && Types.Count == 0 && Locs.Count == 0 && Instances.Count == 0;
}

/// <summary>A reflection call of the known shapes (Type.GetField, GetMethods, Activator.CreateInstance, ...): its kind,
/// name and scope, and the Type it asks of, with where it is.</summary>
public sealed record FlowSink(QKind Kind, string? Name, int Scope, FlowExpr Receiver, string Site, bool Lib);

/// <summary>Type flow's facts of one method (built from its first import, with the constants the propagation found).</summary>
public sealed class FlowFacts
{
    public readonly List<(FlowLoc Dst, FlowExpr Src, MethodDesc Caller)> Edges = [];
    public readonly List<FlowSink> Sinks = [];
    public readonly List<TypeDesc> NamedTypes = [];
    public bool Any => Edges.Count > 0 || Sinks.Count > 0 || NamedTypes.Count > 0;
}

/// <summary>The local part of the type flow: from one method's SSA body, the Type values its reflection calls ask of
/// and the places Type values go.</summary>
sealed class FlowBuilder
{
    readonly Body _body;
    readonly Sccp _s;
    readonly MethodDesc _m;
    readonly Dictionary<Node, FlowExpr> _memo = new();
    readonly HashSet<Node> _active = [];
    Dictionary<long, List<Node>>? _varStores;
    public readonly FlowFacts Facts = new();
    public readonly List<TypeDesc> NamedTypes = [];

    /// <summary>The type of a full name ("Ns.Outer+Inner", with an assembly part after a comma left out) among the
    /// assemblies of the context; null when there is none, or the name is a generic instance, array or by-ref.</summary>
    internal static TypeDesc? FindType(TypeSystemContext ctx, string name)
    {
        int comma = name.IndexOf(',');
        string assembly = comma >= 0 ? name[(comma + 1)..].Trim() : "";
        if (comma >= 0) name = name[..comma].Trim();
        if (name.Length == 0 || name.IndexOfAny(['[', ']', '&', '*']) >= 0) return null;
        if (assembly.Contains(',')) assembly = assembly[..assembly.IndexOf(',')].Trim();
        var parts = name.Split('+');
        int dot = parts[0].LastIndexOf('.');
        string ns = dot < 0 ? "" : parts[0][..dot], first = dot < 0 ? parts[0] : parts[0][(dot + 1)..];
        if (ctx is not Il2Wasm.IL.Types.IlContext ic) return null;
        foreach (var m in ic.Modules.OrderBy(x => x.Assembly.GetName().Name, StringComparer.Ordinal))
        {
            if (assembly.Length > 0 && m.Assembly.GetName().Name != assembly) continue;
            if (m.GetType(System.Text.Encoding.UTF8.GetBytes(ns), System.Text.Encoding.UTF8.GetBytes(first), NotFoundBehavior.ReturnNull) is not MetadataType t) continue;
            for (int i = 1; i < parts.Length && t != null; i++) t = t.GetNestedType(System.Text.Encoding.UTF8.GetBytes(parts[i]));
            if (t != null) return t;
        }
        return null;
    }

    public FlowBuilder(Body body, Sccp s) { _body = body; _s = s; _m = body.Method; }

    static bool IsTypeType(TypeDesc? t) => t is MetadataType { Name: var _ } m && m.GetNamespace() == "System" && m.GetName() is "Type" or "RuntimeType"
        || t is MetadataType m2 && m2.GetNamespace() == "System.Reflection" && m2.GetName() == "TypeInfo";

    public static bool IsTypeObject(TypeDesc t) => IsTypeType(t);

    Dictionary<long, List<Node>> VarStores()
    {
        if (_varStores != null) return _varStores;
        _varStores = new();
        foreach (var b in _body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.VarSt && n.A.Length > 0)
                {
                    if (!_varStores.TryGetValue(n.I, out var l)) _varStores[n.I] = l = [];
                    l.Add(n.A[0]);
                }
        return _varStores;
    }

    /// <summary>The Type values of a node.</summary>
    public FlowExpr Eval(Node n)
    {
        if (_memo.TryGetValue(n, out var r)) return r;
        if (!_active.Add(n)) return new FlowExpr();   // (a loop: what it adds the rest of the union has)
        // (a chain deeper than any real one is not followed: no deep recursion in the compiler)
        r = _active.Count > 200 ? FlowExpr.UnknownExpr : EvalCore(n);
        _active.Remove(n);
        return _memo[n] = r;
    }

    FlowExpr EvalCore(Node n)
    {
        var v = _s.ValueOf(n);
        if (v.Obj is TypeDesc known && v.State == Val.S.NonNull) return Named(known);
        switch (n.Op)
        {
            case Opc.TypeOf: return n.X is TypeDesc t ? Named(t) : FlowExpr.UnknownExpr;
            case Opc.LdNull: return new FlowExpr();
            case Opc.Const: return new FlowExpr();
            case Opc.Arg: { var e = new FlowExpr(); e.Locs.Add(new FlowLoc(_m, (int)n.I)); return e; }
            case Opc.Phi: { var e = new FlowExpr(); foreach (var a in n.A) e.Add(Eval(a)); return e; }
            case Opc.CastClass: case Opc.IsInst: return n.A.Length > 0 ? Eval(n.A[0]) : FlowExpr.UnknownExpr;
            case Opc.VarLd:
            {
                var e = new FlowExpr();
                if (!VarStores().TryGetValue(n.I, out var stores)) return FlowExpr.UnknownExpr;
                foreach (var st in stores) e.Add(Eval(st));
                return e;
            }
            case Opc.LdFld: case Opc.LdSFld:
                if (n.X is FieldDesc f && IsTypeType(f.FieldType)) { var e = new FlowExpr(); e.Locs.Add(new FlowLoc(f.GetTypicalFieldDefinition() == f ? f : f, -2)); return e; }
                return FlowExpr.UnknownExpr;
            case Opc.Call when n.X is MethodDesc c:
                return EvalCall(n, c);
        }
        return FlowExpr.UnknownExpr;
    }

    static FlowExpr Named(TypeDesc t)
    {
        var e = new FlowExpr();
        if (t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) e.Unknown = true;
        else e.Types.Add(t);
        return e;
    }

    FlowExpr EvalCall(Node n, MethodDesc c)
    {
        string name = c.GetName();
        var owner = c.OwningType as MetadataType;
        string ons = owner?.GetNamespace() ?? "", on = owner?.GetName() ?? "";
        if (name == "GetType" && c.Signature.Length == 0 && !c.Signature.IsStatic && ons == "System" && on == "Object" && n.A.Length == 1)
        {
            var e = new FlowExpr();
            var rv = _s.ValueOf(n.A[0]);
            var st = rv.Type ?? n.A[0].Type;
            if (rv.Type != null && rv.State is Val.S.NonNull or Val.S.Typed && rv.Obj == null && !rv.Type.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) e.Types.Add(rv.Type);
            // (an object of static type object can be of any type: not followed, rather than every type the program constructs)
            else if (st == null || st.IsObject || st.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) e.Unknown = true;
            else e.Instances.Add(st);
            return e;
        }
        // (GetTypeInfo, AsType, UnderlyingSystemType: the same Type object)
        if (c.Signature.Length == 0 && !c.Signature.IsStatic && n.A.Length == 1 && name is "AsType" or "get_UnderlyingSystemType" && IsTypeType(owner))
            return Eval(n.A[0]);
        if (name == "GetTypeInfo" && c.Signature.IsStatic && c.Signature.Length == 1 && n.A.Length == 1 && (on is "IntrospectionExtensions" or "RuntimeReflectionExtensions"))
            return Eval(n.A[0]);
        // (Type.GetType("Ns.Name"), a name the code gives: the type of that name in the program's assemblies and the framework)
        if (name == "GetType" && c.Signature.IsStatic && ons == "System" && on == "Type" && c.Signature.Length >= 1 && c.Signature[0].IsString && n.A.Length >= 1 && StringArg(n, 0) is { } tn)
        {
            if (FindType(c.Context, tn) is { } found) { NamedTypes.Add(found); return Named(found); }
            return new FlowExpr();   // (no such type: null)
        }
        if (name == "get_BaseType" && !c.Signature.IsStatic && IsTypeType(owner) && n.A.Length == 1)
        {
            var be = new FlowExpr();
            be.BaseOf.Add(Eval(n.A[0]));
            return be;
        }
        if (IsTypeType(c.Signature.ReturnType) && (CallKind)n.Sub == CallKind.Direct && !ProgramFacts.Opaque(c))
        {
            var e = new FlowExpr();
            e.Locs.Add(new FlowLoc(c, -1));
            return e;
        }
        return FlowExpr.UnknownExpr;
    }

    // -------------------------------------------------------------------------------------------------- queries

    const int IgnoreCase = 1, Instance = 4, Static = 8, Public = 16, NonPublic = 32;
    const int DefaultScope = Instance | Static | Public;

    /// <summary>The flow facts of the body: the places Type values go and the reflection calls that ask of them.</summary>
    public FlowFacts Build()
    {
        foreach (var b in _s.ExecutableBlocks)
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.Call when n.X is MethodDesc c:
                        CallFacts(n, c);
                        break;
                    case Opc.NewObj when n.X is MethodDesc ctor:
                        Args(n, ctor, 1);
                        break;
                    case Opc.StFld or Opc.StSFld when n.X is FieldDesc sf && IsTypeType(sf.FieldType):
                        Facts.Edges.Add((new FlowLoc(sf, -2), Eval(n.A[^1]), _m));
                        break;
                    case Opc.Ret when n.A.Length > 0 && IsTypeType(_m.Signature.ReturnType):
                        Facts.Edges.Add((new FlowLoc(_m, -1), Eval(n.A[0]), _m));
                        break;
                }
            }
        Facts.NamedTypes.AddRange(NamedTypes);
        return Facts;
    }

    /// <summary>The Type values passed to a callee's parameters: edges to its parameter places (an argument for a Type
    /// parameter; for an object parameter only a Type the code names or makes with GetType).</summary>
    void Args(Node n, MethodDesc c, int first)
    {
        var sig = c.Signature;
        for (int j = 0; j < sig.Length && j < n.A.Length; j++)
        {
            var pt = sig[j];
            int raw = j + first;
            if (IsTypeType(pt)) Facts.Edges.Add((new FlowLoc(c, raw), Eval(n.A[j]), _m));
        }
    }

    void CallFacts(Node n, MethodDesc c)
    {
        var sig = c.Signature;
        int off = sig.IsStatic ? 0 : 1;
        // (every Type argument goes to its parameter, a Type receiver to the callee's `this`)
        // (Activator.CreateInstance(Type) and (Type, bool) are served by the activation switch, not by records)
        bool activation = c.Signature.IsStatic && c.OwningType is MetadataType { Name: var _ } ao && ao.GetName() == "Activator" && ao.GetNamespace() == "System" && c.GetName() == "CreateInstance"
            && sig.Length >= 1 && IsTypeType(sig[0]) && (sig.Length == 1 || sig.Length == 2 && sig[1].IsWellKnownType(WellKnownType.Boolean));
        for (int j = 0; j < sig.Length && j + off < n.A.Length; j++)
        {
            var pt = sig[j];
            var a = n.A[j + off];
            if (activation) break;
            if (IsTypeType(pt)) Facts.Edges.Add((new FlowLoc(c, j + off), Eval(a), _m));
            else if (pt.IsObject && (a.Op == Opc.TypeOf || a.Op == Opc.Call && a.X is MethodDesc gm && gm.GetName() == "GetType" && !gm.Signature.IsStatic))
            {
                var ev = Eval(a);
                if (!ev.Unknown) Facts.Edges.Add((new FlowLoc(c, j + off), ev, _m));
            }
        }
        // (a reflection call of a known shape is a sink; the receiver of another call on a Type goes to the callee's own annotation)
        if (!Sink(n, c) && !sig.IsStatic && n.A.Length > 0 && IsTypeType(c.OwningType)) Facts.Edges.Add((new FlowLoc(c, 0), Eval(n.A[0]), _m));
    }

    static int ScopeOf(long bf) => (int)(bf & (IgnoreCase | Instance | Static | Public | NonPublic));

    /// <summary>An argument's integer constant (a BindingFlags), when the propagation has one.</summary>
    long? ConstArg(Node n, int i)
    {
        var v = _s.Operand(n, i);
        return v.IsConst ? v.V : null;
    }

    string? StringArg(Node n, int i)
    {
        var a = n.A[i];
        if (a.Op == Opc.LdStr && a.X is string s) return s;
        var v = _s.Operand(n, i);
        return v.Obj as string;
    }

    /// <summary>The binding scope of a call's BindingFlags argument; the default when it has none; -1 when it is not a
    /// constant (any scope).</summary>
    int ScopeOfCall(Node n, MethodDesc c, int off, int dflt)
    {
        var sig = c.Signature;
        for (int j = 0; j < sig.Length; j++)
            if (sig[j] is MetadataType { Name: var _ } pt && pt.GetName() == "BindingFlags" && pt.GetNamespace() == "System.Reflection")
                return ConstArg(n, j + off) is { } v ? ScopeOf(v) : Instance | Static | Public | NonPublic;
        return dflt;
    }

    static readonly Dictionary<string, (QKind Kind, bool Named)> s_typeQueries = new()
    {
        ["GetField"] = (QKind.Field, true), ["GetFields"] = (QKind.Field, false),
        ["GetProperty"] = (QKind.Property, true), ["GetProperties"] = (QKind.Property, false),
        ["GetMethod"] = (QKind.Method, true), ["GetMethods"] = (QKind.Method, false),
        ["GetConstructor"] = (QKind.Ctor, false), ["GetConstructors"] = (QKind.Ctor, false),
        ["GetEvent"] = (QKind.Event, true), ["GetEvents"] = (QKind.Event, false),
        ["GetMember"] = (QKind.Member, true), ["GetMembers"] = (QKind.Member, false),
        ["GetNestedType"] = (QKind.Nested, true), ["GetNestedTypes"] = (QKind.Nested, false),
        ["InvokeMember"] = (QKind.Member, true),
        ["GetDefaultMembers"] = (QKind.Member, false),
    };

    // (the wrappers a program calls: TypeInfo's declared members, RuntimeReflectionExtensions' runtime members)
    static readonly Dictionary<string, (QKind Kind, bool Named, bool Declared)> s_infoQueries = new()
    {
        ["get_DeclaredFields"] = (QKind.Field, false, true), ["GetDeclaredField"] = (QKind.Field, true, true), ["GetRuntimeFields"] = (QKind.Field, false, false), ["GetRuntimeField"] = (QKind.Field, true, false),
        ["get_DeclaredProperties"] = (QKind.Property, false, true), ["GetDeclaredProperty"] = (QKind.Property, true, true), ["GetRuntimeProperties"] = (QKind.Property, false, false), ["GetRuntimeProperty"] = (QKind.Property, true, false),
        ["get_DeclaredMethods"] = (QKind.Method, false, true), ["GetDeclaredMethod"] = (QKind.Method, true, true), ["GetDeclaredMethods"] = (QKind.Method, true, true), ["GetRuntimeMethods"] = (QKind.Method, false, false), ["GetRuntimeMethod"] = (QKind.Method, true, false),
        ["get_DeclaredConstructors"] = (QKind.Ctor, false, true),
        ["get_DeclaredEvents"] = (QKind.Event, false, true), ["GetDeclaredEvent"] = (QKind.Event, true, true), ["GetRuntimeEvents"] = (QKind.Event, false, false), ["GetRuntimeEvent"] = (QKind.Event, true, false),
        ["get_DeclaredMembers"] = (QKind.Member, false, true),
    };

    bool Lib => _m.OwningType is MetadataType lm && lm.Module == lm.Context.SystemModule;
    string Site(Node n, MethodDesc c) => $"{_m} calls {c.OwningType}.{c.GetName()}";

    bool Sink(Node n, MethodDesc c)
    {
        if (c.OwningType is not MetadataType owner) return false;
        string ons = owner.GetNamespace(), on = owner.GetName(), name = c.GetName();
        int off = c.Signature.IsStatic ? 0 : 1;
        if (ons == "System" && on == "Type" && !c.Signature.IsStatic && s_typeQueries.TryGetValue(name, out var q) && n.A.Length > 0)
        {
            string? nm = q.Named && c.Signature.Length > 0 && c.Signature[0] is { IsString: true } && n.A.Length > 1 ? StringArg(n, 1) : null;
            if (nm != null && q.Kind == QKind.Member && nm.Contains('*')) nm = null;
            int dflt = q.Kind == QKind.Ctor ? Instance | Public : q.Kind == QKind.Nested ? Public : DefaultScope;
            int scope = name == "InvokeMember" ? ScopeOf(ConstArg(n, 2) ?? (Instance | Static | Public | NonPublic)) : ScopeOfCall(n, c, off, dflt);
            Facts.Sinks.Add(new FlowSink(q.Kind, nm, scope, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        // Enum.GetValues(Type) makes an array of the enum type (ILLink's Enum_GetValues: the array type of each enum the Type can be)
        if (ons == "System" && on == "Enum" && name == "GetValues" && c.Signature.IsStatic && c.Signature.Length == 1 && IsTypeType(c.Signature[0]) && n.A.Length == 1)
        {
            Facts.Sinks.Add(new FlowSink(QKind.Array, null, 0, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        if (ons == "System.Reflection" && on == "TypeInfo" && s_infoQueries.TryGetValue(name, out var iq) && n.A.Length > 0)
        {
            string? nm = iq.Named && n.A.Length > 1 ? StringArg(n, 1) : null;
            Facts.Sinks.Add(new FlowSink(iq.Kind, nm, iq.Kind == QKind.Ctor ? Instance | Static | Public | NonPublic : Instance | Static | Public | NonPublic, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        if (ons == "System.Reflection" && on == "RuntimeReflectionExtensions" && s_infoQueries.TryGetValue(name, out var rq) && n.A.Length > 0)
        {
            string? nm = rq.Named && n.A.Length > 1 ? StringArg(n, 1) : null;
            Facts.Sinks.Add(new FlowSink(rq.Kind, nm, Instance | Static | Public, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        return false;
    }
}

/// <summary>The whole-program part: the places Type values go and the reflection calls, closed over the places.</summary>
public sealed class FlowSolver
{
    readonly List<(FlowLoc Dst, FlowExpr Src, MethodDesc Caller)> _edges = [];
    readonly List<FlowSink> _sinks = [];

    public void Add(FlowFacts f) { _edges.AddRange(f.Edges); _sinks.AddRange(f.Sinks); }

    sealed class Value { public readonly HashSet<TypeDesc> Types = []; public readonly HashSet<TypeDesc> Instances = []; public readonly HashSet<TypeDesc> Expanded = []; public bool Unknown; }

    /// <summary>The queries the flows resolve to. <paramref name="indirect"/>: whether a method is reached other than by
    /// calls the analysis saw (its parameters are then unknown unless annotated). <paramref name="annotated"/>: the
    /// DynamicallyAccessedMembers mask of a place (0: none). <paramref name="derived"/>: the types an object of a
    /// static type can be. <paramref name="warn"/>: where a flow could not be followed.</summary>
    public List<MemberQuery> Resolve(Func<MethodDesc, bool> indirect, Func<FlowLoc, int> annotated, Func<TypeDesc, IEnumerable<TypeDesc>> derivedOf, Action<string> warn)
    {
        // (the types an object of a static type can be: asked once for each)
        var derivedMemo = new Dictionary<TypeDesc, TypeDesc[]>();
        IEnumerable<TypeDesc> derived(TypeDesc st) => derivedMemo.TryGetValue(st, out var d) ? d : derivedMemo[st] = [.. derivedOf(st)];
        var annotatedMemo = new Dictionary<FlowLoc, int>();
        var annotatedFn = annotated;
        annotated = l => annotatedMemo.TryGetValue(l, out var m) ? m : annotatedMemo[l] = annotatedFn(l);
        var values = new Dictionary<FlowLoc, Value>();
        Value Of(FlowLoc l)
        {
            if (!values.TryGetValue(l, out var v))
            {
                values[l] = v = new Value();
                // (a parameter of a method reached other than by the calls seen: unknown, unless the annotation promises its callers)
                if (l.Slot >= 0 && l.Owner is MethodDesc m && indirect(m) && annotated(l) == 0) v.Unknown = true;
            }
            return v;
        }
        // (the closure: a place holds what its edges bring; an edge is looked at again when a place it reads changes)
        var readers = new Dictionary<FlowLoc, List<int>>();
        for (int i = 0; i < _edges.Count; i++)
            foreach (var l in _edges[i].Src.AllLocs())
            {
                if (!readers.TryGetValue(l, out var rl)) readers[l] = rl = [];
                rl.Add(i);
            }
        var queue = new Queue<int>(Enumerable.Range(0, _edges.Count));
        var queued = new bool[_edges.Count];
        Array.Fill(queued, true);
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            queued[i] = false;
            var (dst, src, _) = _edges[i];
            if (Merge(Of(dst), src, Of, derived) && readers.TryGetValue(dst, out var rs))
                foreach (var j in rs) if (!queued[j]) { queued[j] = true; queue.Enqueue(j); }
        }
        var result = new List<MemberQuery>();
        var seen = new HashSet<MemberQuery>();
        void Emit(MemberQuery q) { if (seen.Add(q)) result.Add(q); }
        foreach (var sk in _sinks)
        {
            var tmp = new Value();
            Merge(tmp, sk.Receiver, Of, derived);
            foreach (var t in tmp.Types) Emit(new MemberQuery(t, sk.Kind, sk.Name, sk.Scope));
            if (tmp.Unknown && !sk.Lib)
            {
                warn(sk.Site + ": the Type it asks of cannot be followed; the members of the types the program constructs are kept");
                Emit(new MemberQuery(null, sk.Kind, sk.Name, sk.Scope));
            }
        }
        // (an argument that cannot be followed into a parameter annotated for reflection: where the call is)
        foreach (var (dst, src, caller) in _edges)
        {
            int dm = annotated(dst);
            if (dm == 0 || caller.OwningType is MetadataType cm && cm.Module == cm.Context.SystemModule) continue;
            var tmp = new Value();
            Merge(tmp, src, Of, derived);
            if (!tmp.Unknown) continue;
            warn($"{caller}: an argument for {dst.Owner} cannot be followed, and it is annotated for reflection; the members of the types the program constructs are kept");
            DamQueries(null, dm, Emit);
        }
        // (a place with an annotation: its types keep what it says)
        foreach (var (loc, v) in values)
        {
            int mask = annotated(loc);
            if (mask == 0) continue;
            foreach (var t in v.Types) DamQueries(t, mask, Emit);
            foreach (var t in v.Instances) foreach (var d in derived(t)) DamQueries(d, mask, Emit);
        }
        return result;
    }

    static bool Merge(Value d, FlowExpr src, Func<FlowLoc, Value> of, Func<TypeDesc, IEnumerable<TypeDesc>> derived)
    {
        bool ch = false;
        foreach (var t in src.Types) ch |= d.Types.Add(t);
        foreach (var t in src.Instances) ch |= d.Instances.Add(t);
        if (src.Unknown && !d.Unknown) { d.Unknown = true; ch = true; }
        foreach (var l in src.Locs)
        {
            var s = of(l);
            if (ReferenceEquals(s, d)) continue;
            foreach (var t in s.Types) ch |= d.Types.Add(t);
            foreach (var t in s.Instances) ch |= d.Instances.Add(t);
            if (s.Unknown && !d.Unknown) { d.Unknown = true; ch = true; }
        }
        // (the base types of what a receiver can be)
        foreach (var sub in src.BaseOf)
        {
            var tmp = new Value();
            Merge(tmp, sub, of, derived);
            foreach (var t in tmp.Types) if (t.BaseType is { } bt) ch |= d.Types.Add(bt);
            if (tmp.Unknown && !d.Unknown) { d.Unknown = true; ch = true; }
        }
        // (the objects' types: the types an object of the static type can be, added to the types themselves)
        if (d.Instances.Count > d.Expanded.Count)
            foreach (var st in d.Instances.ToList())
                if (d.Expanded.Add(st))
                    foreach (var t in derived(st)) ch |= d.Types.Add(t);
        return ch;
    }

    /// <summary>DynamicallyAccessedMemberTypes: what a mask keeps.</summary>
    internal static void DamQueries(TypeDesc? t, int mask, Action<MemberQuery> emit)
    {
        const int PI = Instance | Public, NPI = Instance | NonPublic;
        if ((mask & 0x3) != 0) emit(new MemberQuery(t, QKind.Ctor, null, Instance | Public));       // (PublicParameterlessConstructor, PublicConstructors)
        if ((mask & 0x4) != 0) emit(new MemberQuery(t, QKind.Ctor, null, Instance | NonPublic));
        if ((mask & 0x8) != 0) emit(new MemberQuery(t, QKind.Method, null, Instance | Static | Public));
        if ((mask & 0x10) != 0) emit(new MemberQuery(t, QKind.Method, null, Instance | Static | NonPublic));
        if ((mask & 0x20) != 0) emit(new MemberQuery(t, QKind.Field, null, Instance | Static | Public));
        if ((mask & 0x40) != 0) emit(new MemberQuery(t, QKind.Field, null, Instance | Static | NonPublic));
        if ((mask & 0x200) != 0) emit(new MemberQuery(t, QKind.Property, null, Instance | Static | Public));
        if ((mask & 0x400) != 0) emit(new MemberQuery(t, QKind.Property, null, Instance | Static | NonPublic));
        if ((mask & 0x800) != 0) emit(new MemberQuery(t, QKind.Event, null, Instance | Static | Public));
        if ((mask & 0x1000) != 0) emit(new MemberQuery(t, QKind.Event, null, Instance | Static | NonPublic));
        _ = PI; _ = NPI;
    }

    const int Instance = 4, Static = 8, Public = 16, NonPublic = 32;

    /// <summary>DynamicallyAccessedMembers' mask on a method's parameter (slot 0 is the receiver: the method's own
    /// attribute), a return (-1) or a field (-2); 0 when it has none.</summary>
    public static int Annotation(FlowLoc l)
    {
        try
        {
            switch (l.Owner)
            {
                case FieldDesc f when f.GetTypicalFieldDefinition() is EcmaField ef:
                    return MaskOf(ef.Module, ef.MetadataReader.GetFieldDefinition(ef.Handle).GetCustomAttributes());
                case MethodDesc m when m.GetTypicalMethodDefinition() is EcmaMethod em:
                {
                    var md = em.MetadataReader;
                    var def = md.GetMethodDefinition(em.Handle);
                    // (a method's own attribute annotates its receiver; the return and the parameters have their own)
                    if (l.Slot == 0 && !m.Signature.IsStatic) return MaskOf(em.Module, def.GetCustomAttributes());
                    int seq = l.Slot == -1 ? 0 : l.Slot - (m.Signature.IsStatic ? 0 : 1) + 1;
                    if (seq < 0) return 0;
                    foreach (var ph in def.GetParameters())
                    {
                        var p = md.GetParameter(ph);
                        if (p.SequenceNumber == seq) return MaskOf(em.Module, p.GetCustomAttributes());
                    }
                    return 0;
                }
            }
        }
        catch (Exception e) when (e is BadImageFormatException or TypeSystemException) { }
        return 0;
    }

    internal static int MaskOf(EcmaModule module, CustomAttributeHandleCollection attrs)
    {
        var md = module.MetadataReader;
        foreach (var h in attrs)
        {
            var ca = md.GetCustomAttribute(h);
            if (module.GetObject(ca.Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) continue;
            if (ctor.OwningType is not MetadataType { Name: var _ } at || at.GetName() != "DynamicallyAccessedMembersAttribute" || at.GetNamespace() != "System.Diagnostics.CodeAnalysis") continue;
            var v = ca.DecodeValue(new CustomAttributeTypeProvider(module));
            if (v.FixedArguments.Length == 1 && v.FixedArguments[0].Value is int mask) return mask;
        }
        return 0;
    }
}
