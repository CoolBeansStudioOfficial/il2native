#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Plugins;

// Member accesses, collection entries and unsure sites over the IR of the program's reachable methods.
public sealed partial class PluginContext
{
    /// <summary>Every read and write of a field, and of the entries of the collection a field holds, in the program's
    /// reachable methods (constructors and static constructors included), in method and operation order.</summary>
    public IReadOnlyList<MemberAccess> Accesses => _accesses ??= BuildAccesses();
    List<MemberAccess>? _accesses;

    /// <summary>The accesses of one field (any instantiation of its type).</summary>
    public IEnumerable<MemberAccess> AccessesOf(FieldDesc member)
    {
        var t = member.GetTypicalFieldDefinition();
        return Accesses.Where(a => a.Member.GetTypicalFieldDefinition() == t);
    }

    /// <summary>The spots the analyses cannot be sure about (SPEC 12.1's "unsure sites"): unknown delegates,
    /// reflection, members' addresses handed on, collections that leave, reinterpreted memory.</summary>
    public IReadOnlyList<UnsureSite> UnsureSites => _unsure ??= BuildUnsure();
    List<UnsureSite>? _unsure;

    /// <summary>The field a collection operand is loaded from (ldfld or ldsfld right there, through casts), with the
    /// load's receiver (null for a static); null when it is not a field's.</summary>
    public static (FieldDesc Field, Node Load, Node? Receiver)? CollectionField(Node collection) => CollectionFieldOf(collection);

    /// <summary>CollectionField over either form (the plugins' Node bodies, the flat body a hook's argument is found in: Rewrite.cs).</summary>
    static (FieldDesc Field, T Load, T? Receiver)? CollectionFieldOf<T>(T collection) where T : IIrNode<T>
    {
        var n = collection;
        while (n.Op is Opc.CastClass or Opc.Conv) n = n.Arg(0);
        return n.Op switch
        {
            Opc.LdFld when IsCollection(((FieldDesc)n.X!).FieldType) => ((FieldDesc)n.X!, n, n.Arg(0).Kind == VK.Ref ? n.Arg(0) : default),
            Opc.LdSFld when IsCollection(((FieldDesc)n.X!).FieldType) => ((FieldDesc)n.X!, n, default),
            _ => null,
        };
    }

    /// <summary>The field a collection operand comes from, also through the variables and phis the importer makes of
    /// a receiver kept across a compound assignment (<c>d[k] += 1</c>: the dictionary and the key are spilled to
    /// temporaries) when every store into them is a load of the same field. The receiver is then kept only when it is
    /// an argument (it dominates every use). Over either form: the variables' stores and address-takings from <paramref name="du"/>.</summary>
    internal static (FieldDesc Field, T Load, T? Receiver)? ResolveCollection<T>(ISlotUses<T> du, T collection, int depth = 0) where T : IIrNode<T>
    {
        if (CollectionFieldOf(collection) is { } direct) return direct;
        var n = collection;
        while (n.Op is Opc.CastClass or Opc.Conv) n = n.Arg(0);
        if (depth > 8) return null;
        List<T> sources = [];
        if (n.Op == Opc.VarLd)
        {
            if (du.AddressCount((int)n.I) > 0) return null;
            foreach (var st in du.StoresOf((int)n.I)) sources.Add(st.Arg(0));
        }
        else if (n.Op == Opc.Phi) for (int i = 0; i < n.ArgCount; i++) sources.Add(n.Arg(i));
        else return null;
        (FieldDesc Field, T Load, T? Receiver)? found = null;
        var eq = EqualityComparer<T?>.Default;
        foreach (var src in sources)
        {
            if (ResolveCollection(du, src, depth + 1) is not { } r) return null;
            if (found == null) found = r;
            else if (found.Value.Field != r.Field) return null;
            else if (!eq.Equals(found.Value.Receiver, r.Receiver)) found = (r.Field, found.Value.Load, default);
        }
        if (found is { } f && f.Receiver is { } rc && !T.Nil(rc) && rc.Op != Opc.Arg) found = (f.Field, f.Load, default);
        return found;
    }

    static bool IsCollection(TypeDesc t)
    {
        if (t.IsString || t.IsValueType && !t.IsGenericDefinition && t is not ArrayType) return false;
        if (t is ArrayType) return true;
        if (t is not MetadataType) return false;
        for (TypeDesc? x = t; x != null; x = x.BaseType)
            foreach (var i in x.RuntimeInterfaces)
                if (i is MetadataType mi && mi.GetName() is "IEnumerable" or "IEnumerable`1" && mi.GetNamespace().StartsWith("System.Collections")) return true;
        return t.IsInterface && t is MetadataType it && it.GetNamespace().StartsWith("System.Collections");
    }

    static readonly HashSet<string> s_entryWrites = ["set_Item", "Add", "TryAdd", "Remove", "Clear", "Insert", "RemoveAt", "RemoveAll", "RemoveRange",
        "AddRange", "InsertRange", "Sort", "Reverse", "Push", "Pop", "Enqueue", "Dequeue", "TryPop", "TryDequeue", "RemoveWhere", "UnionWith",
        "ExceptWith", "IntersectWith", "SymmetricExceptWith", "AddFirst", "AddLast", "RemoveFirst", "RemoveLast", "Fill", "Resize", "set_Capacity",
        "TrimExcess", "EnsureCapacity", "GetValueRefOrAddDefault"];
    static readonly HashSet<string> s_keyedByName = ["set_Item", "get_Item", "RemoveAt", "Insert", "ElementAt"];
    static readonly HashSet<string> s_keyedInDictionaries = ["Add", "TryAdd", "Remove", "ContainsKey", "TryGetValue", "Contains", "GetValueOrDefault"];

    static bool IsWrite(MethodDesc m) => s_entryWrites.Contains(m.GetName());

    static bool IsKeyed(MethodDesc m)
    {
        var name = m.GetName();
        if (s_keyedByName.Contains(name)) return true;
        var owner = (m.OwningType as MetadataType)?.GetName() ?? "";
        return (owner.Contains("Dictionary") || owner.Contains("Set`")) && s_keyedInDictionaries.Contains(name);
    }

    List<MemberAccess> BuildAccesses()
    {
        var r = new List<MemberAccess>();
        foreach (var m in ProgramMethods)
        {
            if (BodyOf(m) is not { } b) continue;
            var g = ControlFlowOf(m)!;
            var du = DefUseOf(m)!;
            foreach (var bl in b.Blocks)
            {
                IReadOnlyList<BranchCondition>? conds = null;
                IReadOnlyList<BranchCondition> C() => conds ??= g.ConditionsOf(bl);
                foreach (var n in bl.Code)
                {
                    switch (n.Op)
                    {
                        case Opc.StFld: r.Add(new MemberAccess((FieldDesc)n.X!, m, n, AccessKind.Write, C()) { Receiver = n.A[0].Kind == VK.Ref ? n.A[0] : null }); break;
                        case Opc.StSFld: r.Add(new MemberAccess((FieldDesc)n.X!, m, n, AccessKind.Write, C())); break;
                        case Opc.LdFld: r.Add(new MemberAccess((FieldDesc)n.X!, m, n, AccessKind.Read, C()) { Receiver = n.A[0].Kind == VK.Ref ? n.A[0] : null }); break;
                        case Opc.LdSFld: r.Add(new MemberAccess((FieldDesc)n.X!, m, n, AccessKind.Read, C())); break;
                        case Opc.StElem when ResolveCollection(du, n.A[0]) is var (f, _, recv):
                            r.Add(new MemberAccess(f, m, n, AccessKind.Write, C()) { IsEntry = true, Key = n.A[1], Receiver = recv });
                            break;
                        case Opc.LdElem when ResolveCollection(du, n.A[0]) is var (f, _, recv):
                            r.Add(new MemberAccess(f, m, n, AccessKind.Read, C()) { IsEntry = true, Key = n.A[1], Receiver = recv });
                            break;
                        case Opc.LdElemA when ResolveCollection(du, n.A[0]) is var (f, _, recv):
                        {
                            // (an element's address: written through when a store's address, else read)
                            bool written = du.UsesOf(n).Any(u => u.Op is Opc.StInd or Opc.StFld or Opc.InitObj && u.A[0] == n || u.Op is Opc.Call or Opc.NewObj);
                            r.Add(new MemberAccess(f, m, n, written ? AccessKind.Write : AccessKind.Read, C()) { IsEntry = true, Key = n.A[1], Receiver = recv, Instrumentable = false });
                            break;
                        }
                        case Opc.Call when n.X is MethodDesc callee && n.A.Length > 0 && ResolveCollection(du, n.A[0]) is var (f, _, recv)
                                && (!callee.Signature.IsStatic || callee.OwningType is MetadataType cot && cot.GetNamespace() is "System.Linq" or "System" or "System.Collections.Generic" or "System.Runtime.InteropServices"):
                        {
                            bool write = IsWrite(callee);
                            int keyAt = callee.Signature.IsStatic ? -1 : 1;
                            var key = IsKeyed(callee) && keyAt > 0 && n.A.Length > keyAt ? n.A[keyAt] : null;
                            r.Add(new MemberAccess(f, m, n, write ? AccessKind.Write : AccessKind.Read, C()) { IsEntry = true, Key = key, Receiver = recv });
                            break;
                        }
                    }
                }
            }
        }
        return r;
    }

    List<UnsureSite> BuildUnsure()
    {
        var r = new List<UnsureSite>();
        foreach (var m in ProgramMethods)
        {
            if (BodyOf(m) is not { } b) continue;
            var du = DefUseOf(m)!;
            foreach (var bl in b.Blocks)
                foreach (var n in bl.Code)
                {
                    switch (n.Op)
                    {
                        case Opc.LdFldA or Opc.LdSFldA:
                        {
                            var f = (FieldDesc)n.X!;
                            foreach (var u in du.UsesOf(n))
                            {
                                if (u.Op is Opc.LdInd or Opc.LdObj or Opc.LdFld or Opc.LdFldA or Opc.LdLen || u.Op is Opc.StInd or Opc.StFld or Opc.InitObj && u.A[0] == n && !u.A.Skip(1).Contains(n)) continue;
                                if (u.Op is Opc.Call && u.X is MethodDesc c && !c.Signature.IsStatic && u.A[0] == n && c.OwningType == f.FieldType && !u.A.Skip(1).Contains(n) && !IsProgramMethod(c)) continue;
                                var why = u.Op is Opc.Call or Opc.NewObj ? $"{MemberName(f)}: passed as a ref argument to {MethodName((MethodDesc)u.X!)}" : $"{MemberName(f)}: its address is {u.Op}'s operand";
                                r.Add(new UnsureSite(UnsureKind.Reference, m, n, why, f));
                                break;
                            }
                            break;
                        }
                        case Opc.LdElemA when ResolveCollection(du, n.A[0]) is var (f, _, _):
                            if (du.UsesOf(n).Any(u => u.Op is Opc.Call or Opc.NewObj or Opc.StElem or Opc.StFld && u.A.Skip(1).Contains(n)))
                                r.Add(new UnsureSite(UnsureKind.Reference, m, n, $"{MemberName(f)}: an element's address handed on", f));
                            break;
                        case Opc.LdFld or Opc.LdSFld when CollectionField(n) is var (f, _, _):
                            foreach (var u in du.UsesOf(n))
                            {
                                string? why = u.Op switch
                                {
                                    Opc.StFld when u.A[1] == n => "stored in " + MemberName((FieldDesc)u.X!),
                                    Opc.StSFld => "stored in " + MemberName((FieldDesc)u.X!),
                                    Opc.StElem when u.A[2] == n => "stored in an array",
                                    Opc.Ret => "returned",
                                    Opc.Call or Opc.NewObj when u.X is MethodDesc c && IsProgramMethod(c) && (u.Op == Opc.NewObj || c.Signature.IsStatic || u.A[0] != n || u.A.Skip(1).Contains(n)) => "handed to " + MethodName(c),
                                    _ => null,
                                };
                                if (why != null) { r.Add(new UnsureSite(UnsureKind.CollectionEscape, m, n, MemberName(f) + ": " + why, f)); break; }
                            }
                            break;
                        case Opc.CallI:
                            r.Add(new UnsureSite(UnsureKind.UnknownDelegate, m, n, "a function pointer called"));
                            break;
                        case Opc.Call when n.X is MethodDesc c:
                        {
                            if (c.GetName() == "Invoke" && c.OwningType.IsDelegate && !DelegateKnown(m, n.A[0]))
                                r.Add(new UnsureSite(UnsureKind.UnknownDelegate, m, n, "a delegate of " + TypeName(c.OwningType) + " invoked"));
                            else if (c.OwningType is MetadataType ct && (ct.GetNamespace().StartsWith("System.Reflection") || ct.GetName() is "Activator"
                                     || ct.GetName() is "Type" or "RuntimeType" && c.GetName() is "GetMethod" or "GetMethods" or "GetField" or "GetFields" or "GetProperty" or "GetProperties" or "GetMember" or "GetMembers" or "InvokeMember" or "GetConstructor"))
                                r.Add(new UnsureSite(UnsureKind.Reflection, m, n, "reflection: " + MethodName(c)));
                            else if (c.OwningType is MetadataType ut && ut.GetName() is "Unsafe" or "MemoryMarshal" && ut.GetNamespace().StartsWith("System.Runtime"))
                                r.Add(new UnsureSite(UnsureKind.Unsafe, m, n, "memory reinterpreted: " + MethodName(c)));
                            break;
                        }
                    }
                }
        }
        return r;
    }

    /// <summary>Whether a delegate's targets are known where it is invoked: every source is a delegate made right in
    /// this method (newobj of the delegate type with an ldftn).</summary>
    bool DelegateKnown(MethodDesc m, Node d) => DelegateTargets(m, d) != null;

    /// <summary>The methods a delegate value can run (through phis and variables), or null when it can be one made
    /// elsewhere.</summary>
    public IReadOnlyList<MethodDesc>? DelegateTargets(MethodDesc m, Node delegateValue)
    {
        var du = DefUseOf(m);
        if (du == null) return null;
        var r = new List<MethodDesc>();
        var seen = new HashSet<Node>();
        var work = new Stack<Node>();
        work.Push(delegateValue);
        while (work.Count > 0)
        {
            var n = work.Pop();
            if (!seen.Add(n)) continue;
            switch (n.Op)
            {
                case Opc.Phi: foreach (var a in n.A) work.Push(a); break;
                case Opc.VarLd:
                    if (du.AddressesOf((int)n.I).Count > 0) return null;
                    foreach (var s in du.StoresOf((int)n.I)) work.Push(s.A[0]);
                    break;
                case Opc.NewObj when n.A.Length == 2 && n.A[1].Op is Opc.LdFtn && n.A[1].X is MethodDesc t: r.Add(t); break;
                case Opc.LdNull: break;
                default: return null;
            }
        }
        return r;
    }
}
