#nullable enable
using System;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>Which parts of the memory model's per-method phase run (3.8's switches). The planner is
/// the default; IL2NATIVE_MEM_NAIVE=1 selects the naive plan (Ir/Ownership.cs), the baseline the removal share is measured
/// against. IL2NATIVE_MEM_PLAN=1 is still accepted and is a no-op.</summary>
public static class Pipeline
{
    public static readonly bool Naive = Environment.GetEnvironmentVariable("IL2NATIVE_MEM_NAIVE") == "1";
    /// <summary>Plan.Build (and Signatures.Compute after the solve) replace Ownership.Run. On unless IL2NATIVE_MEM_NAIVE=1.</summary>
    public static readonly bool Planned = !Naive;
    /// <summary>The pairing verifier: always in a Debug build of the compiler, else with IL2NATIVE_VERIFY=1.</summary>
    public static readonly bool Verify = Planned && (Environment.GetEnvironmentVariable("IL2NATIVE_VERIFY") == "1" || IsDebugBuild);
#if DEBUG
    const bool IsDebugBuild = true;
#else
    const bool IsDebugBuild = false;
#endif
}

/// <summary>What every per-method pass reads: the method, its body, the program's solution, and the entry being
/// planned (the method's own function, or an owned or lend variant).</summary>
public sealed class PlanContext
{
    public readonly MethodDesc Method;
    public readonly FBody Body;
    public readonly ProgramSolution Solution;
    public readonly Variant Entry;

    public PlanContext(MethodDesc method, FBody body, ProgramSolution solution, Variant entry)
    {
        Method = method; Body = body; Solution = solution; Entry = entry;
    }

    /// <summary>The method's local summary (null for a method outside the solution: a late import).</summary>
    public MethodSummary? Summary => Solution.Summary(Method);
    /// <summary>The method's solved facts (the top for a method outside the solution).</summary>
    public MethodFacts Facts => Solution.Facts(Method);
    /// <summary>The program can start a thread (a reachable Rt.SpawnCore): counts and accesses may need atomics.</summary>
    public bool Threaded => Solution.Threaded;
    /// <summary>This round's module is the one encoded (IlCompiler.Compile's rounds; true without rounds). Only the
    /// encoded round's plans reach the output, so a pass whose result no round fact depends on (Inline, and the
    /// planner's own tables) may run only here: earlier rounds lower the naive plan. A pass that feeds the round
    /// facts must not be gated.</summary>
    public bool FinalRound { get; init; } = true;
    /// <summary>The plan's values (OwnerFacts.Body), made on first ask: the plan's own, not a table shared between jobs.</summary>
    internal object? Owners;
    /// <summary>The plan is an inliner prototype's (Ir/Inline.cs MakeProto): only its ownership facts (Own) and the variants its calls
    /// take (Callees) are read, by the callers it is spliced into (Inline.SourceFactOf: a Guaranteed fact with a Val or Static root), and
    /// its count nodes are stripped at once. So Plan.Build stops once the kinds are final (after the arm counts: no later step changes a
    /// kind of a node of the body) and leaves the body as the whole plan leaves it after that strip (the take windows made, the edges
    /// split; no count, keeper or reload node, no Moves bit).</summary>
    public bool OwnOnly { get; init; }
}

/// <summary>One inlining step's result (Ir/Inline.cs): the call that was replaced and the blocks the callee's body
/// became in the caller, for Canon's local re-canonicalization.</summary>
public sealed record InlineSite(FNode Call, MethodDesc Callee, FBlock First, FBlock Last);
