#nullable enable
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>What the constant propagation (Sccp.cs) proved about one method's IL, for its import: the conditional
/// branches and switches that always go one way (by the IL start of their block: the block the branch goes to), and the
/// static calls that are pure under their constant arguments (by the call's IL offset: their value, or none for a void
/// call). The importer builds only the code these leave reachable, so nothing behind a branch never taken is reached.</summary>
public sealed class ImportFacts
{
    public readonly Dictionary<int, int> BranchTo = new();
    /// <summary>A BranchTo target meaning no way at all: the branch's condition is Top (the dataflow engine has no value for
    /// it yet: an argument no call gave, a return not yet known), so neither arm can run yet; the block ends in a trap.
    /// Only the engine makes it: at its fixed point a
    /// condition is Top only where the code before it never completes (a call that never returns, a load from no object),
    /// so the trap is never reached.</summary>
    public const int NoWay = -1;
    public readonly Dictionary<int, (VK Kind, long Value)> Calls = new();
    /// <summary>The calls whose value is a known object (by IL offset): a TypeDesc (that type's Type object, typeof) or a
    /// string (the literal); the call goes, its receiver being known not null and the call without effect.</summary>
    public readonly Dictionary<int, object> Objects = new();
    /// <summary>The format calls the format lowering may take (Importer.IsFormatCall), by IL offset: each object argument's
    /// value where one has an exact type (the argument after the format is index 0).</summary>
    public readonly Dictionary<int, Il2Native.IL.Reach.Val[]> FormatArgs = new();
    /// <summary>The castclass and isinst instructions (by IL offset) whose operand the whole program's facts show to be of
    /// the target type or null (the dataflow engine only): the cast is its operand, no test.</summary>
    public readonly HashSet<int> Casts = new();
    /// <summary>Each virtual or interface call that can run, with its arguments' values (the dataflow engine only, for the
    /// arguments a dispatch passes on: Reach/Dataflow/TypeSets.cs DispatchFacts). Not a decision: the importer does not read
    /// it, and it does not count in IsEmpty.</summary>
    public readonly List<(MethodDesc Slot, Il2Native.IL.Reach.Val[] Args)> Sites = new();
    /// <summary>Each direct call of a primitive's instance method that can run, with the value behind its receiver (the
    /// engine only: Sccp.IsPrimitiveMethod, DispatchFacts). Not a decision either.</summary>
    public readonly List<(MethodDesc Method, Il2Native.IL.Reach.Val Value)> Receivers = new();
    /// <summary>The virtual and interface calls (by IL offset) whose receiver is null or an object of one exact class (the dataflow
    /// engine only, Reach/ProgramFacts.cs Devirtualize): the importer makes each a direct call of that class's implementation.</summary>
    public readonly Dictionary<int, MethodDesc> Devirt = new();
    /// <summary>The import with these facts folds the call node (Importer's Call: a known object, or a static call's constant or nothing):
    /// no call is left of it. The one rule both the import (its order: before the format lowering and Devirt) and the engine's evaluation
    /// of a kept raw body (Reach/Dataflow/Skeleton.cs) follow. A constrained call folds too (a raw node does not say it was one): its value
    /// is the raw node's, the call the constraint resolved.</summary>
    public bool Folds<T>(T n) where T : IIrNode<T> => n.ILOffset >= 0 && n.X is MethodDesc m && (Objects.ContainsKey(n.ILOffset) || m.Signature.IsStatic && Calls.ContainsKey(n.ILOffset));
    public bool IsEmpty => BranchTo.Count == 0 && Calls.Count == 0 && Objects.Count == 0 && FormatArgs.Count == 0 && Casts.Count == 0 && Devirt.Count == 0;
}
