#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Memory;

// Immortal-instance classes: a class marked [Il2Native.Runtime.ImmortalInstances] (Boundary/Runtime.cs) whose every instance is
// immortal, a count of -1 stored before the object is published, so no retain or release changes it and nothing frees it. The marked
// classes: RuntimeType (Boundary/Type.Il2Native.cs: the one type object of an id, made by Make and ByRefOf) and DynContext
// (Boundary/DynTypes.cs: the one context object of a made instance or a generic method's record).
//
// The proof, at compile time, over every method of the solution that constructs a marked class (its summary's constructed types):
// each `newobj` of one takes one of two shapes, else the build fails naming the site:
//   (A) its one use is the argument of a call to a [MakesImmortal] method, whose own body is checked to be
//       `Mem.StoreI32(Rt.AddressOf(arg0), -1); return arg0;`;
//   (B) the -1 is stored in its own body: the first statement after the `newobj` that does anything (a call, a store, a construction)
//       is `Mem.StoreI32(Rt.AddressOf(it), -1)`, the object read straight or through the one variable it was stored in.
// A constructor of a marked class that always throws and does not leak this (below) makes no instance anyone sees: its object is
// released by the thrower like any other, and the sites that call it (reflection's rt.create_instance) need neither shape.
// Each constructor of a marked class, and each base constructor up its chain (RuntimeType : TypeInfo : Type : MemberInfo : object),
// must not leak this: this may only be the receiver of its own field loads and stores (a field's address only for a struct
// constructor or an initialization of it) and of the next base constructor.
//
// Every runtime path that makes an instance of a marked class stores the -1 before returning it:
//   - Type.Il2Native.cs's Make and ByRefOf, through Immortal (shape A); DynTypes.cs's ContextFor and ContextObject (shape B);
//   - Object.MemberwiseClone (Runtime/System/Object.Mono.cs) and RuntimeHelpers.GetUninitializedObjectInternal: .NET returns a new
//     object for both on a RuntimeType (measured), so they mark it immortal when the type's flags2 has 512 (the
//     compiler's flag of a marked class, Lower/Runtime2.cs Flags2);
//   - reflection's rt.create_instance (Lower/Activation.cs): stores the -1 after the allocation unless the constructor always throws
//     (RuntimeType's parameterless one: NotSupportedException wrapped in TargetInvocationException, as .NET);
//   - reflection's constructor thunks (Lower/ReflectionThunk.cs): store it right after their newobj (shape B, checked as any site).
// rt.create_instance stores the -1 before the constructor runs and the thunk after it: both are sound, since a -1 count ignores the
// constructor's own retains and releases of this, and the constructor publishes nothing (it does not leak this).
//
// The consumers (the proof runs for all three, and no module changes but for the two runtime
// paths above, whose -1 store is in CoreLib's IL):
//   (a) counts: no retain or release of a value that can only be an instance of a marked class:
//       ElideCounts marks the value (a phi included) and the plan's Retain/Release nodes, and lowering asks the same mark at every
//       count it makes itself (FunctionLowering CountElided, CountRetain: a result, a phi's copy, a store's, a kept-alive argument,
//       the unwind release); "// no-immortal-counts:" checks a method has none left;
//       a marked class can have no subclass (the proof fails the build naming one), or a subclass's mortal objects would read as these;
//   (b) groups: a marked class is never cycle-capable, and an edge into one makes nothing capable
//       (Groups.cs BuildGraph, as for the entry method's immortal roots);
//   (c) threads: a marked object is never a reason to share-count (Threads.cs), where the question
//       is the count of the value itself (lowering's CountFn) and never where the object is asked as a container: its fields stay as
//       they are, RuntimeType's caches are written by every thread, so their loads and stores stay locked and what they hold is shared
//       and atomically counted (t686's shared-fields check).
public static class ImmortalInstances
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_IMMORTAL_TRACE") == "1";

    /// <summary>The class is marked [ImmortalInstances] (by its definition: the attribute is matched by name, so a test may declare its own).</summary>
    public static bool Marked(TypeDesc t) => t is MetadataType { IsValueType: false } && t.GetTypeDefinition() is EcmaType et && et.HasCustomAttribute("Il2Native.Runtime", "ImmortalInstancesAttribute");

    /// <summary>The method is marked [MakesImmortal].</summary>
    public static bool MakesImmortal(MethodDesc m) => m.GetTypicalMethodDefinition() is EcmaMethod em && em.HasCustomAttribute("Il2Native.Runtime", "MakesImmortalAttribute");

    static bool IsCall(FNode n, string type, string name) => n.Op == Opc.Call && n.X is MethodDesc md && md.GetName() == name && md.OwningType is MetadataType mt && mt.GetName() == type && mt.GetNamespace() == "Il2Native.Runtime";

    /// <summary>`Mem.StoreI32(Rt.AddressOf(x), -1)` where x is the object: its node, or a read of the variable it was stored in.</summary>
    static bool StoresMinusOne(FNode n, Func<FNode, bool> isObject) =>
        IsCall(n, "Mem", "StoreI32") && n.ArgCount == 2 && n.Arg(1) is { Op: Opc.Const, I: -1 } && IsCall(n.Arg(0), "Rt", "AddressOf") && n.Arg(0).ArgCount == 1 && isObject(n.Arg(0).Arg(0));

    /// <summary>A statement that does something another thread or a later read could see (a call, a store, a construction); Rt.AddressOf, an
    /// operand of the -1 store that is a node of its own in the block, does nothing.</summary>
    static bool Acts(FNode x) => !IsCall(x, "Rt", "AddressOf") && x.Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.NewArr or Opc.StFld or Opc.StSFld or Opc.StElem or Opc.StInd or Opc.CpBlk or Opc.InitObj or Opc.InitBlk
        or Opc.Box or Opc.Throw or Opc.Ret or Opc.Rethrow or Opc.Leave or Opc.Switch or Opc.Br or Opc.BrIf;

    /// <summary>A [MakesImmortal] method's body is exactly `Mem.StoreI32(Rt.AddressOf(arg0), -1); return arg0;`. Null when so, else why not.</summary>
    internal static string? CheckMakesImmortal(FBody body)
    {
        var m = body.Method;
        if (!m.Signature.IsStatic || m.Signature.Length != 1) return "not a static method of one parameter";
        // (an unconditional branch does nothing: the import's entry block is one)
        var code = new List<FNode>();
        foreach (var b in body.Blocks) foreach (var x in b.Code) if (Acts(x) && x.Op != Opc.Br) code.Add(x);
        if (code.Count != 2 || !StoresMinusOne(code[0], x => x.Op == Opc.Arg && x.I == 0) || code[1].Op != Opc.Ret || code[1].ArgCount != 1 || code[1].Arg(0) is not { Op: Opc.Arg, I: 0 })
            return "its body is not `Mem.StoreI32(Rt.AddressOf(arg0), -1); return arg0;`" + (s_trace ? Environment.NewLine + body.Dump() : "");
        return null;
    }

    /// <summary>The constructor does not leak this (above). Null when so, else what leaks it.</summary>
    internal static string? CheckCtor(FBody body)
    {
        var uses = Uses(body);
        var selves = new List<FNode>();
        var self = new bool[body.NodeCount];
        void Selves(FNode x) { foreach (var a in x.A) if (a.Op == Opc.Arg && a.I == 0 && !self[a.Ix]) { self[a.Ix] = true; selves.Add(a); } }
        foreach (var b in body.Blocks) { foreach (var x in b.Code) Selves(x); foreach (var x in b.Phis) Selves(x); }
        foreach (var b in body.Blocks)
            foreach (var x in b.Code)
                if (x.Op == Opc.VarSt && x.ArgCount > 0 && self[x.Arg(0).Ix]) return "this is stored in a variable";
        foreach (var s in selves)
            foreach (var (u, i) in UsesOf(uses, s))
            {
                switch (u.Op)
                {
                    case Opc.LdFld when i == 0: continue;
                    case Opc.StFld when i == 0: continue;
                    case Opc.LdFldA when i == 0:
                        // (a field's address: only the receiver of a struct constructor or its initialization)
                        foreach (var (fu, fi) in UsesOf(uses, u))
                            if (!(fi == 0 && (fu.Op == Opc.InitObj || fu.Op == Opc.StInd || fu.Op == Opc.Call && fu.X is MethodDesc { IsConstructor: true } sc && sc.OwningType.IsValueType)))
                                return "the address of a field of this goes to " + fu.Op + " " + fu.X;
                        continue;
                    case Opc.Call when i == 0 && u.X is MethodDesc bc && bc.IsConstructor && !bc.Signature.IsStatic && body.Method.OwningType is DefType own && own.BaseType is { } bt && bc.OwningType == bt: continue;
                    default: return "this goes to " + u.Op + " " + u.X + " (operand " + i + ")";
                }
            }
        return null;
    }

    /// <summary>The constructor always throws (no block of its body returns).</summary>
    internal static bool AlwaysThrows(FBody body)
    {
        foreach (var b in body.Blocks) foreach (var x in b.Code) if (x.Op == Opc.Ret) return false;
        return true;
    }

    /// <summary>Each value's uses, by node index: the node and the operand index (in the blocks' order, phis before code).</summary>
    internal static List<(FNode, int)>?[] Uses(FBody body)
    {
        var r = new List<(FNode, int)>?[body.NodeCount];
        foreach (var b in body.Blocks)
        {
            foreach (var x in b.Phis) Add(x);
            foreach (var x in b.Code) Add(x);
        }
        return r;
        void Add(FNode x)
        {
            for (int i = 0, c = x.ArgCount; i < c; i++)
            {
                var a = x.Arg(i);
                if (!a.IsNull) (r[a.Ix] ??= []).Add((x, i));
            }
        }
    }

    static List<(FNode, int)> UsesOf(List<(FNode, int)>?[] uses, FNode n) => uses[n.Ix] ?? [];

    /// <summary>The shape of a `newobj` of a marked class in a body (above): null when it is (A) or (B), else why not.</summary>
    internal static string? CheckSite(FBody body, FBlock block, FNode n, List<(FNode, int)>?[] uses)
    {
        var us = UsesOf(uses, n);
        // (A)
        if (us.Count == 1 && us[0].Item2 == 0 && us[0].Item1 is var call && call.Op == Opc.Call && call.X is MethodDesc mi && MakesImmortal(mi) && call.ArgCount == 1) return null;
        // (B): the first statement after it that acts stores the -1, the object read straight or through its one variable
        var slots = new HashSet<long>();
        foreach (var (u, _) in us) if (u.Op == Opc.VarSt) slots.Add(u.I);
        bool IsObject(FNode x) => x == n || x.Op == Opc.VarLd && slots.Contains(x.I);
        // (through an unconditional branch to a block only this one enters, as an inlined call can leave the code)
        for (int i = block.Code.IndexOf(n) + 1, hops = 0; ; i++)
        {
            if (i >= block.Code.Count) return "no Mem.StoreI32(Rt.AddressOf(it), -1) follows it in its block";
            var x = block.Code[i];
            if (x.Op == Opc.VarSt && x.ArgCount > 0 && x.Arg(0) == n) continue;
            if (!Acts(x)) continue;
            if (x.Op == Opc.Br && block.Succs.Count == 1 && block.Succs[0].Preds.Count == 1 && block.Succs[0] != block && hops++ < 8) { block = block.Succs[0]; i = -1; continue; }
            return StoresMinusOne(x, IsObject) ? null : "the first statement after it is " + x.Op + " " + x.X + ", not Mem.StoreI32(Rt.AddressOf(it), -1), nor is it given to a [MakesImmortal] method";
        }
    }

    /// <summary>Consumer (a): the plan's count of each site whose value can only be an instance of an immortal-instance class (or null) is
    /// Elided: a Retain or Release of it, a load's count, a store's release of the old value when the slot holds only such instances.
    /// A retain or release of a count of -1 changes nothing, so leaving out any one of them, paired or not, lowers the same behaviour.
    /// The value's set is the type sets' exact set; a reinterpretation to a marked class is refused by the proof (above), so the set
    /// of a value typed as one holds what it can be.</summary>
    internal static void ElideCounts(PlanContext ctx, MethodPlan plan)
    {
        var sol = ctx.Solution;
        if (sol.ImmortalInstanceTypes.Count == 0) return;
        var imm = sol.ImmortalInstanceTypes;
        bool Only(IEnumerable<TypeDesc>? set) { if (set == null) return false; bool any = false; foreach (var t in set) { if (!imm.Contains(t)) return false; any = true; } return any; }
        bool Value(FNode v) => v.Kind == VK.Ref && Only(sol.ExactTypes(ctx.Method, v));
        int elided = 0;
        foreach (var b in ctx.Body.Blocks)
            foreach (var n in b.PhisThenCode())
            {
                bool e = n.Op switch
                {
                    Opc.Retain or Opc.Release => n.ArgCount > 0 && Value(n.A[0]),
                    Opc.StFld or Opc.StSFld => n.X is FieldDesc f && Kinds.Of(f.FieldType) == VK.Ref && Only(sol.FieldHolds(f)),
                    Opc.StElem => n.ArgCount > 0 && n.A[0].Type is ArrayType { IsSzArray: true } at && Kinds.Of(at.ElementType) == VK.Ref && Only(sol.ElementsHold(at.ElementType)),
                    _ => n.Kind == VK.Ref && Value(n),
                };
                if (!e) continue;
                plan.Counts[n] = CountKind.Elided;
                elided++;
            }
        if (elided > 0) Trace(ctx.Method + ": " + elided + " count sites elided");
    }

    internal static void Trace(string s) { if (s_trace) Console.Error.WriteLine("immortal-instances: " + s); }
}

public sealed partial class ProgramSolution
{
    HashSet<TypeDesc>? _immortalInstanceTypes;

    /// <summary>MemoryMarshal.GetArrayDataReference&lt;T&gt;(T[]) instantiated over the class.</summary>
    static bool IsArrayDataReference(MethodDesc m, TypeDesc t) => m.GetName() == "GetArrayDataReference" && m.Instantiation.Length == 1 && m.Instantiation[0] == t
        && m.Signature.Length == 1 && m.Signature[0].IsSzArray && m.OwningType is MetadataType o && o.GetName() == "MemoryMarshal" && o.GetNamespace() == "System.Runtime.InteropServices";

    /// <summary>A body as the solve imported it (the specialised flat body: its node ids are the type sets'), else the kept raw body.</summary>
    FBody? ProofBody(MethodDesc m) => FlatBody(m) ?? ImportBody(m);

    /// <summary>Every instance of the class is immortal (a marked class, proven: Memory/ImmortalInstances.cs). The first ask runs the
    /// proof, which fails the build at a site of the wrong shape.</summary>
    public bool IsImmortalInstanceType(TypeDesc t) => ImmortalInstanceTypes.Contains(t);

    /// <summary>An object of the class made by reflection (Lower/Activation.cs) with this constructor must be made immortal: the class is an
    /// immortal-instance one and the constructor can return (one that always throws publishes nothing, and its object is released).</summary>
    public bool ActivationMakesImmortal(TypeDesc t, MethodDesc ctor) =>
        IsImmortalInstanceType(t) && !(ProofBody(ctor) is { } b && ImmortalInstances.AlwaysThrows(b));

    /// <summary>The marked classes the program constructs, proven (Memory/ImmortalInstances.cs).</summary>
    public IReadOnlyCollection<TypeDesc> ImmortalInstanceTypes
    {
        get
        {
            if (_immortalInstanceTypes != null) return _immortalInstanceTypes;
            var r = new HashSet<TypeDesc>();
            _immortalInstanceTypes = r;
            var errors = new List<string>();
            var checkedCtors = new HashSet<MethodDesc>();
            var checkedMakers = new HashSet<MethodDesc>();
            void CheckCtorChain(MethodDesc ctor)
            {
                for (var c = ctor; c != null && checkedCtors.Add(c);)
                {
                    if (ProofBody(c) is not { } cb) break;
                    if (ImmortalInstances.CheckCtor(cb) is { } why) errors.Add("[ImmortalInstances] " + c.OwningType + ": its constructor " + c + " leaks this: " + why);
                    // (the base constructor it calls)
                    MethodDesc? baseCtor = null;
                    foreach (var b in cb.Blocks)
                    {
                        foreach (var x in b.Code)
                            if (x.X is MethodDesc xm && xm.IsConstructor && !xm.Signature.IsStatic && c.OwningType is DefType own && own.BaseType is { } bt && xm.OwningType == bt) { baseCtor = xm; break; }
                        if (baseCtor != null) break;
                    }
                    c = baseCtor;
                }
            }
            // (a subclass of a marked class: Marked asks for the exact class and the proof below checks only marked classes' constructions,
            // so a subclass's objects would be mortal while the type sets' cone of the marked class ("unknown RuntimeType") reads as immortal.
            // The build fails naming it: any class the program constructs, or has a method of, whose base chain holds a marked class.
            var subclasses = new SortedSet<string>(StringComparer.Ordinal);
            // (each type looked at once: the methods share their owning types, and Marked reads the metadata's attributes)
            var noted = new HashSet<TypeDesc>();
            void NoteSubclass(TypeDesc? t)
            {
                if (t is not DefType d || !noted.Add(d) || ImmortalInstances.Marked(d)) return;
                for (var bt = d.BaseType; bt != null; bt = bt.BaseType)
                    if (ImmortalInstances.Marked(bt)) { subclasses.Add("[ImmortalInstances] " + d + " derives from the marked class " + bt + ": a marked class can have no subclass"); return; }
            }
            foreach (var m in Methods.Items)
            {
                NoteSubclass(m.OwningType);
                if (_summaries.TryGetValue(m, out var su0) && su0 != null) foreach (var t in su0.Constructs) NoteSubclass(t);
            }
            errors.AddRange(subclasses);
            foreach (var m in Methods.Items)
            {
                if (!_summaries.TryGetValue(m, out var su) || su == null || !su.Constructs.Any(ImmortalInstances.Marked)) continue;
                if (ProofBody(m) is not { } body)
                {
                    // (a method with no IL of its own: a reflection thunk, whose constructions are checked where they are emitted)
                    if (IsReflectionThunk(m)) continue;
                    errors.Add("[ImmortalInstances] " + m + " constructs a marked class and has no body to check");
                    continue;
                }
                List<(FNode, int)>?[]? uses = null;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        if (n.Op != Opc.NewObj || n.X is not MethodDesc ctor || !ImmortalInstances.Marked(ctor.OwningType)) continue;
                        var t = ctor.OwningType;
                        r.Add(t);
                        CheckCtorChain(ctor);
                        if (ProofBody(ctor) is { } ctorBody && ImmortalInstances.AlwaysThrows(ctorBody)) { ImmortalInstances.Trace(m + ": " + t + " by a constructor that always throws"); continue; }
                        uses ??= ImmortalInstances.Uses(body);
                        if (ImmortalInstances.CheckSite(body, b, n, uses) is { } why) { errors.Add("[ImmortalInstances] " + m + " makes a " + t + " that is not made immortal: " + why); continue; }
                        // (shape A's method, checked once)
                        foreach (var (u, _) in uses[n.Ix] ?? [])
                            if (u.Op == Opc.Call && u.X is MethodDesc mi && ImmortalInstances.MakesImmortal(mi) && checkedMakers.Add(mi)
                                && (ProofBody(mi) is not { } mb ? "no body" : ImmortalInstances.CheckMakesImmortal(mb)) is { } bad)
                                errors.Add("[ImmortalInstances] " + mi + " is marked [MakesImmortal]: " + bad);
                        ImmortalInstances.Trace(m + ": " + t + " made immortal");
                    }
            }
            // (a reinterpretation to a marked class: Unsafe.As<T>(o), As<TFrom, TTo>(ref) or AsRef<T> whose T is one. The type sets give
            // As<T>'s result its argument's set (TypeSets.cs, Unsafe.As in Compute) but filter a parameter's set and a key's read by the static
            // type (Opc.Arg there), so a RuntimeType parameter fed one could read as {RuntimeType} while it holds a mortal object: refused unless the
            // argument's own exact set holds only immortal-instance classes. condition 1, its first option)
            if (r.Count > 0)
                foreach (var m in Methods.Items)
                {
                    if (!_summaries.TryGetValue(m, out var su) || su == null || !su.Aliased.Any(ImmortalInstances.Marked) || ProofBody(m) is not { } body) continue;
                    foreach (var b in body.Blocks)
                        foreach (var n in b.Code)
                        {
                            if (n.Op != Opc.Call || n.X is not MethodDesc cm || cm.OwningType is not MetadataType ut || ut.GetName() != "Unsafe" || cm.GetName() is not ("As" or "AsRef") || cm.Instantiation.Length == 0) continue;
                            var target = cm.Instantiation[^1];
                            if (!ImmortalInstances.Marked(target)) continue;
                            if (cm.GetName() == "As" && cm.Instantiation.Length == 1 && n.ArgCount == 1 && ExactTypesById(m, n.Arg(0).Id) is { } ex && ex.Any() && ex.All(r.Contains)) continue;
                            // MemoryMarshal.GetArrayDataReference<T>(T[]): As<byte, T> of the array's data is a ref to the elements of a T[], and a
                            // marked class has no subclass (above), so each element is a T or null: the ref reads only objects of the marked class itself,
                            // each made immortal where it is made. List<RuntimeType>.ToArray and its kin copy through it.
                            if (IsArrayDataReference(m, target) && cm.GetName() == "As" && cm.Instantiation.Length == 2 && cm.Instantiation[0].IsWellKnownType(WellKnownType.Byte)) continue;
                            errors.Add("[ImmortalInstances] " + m + " reinterprets a value as " + target + " (" + cm + "): the type sets cannot tell it is an immortal instance");
                        }
                }
            // (a marked class's every constructor, whoever calls it: reflection's thunks call them too)
            foreach (var t in r.ToList())
                foreach (var c in ((DefType)t).GetMethods())
                    if (c.IsConstructor && !c.Signature.IsStatic) CheckCtorChain(c);
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors.Distinct()));
            return r;
        }
    }
}
