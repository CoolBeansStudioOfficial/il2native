#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Internal.TypeSystem;

// Values through dispatch, inside the whole-program fixed point (piece values). NativeAOT's
// scanner and ILLink pass a virtual call's arguments on to every implementation the call can reach; il2native's rounds did not
// (a dispatched method's arguments were unknown), which kept every value a virtual call carries out of the facts: the 42 of
// Console.WriteLine(42) reaches TextWriter.Write(int) through TextWriter.WriteLine(int)'s dispatch, and int.ToString then
// keeps the culture's negative sign for a negative number it never sees (design 1.2).
//
// The cells:
// - ('s', slot, i): the meet of argument i (1..n, after the receiver) over every virtual or interface call of the slot that
//   can run (ImportFacts.Sites, recorded by Sccp.Facts in the engine);
// - ('v', slot): Bottom once anything dispatches the slot with arguments the cells do not hold: a ldvirtftn (a delegate over
//   the slot), a call of the slot whose values were not recorded, or generated code that calls the slot (lowering's
//   requests: piece needs contributes it). Top: every dispatch of the slot is a recorded call.
// The slot's node (MethodSource.Slot, core's file) gives each implementation the 's' cells as its arguments while 'v' is
// Top, and Bottom once it is Bottom (as before). Monotone: a cell only descends, and 'v' only goes to Bottom, which only
// weakens the implementations' arguments.
namespace Il2Native.IL.Reach.Dataflow;

public static class DispatchFacts
{
    /// <summary>IL2NATIVE_NO_DISPATCH_FACTS=1: a dispatched method's arguments are unknown, as in the rounds.</summary>
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_DISPATCH_FACTS") == "1";
    /// <summary>IL2NATIVE_DISPATCH_FACTS_BREAK=1 (test switch, the rule broken): a ldvirtftn of a slot does not make its
    /// arguments unknown, so its implementations get the recorded calls' arguments alone.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_DISPATCH_FACTS_BREAK") == "1";
    public static bool NoImplReceivers = Environment.GetEnvironmentVariable("IL2NATIVE_NO_IMPL_RECEIVERS") == "1";

    /// <summary>Set by MethodSource when it contributes the dispatch facts (core-dispatch.patch): until then no source
    /// contributes the receiver cells ('a', m, -1), so Sccp does not read them.</summary>
    public static volatile bool Wired;

    /// <summary>A method reached other than by a call an import recorded (MethodSource.Unknown, reflection's ways in): for a
    /// primitive's method, the value behind its receiver is unknown too.</summary>
    public static void UnknownReceiver(MethodDesc m, IDepSink sink)
    {
        if (Sccp.IsPrimitiveMethod(m)) sink.Contribute(new Cell('a', m, -1), Val.Bottom);
    }

    /// <summary>The slot's argument i over the calls that dispatch it.</summary>
    public static Cell Arg(MethodDesc slot, int i) => new('s', slot, i);
    /// <summary>Bottom: something dispatches the slot with arguments its 's' cells do not hold.</summary>
    public static Cell Unknown(MethodDesc slot) => new('v', slot);

    /// <summary>A method's dispatches, as contributions (MethodSource.Method calls it with the import's facts): each
    /// recorded call's arguments into the slot's cells; Unknown for a slot this body also dispatches otherwise (a
    /// ldvirtftn, or more calls of it than were recorded). A primitive's receiver comes only from this processing's final
    /// body: each recorded receiver is contributed, and a call with none recorded is unknown only if the final body makes it
    /// in code that runs (executable: MethodSource.ExecutableCalls; null, no final body, so every call counts). A call
    /// in a block that does not run yet contributes nothing, so its later receiver never rises from Bottom
    /// (test 779).</summary>
    public static void Contribute(MethodSummary s, ImportFacts? f, IDepSink sink, Func<MethodDesc, bool>? executable = null)
    {
        var recorded = new Dictionary<MethodDesc, int>();
        if (!Off && f != null)
            foreach (var (slot, args) in f.Sites)
            {
                recorded[slot] = recorded.GetValueOrDefault(slot) + 1;
                for (int i = 1; i < args.Length; i++) sink.Contribute(Arg(slot, i), args[i]);
            }
        // (the values behind primitive receivers: Sccp.IsPrimitiveMethod; every direct call of one is recorded, Bottom when unknown)
        var withReceiver = new HashSet<MethodDesc>();
        if (!Off && f != null) foreach (var (pm, v) in f.Receivers)
        {
            withReceiver.Add(pm);
            sink.Contribute(new Cell('a', pm, -1), v);
            if (Sccp.Trace) Console.Error.WriteLine($"values: {pm} receiver in {s.Method}: {v}");
        }
        // (a primitive's method this body calls in code that runs with no receiver recorded, or takes the address of: unknown)
        foreach (var c in s.Calls) if (!withReceiver.Contains(c) && (executable == null || executable(c))) UnknownReceiver(c, sink);
        foreach (var c in s.FunctionPointers) UnknownReceiver(c, sink);
        var calls = new Dictionary<MethodDesc, int>();
        foreach (var (slot, _, node) in s.SlotCalls)
        {
            if (node < 0 && s_break) continue;
            if (node < 0) { sink.Contribute(Unknown(slot), Val.Bottom); if (Sccp.Trace) Console.Error.WriteLine($"values: {slot} dispatched unknown by a ldvirtftn in {s.Method}"); continue; }   // (a ldvirtftn)
            calls[slot] = calls.GetValueOrDefault(slot) + 1;
        }
        foreach (var (slot, n) in calls)
            if (n > recorded.GetValueOrDefault(slot))
            {
                sink.Contribute(Unknown(slot), Val.Bottom);
                if (Sccp.Trace) Console.Error.WriteLine($"values: {slot} dispatched unknown in {s.Method} ({n} calls, {recorded.GetValueOrDefault(slot)} recorded)");
            }
    }

    /// <summary>The arguments an implementation of a dispatched slot gets (MethodSource.Slot calls it for each one): the
    /// slot's cells while every dispatch of it is a recorded call, else unknown. The receiver is an object (a value type's
    /// method on its box: the box's data, not known). Returns false when the arguments are unknown (the caller then
    /// contributes them as for any method reached other than by a call it saw).
    /// <para>The receiver is an object of the constructed type <paramref name="on"/> the slot resolved to the implementation on: each
    /// such type contributes itself exactly, so an implementation that one constructed type alone inherits (TextWriter.WriteLine(int),
    /// which the console's writer inherits and the synchronized and null writers override) knows its receiver's exact type,
    /// and its own dispatches on 'this' devirtualize (ProgramFacts.Devirtualize). Two types meet to "not null". Monotone: the
    /// constructed types only grow, so the receiver only descends. Not for a canonical type or shared code (its exact type is
    /// the instantiation's, which the shared body does not know). IL2NATIVE_NO_IMPL_RECEIVERS=1: "not null", as before.</para></summary>
    public static bool Arguments(MethodDesc slot, MethodDesc impl, TypeDesc on, IFactView facts, IDepSink sink)
    {
        if (Off || slot.HasInstantiation || facts.Value(Unknown(slot)).State == Val.S.Bottom) return false;
        int n = impl.Signature.Length;
        if (n != slot.Signature.Length || impl.Signature.IsStatic) return false;
        sink.Contribute(new Cell('a', impl, 0), impl.OwningType.IsValueType ? Val.Bottom
            : !NoImplReceivers && on is DefType { IsValueType: false } && !IsCanonical(on) && !IsCanonical(impl.OwningType) && !on.ContainsSignatureVariables() ? Val.Exact(on) : Val.NonNull);
        if (impl.OwningType.IsValueType) sink.Contribute(new Cell('a', impl, -1), Val.Bottom);   // (a box's data)
        for (int i = 1; i <= n; i++) sink.Contribute(new Cell('a', impl, i), Declared(facts.Value(Arg(slot, i)), impl.Signature[i - 1]));
        if (Il2Native.IL.Reach.Sccp.Trace) Console.Error.WriteLine($"values: {impl} gets {slot}'s dispatch arguments");
        return true;
    }

    /// <summary>A value as a parameter of this declared type holds it: a canonical form, or a type over one, filters as
    /// object (never exact, never narrower); a known object becomes "not null".</summary>
    public static Val Declared(Val v, TypeDesc declared)
    {
        if (v.Type == null || !IsCanonical(declared)) return v;
        return v.State == Val.S.Bottom ? Val.Bottom : Val.NonNull;
    }

    internal static bool IsCanonical(TypeDesc t) => t.IsCanonicalSubtype(CanonicalFormKind.Any);   // (true of __Canon and __UniversalCanon themselves)
}
