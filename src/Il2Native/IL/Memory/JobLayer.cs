#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Memory;

/// <summary>The lowering jobs' layer over the solution's lazy memos (docs/MIDDLE-END-PLAN.md ME-C.1 part five). While a job runs on a
/// thread (Enter .. Exit, Lower/LowerJobs.cs RunJob) a memo's shared table is only read: an entry the job computes goes into the job's own
/// table, let go when the job ends. So a job sees what the freeze stage (ProgramSolution.FreezeForJobs) and the solve left, plus what it
/// computed itself from them, never what another job computed: an entry's value is what it would be if computed right after the freeze,
/// whatever ran before or beside it, and the shared tables are never written while jobs run (a Dictionary read by many threads with no
/// writer is safe). A key interned in a job is the job's own (KeyTable: ids from the frozen count up), so an entry that names one is in
/// the job's table too.</summary>
public static class JobLayer
{
    /// <summary>The running job's own tables, by the shared object they stand beside (null off a job).</summary>
    [ThreadStatic] static Dictionary<object, object>? t_own;

    /// <summary>A lowering job runs on this thread: the solution's shared memos are read, never written.</summary>
    public static bool InJob => t_own != null;

    /// <summary>Puts a layer of its own on this thread (null: none) and returns the one it had: the type sets' rounds keep one per
    /// worker for the whole solve (ProgramSolution.SolveRounds), each entry a pure function of what it reads.</summary>
    public static Dictionary<object, object>? Use(Dictionary<object, object>? own) { var was = t_own; t_own = own; return was; }

    /// <summary>A new, empty layer for <see cref="Use"/>.</summary>
    public static Dictionary<object, object> NewLayer() => new(ReferenceEqualityComparer.Instance);

    /// <summary>A job starts on this thread (its tables empty).</summary>
    public static void Enter() => t_own = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);

    /// <summary>The job on this thread ended: its tables are let go.</summary>
    public static void Exit() => t_own = null;

    /// <summary>The job's own object standing beside <paramref name="shared"/> (made on first use in the job); null off a job.</summary>
    public static T? Own<T>(object shared, Func<T> make) where T : class
    {
        if (t_own is not { } own) return null;
        if (!own.TryGetValue(shared, out var o)) own[shared] = o = make();
        return (T)o;
    }

    static Dictionary<K, V> Table<K, V>(Dictionary<K, V> shared) where K : notnull => Own(shared, () => new Dictionary<K, V>(shared.Comparer))!;

    /// <summary>The memo's entry: the shared one, else (in a job) the job's own.</summary>
    public static bool TryGet<K, V>(this Dictionary<K, V> shared, K key, out V value) where K : notnull
    {
        if (shared.TryGetValue(key, out value!)) return true;
        return t_own != null && Table(shared).TryGetValue(key, out value!);
    }

    /// <summary>The memo's entry set: in a job the job's own table, else the shared one. Returns the value.</summary>
    public static V Put<K, V>(this Dictionary<K, V> shared, K key, V value) where K : notnull
    {
        if (t_own != null) Table(shared)[key] = value;
        else shared[key] = value;
        return value;
    }

    /// <summary>The memo's entry is known (shared, or the job's own).</summary>
    public static bool Has<K, V>(this Dictionary<K, V> shared, K key) where K : notnull => shared.TryGet(key, out _);

    /// <summary>The check, in every build: a shared memo is not written in a job (a write there would be a race whose outcome depends
    /// on the workers; checked always, it is a deterministic error instead).</summary>
    public static void AssertShared(string what)
    {
        if (t_own != null) throw new InvalidOperationException($"a shared memo of the solution written in a lowering job ({what}): it belongs in the freeze stage (Memory/JobLayer.cs)");
    }
}

public sealed partial class ProgramSolution
{
    /// <summary>The freeze stage (ME-C.1 part five), after the solve and the signatures (IlCompiler.SolvePhase): what lowering's plans ask
    /// of the solution about a method other than their own is computed here, over the bodies as the solve left them, so that a job only
    /// reads it: the owners' solve and key shapes (OwnerFacts.FreezeForJobs), the borrows' slot keys and callee effects
    /// (ProgramBorrows.Freeze), the keeper analyses (Plan.FreezeForJobs), the type sets' fixed keys and reinterpretations. The rest of the
    /// solution's lazy memos a job reaches are filled in the job's own layer (JobLayer), from the same frozen inputs.</summary>
    internal void FreezeForJobs()
    {
        if (!Pipeline.Planned) return;
        // (the method facts and the return-path Mods: solved on first use, a job's first ask would write the solution's table)
        if (ReleasedSet) { SolveFacts(); SolveReturnMods(); }
        // (in every round: every plan asks the owners (Borrows), and solved on first use inside a job the solve's keys would be that job's)
        OwnerFacts.Of(this).FreezeForJobs();
        // (the type sets' fixed keys: interned here, not by the first job that asks)
        if (TypeSetsSolved) { _ = FrameKey; _ = LocalKey; FreezeAliasForJobs(); }
        // (the type sets' read side and the site tokens' state frozen: what a key holds is then a function of the frozen state, read in
        // place by any job (a token query no longer swaps the solution's store, SiteTokens.cs TokRead))
        FreezeReads();
        // (the thread escape made and frozen here, not on a job's first ask (its constructor reads every held body))
        if (Threaded) _ = ThreadEscape;
        ProgramBorrows.Of(this).Freeze();
        Plan.FreezeForJobs(this);
        // (the constructors' effects on their objects (InitStores, FrameObjects): read by the jobs, no lock)
        InitStores.FreezeForJobs(this);
        Il2Native.IL.Lower.PhaseLog.Mark("Solve: plan facts");
    }

    /// <summary>The jobs start (true): the key table is frozen (a key interned in a job is the job's own), the owners' key index made
    /// complete over it, a set pool per worker; or end (false).</summary>
    internal void Jobs(bool on)
    {
        if (on)
        {
            if (Pipeline.Planned) OwnerFacts.Of(this).IndexKeys();
            Keys.FreezeForJobs(true);
        }
        else Keys.FreezeForJobs(false);
        WorkerPools(on);
    }
}
