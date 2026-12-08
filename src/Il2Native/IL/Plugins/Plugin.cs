#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using Mem = Il2Native.IL.Memory;

namespace Il2Native.IL.Plugins;

// The plugin pass interface, version 8 (SPEC 12.1): the IL front end's IR and type model. Version 7
// and earlier were the operation-tree front end's (src/Il2Native/Plugins.cs, in Roslyn's terms); version 8 is in the
// terms of IL: methods, fields and types of the type system (Internal.TypeSystem), the SSA IR (Il2Native.IL.Ir), and
// every operation mapped back to its IL offset, member and source position (the portable PDB).

/// <summary>A whole-program pass (SPEC 12.1). It runs once per build, after the whole-program analyses (reach, the
/// solve: call graph with devirtualized targets, type sets, ownership facts) and before the program is planned,
/// specialized, optimized and lowered. What it registers (hooks, sources, clones, sections) is part of the one compile
/// that follows: every analysis of that compile sees the hooks as calls like any other.</summary>
public interface IPlugin
{
    /// <summary>The plugin interface version the plugin was written against: 8 (<see cref="PluginContext.InterfaceVersion"/>).</summary>
    int InterfaceVersion { get; }
    string Name { get; }
    void Run(PluginContext context);
}

public enum AccessKind { Read, Write }

/// <summary>A branch an operation runs under: <see cref="Test"/> (a BrIf's condition) evaluated to
/// <see cref="WhenTrue"/>; for a switch, Test is the switch's value and <see cref="Case"/> the case taken (-1: the
/// default).</summary>
public sealed record BranchCondition(Node Branch, Node Test, bool WhenTrue, int Case = -2)
{
    public bool IsSwitch => Case != -2;
}

/// <summary>A read or a write of a field in a reachable method of the program (<see cref="PluginContext.ProgramModules"/>),
/// or of an entry of the collection a field holds (<see cref="IsEntry"/>).</summary>
public sealed record MemberAccess(FieldDesc Member, MethodDesc Method, Node Operation, AccessKind Kind, IReadOnlyList<BranchCondition> Conditions)
{
    /// <summary>Whether a hook (InstrumentWrite, InstrumentEntryWrite) can run at it: always for a field's own write
    /// (stfld, stsfld); for an entry access, when the collection's receiver is known at the call.</summary>
    public bool Instrumentable { get; init; } = true;
    /// <summary>An access to the entries of the collection the member holds: an element of an array stored or loaded
    /// (stelem, ldelem), a library method that changes it (set_Item, Add, Remove, Clear, Insert, Sort...: a write) or
    /// reads it (get_Item, TryGetValue, ContainsKey, Count, GetEnumerator...: a read). Operation is the call or the
    /// element operation; its collection operand is a load of the member.</summary>
    public bool IsEntry { get; init; }
    /// <summary>For an entry access, the entry it names (the index or key operand), or null when it names none.</summary>
    public Node? Key { get; init; }
    /// <summary>The object whose field holds the collection (the load's receiver), or null for a static field.</summary>
    public Node? Receiver { get; init; }
}

/// <summary>A call of <see cref="Callee"/> at <see cref="Call"/> in <see cref="Caller"/>, with the conditions it runs
/// under there. A virtual or interface call is a call site of every target the solve found for it.</summary>
public sealed record CallSite(MethodDesc Caller, MethodDesc Callee, Node Call, IReadOnlyList<BranchCondition> Conditions);

public enum PathStart
{
    /// <summary>A method no program code calls: the entry, an export, a static constructor, a method the library calls.</summary>
    Entry,
    /// <summary>A method reached as a delegate's or function pointer's target: who invokes it is not followed.</summary>
    Delegate,
    /// <summary>A method already on the path (recursion).</summary>
    Recursion,
    /// <summary>Cut at the depth or the number of paths asked for.</summary>
    Cut,
}

/// <summary>One way control reaches an operation: the calls from <see cref="Root"/>, outermost first, and every
/// condition along it, outermost first. The operation runs on this path only when all of them hold.</summary>
public sealed record ConditionPath(MethodDesc Root, PathStart Start, IReadOnlyList<CallSite> Calls, IReadOnlyList<BranchCondition> Conditions);

public enum UnsureKind
{
    /// <summary>A delegate or function pointer invoked whose target is not known there.</summary>
    UnknownDelegate,
    /// <summary>Reflection: a member reached by name, a method invoked, an object made from a type value.</summary>
    Reflection,
    /// <summary>A member's (or an element's) address taken and handed on: read or written where no hook follows.</summary>
    Reference,
    /// <summary>A collection a member holds leaves where its entries are followed: handed to the program's own method,
    /// stored elsewhere, returned.</summary>
    CollectionEscape,
    /// <summary>Memory reinterpreted (Unsafe, MemoryMarshal, pointers).</summary>
    Unsafe,
}

/// <summary>A spot the analyses cannot be sure about: a plugin that must see every read and write treats what it
/// touches as unknown.</summary>
public sealed record UnsureSite(UnsureKind Kind, MethodDesc Method, Node Operation, string Reason, FieldDesc? Member = null);

/// <summary>A source position from the portable PDB (lines and columns from 1).</summary>
public sealed record SourcePosition(string File, int Line, int Column, int EndLine, int EndColumn)
{
    public override string ToString() => $"{File}({Line},{Column})";
}

public enum PluginSeverity { Info, Warning, Error }

/// <summary>A plugin's diagnostic. An error fails the build after every plugin has run.</summary>
public sealed record PluginDiagnostic(PluginSeverity Severity, string Id, string Message, MethodDesc? Method = null, Node? At = null)
{
    public SourcePosition? Position { get; init; }
    public override string ToString() => $"{(Position != null ? Position + ": " : "")}{Severity.ToString().ToLowerInvariant()} {Id}: {Message}";
}

public enum InstrumentPoint { Before, After }

/// <summary>A loop-carried SSA value updated by a fixed rule once per iteration of <see cref="Loop"/>:
/// v' = Factor·v + Step (Factor null: 1; Step null: 0), with Factor and Step loop-invariant, so v after n iterations has
/// a closed form (<see cref="Formula"/>).</summary>
public sealed record LoopRule(Node Value, Loop Loop, UpdateKind Kind, Node? Factor, Node? Step, int StepSign, string Formula);

public enum UpdateKind { Add, Multiply, Affine }

/// <summary>Whether a value can be seen by another thread, and whether it can depend on how threads interleave (SPEC 6,
/// 8): the answers of the compile's thread escape analysis (Memory/Threads.cs, ThreadEscape), which decides the same
/// things for lowering (atomic counts, locked slots). A program that starts no thread has neither.
/// IL2NATIVE_NO_PLUGIN_THREAD_ESCAPE=1: the conservative answers of interface version 8's first release (statics and
/// what can reach them are shared, and every load of memory depends on scheduling).</summary>
public sealed class ThreadInfo
{
    readonly bool _conservative;
    readonly PluginContext _c;
    internal ThreadInfo(PluginContext c) { _c = c; _conservative = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PLUGIN_THREAD_ESCAPE") == "1"; }
    /// <summary>The program can start a thread (Rt.SpawnCore is reached).</summary>
    public bool Threaded => _c.Solution.Threaded;
    Mem.ThreadEscape Escape => _c.Solution.ThreadEscape;

    /// <summary>Whether the object a value names can be reached by another thread.</summary>
    public bool MayEscape(MethodDesc m, Node value)
    {
        if (!Threaded || value.Kind != VK.Ref) return false;
        if (_conservative) return !(value.Op == Opc.NewObj && _c.IsOwned(m, value));
        if (value.Op == Opc.LdNull) return false;
        return Escape.OfNode(m, value) != Mem.ThreadClass.Local;
    }

    /// <summary>Whether a static can be read or stored by code a worker thread runs.</summary>
    public bool WorkerTouches(FieldDesc staticField) => Threaded && staticField.IsStatic && !staticField.IsThreadStatic && (_conservative || Escape.WorkerStatic(staticField));

    /// <summary>Whether a worker thread may run the method (always, when the analysis could not tell).</summary>
    public bool WorkerRuns(MethodDesc m) => Threaded && (_conservative || Escape.All || Escape.WorkerRuns(m));

    /// <summary>Whether the value can depend on scheduling: it is computed from a load of a place another thread can
    /// write (a static a worker touches, a field or element of an object another thread can reach, memory through a
    /// pointer), or from a call's result.</summary>
    public bool IsSchedulingDependent(MethodDesc m, Node value)
    {
        if (!Threaded) return false;
        var du = _conservative ? null : _c.DefUseOf(m);
        var seen = new HashSet<Node>();
        var work = new Stack<Node>();
        work.Push(value);
        while (work.Count > 0)
        {
            var n = work.Pop();
            if (!seen.Add(n)) continue;
            switch (n.Op)
            {
                case Opc.LdSFld when n.X is FieldDesc sf && !sf.IsInitOnly && WorkerTouches(sf): return true;
                case Opc.LdSFld: break;
                case Opc.LdFld when n.X is FieldDesc f && !f.IsInitOnly && (n.A.Length == 0 || n.A[0].Kind == VK.Ptr || n.A[0].Kind == VK.Ref && MayEscape(m, n.A[0])): return true;
                case Opc.LdFld: foreach (var a in n.A) work.Push(a); break;
                case Opc.LdElem when !_conservative && n.A.Length > 0 && n.A[0].Kind == VK.Ref && !MayEscape(m, n.A[0]): foreach (var a in n.A) work.Push(a); break;
                case Opc.VarLd when du != null && du.AddressesOf((int)n.I).Count == 0:
                    foreach (var st in du.StoresOf((int)n.I)) work.Push(st.A[0]);
                    break;
                case Opc.LdElem or Opc.LdInd or Opc.LdObj or Opc.VarLd or Opc.Call: return true;
                default: foreach (var a in n.A) work.Push(a); break;
            }
        }
        return false;
    }
}
