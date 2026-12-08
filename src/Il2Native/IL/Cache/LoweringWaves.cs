#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.Wasm;

namespace Il2Native.IL.Cache;

// PIECE 5'S FILE (impl-1-parallel). docs/design/SHIFT-1.md 3.4: parallel lowering waves. Nothing in the compile calls it
// until shift 6's single lowering routes ISymbols (design-lead-1, shift-1-parallel 20261206-023308).

/// <summary>Lowers one wave (the lowering queue's current content) on an executor and applies it so that the module is
/// the serial loop's: each method is lowered with its own buffering <see cref="SymbolLog"/>, then, on the calling thread
/// and in queue order, each log is applied to the method's real symbols and its body patched.
/// <para>Shared reads during lowering (3.4 (c): shift 4's canon sets): the caller passes a <see cref="Guard"/>; the
/// driver compares its counts before and after the wave. If they grew, a read in the wave may have seen less than the
/// serial loop would have, and the result says so (<see cref="Result.Grew"/>): the caller restores its snapshot and lowers
/// that pass serially (the module changes the wave made are the caller's to discard, with the pass). Every such case
/// is counted in <see cref="Stats"/>; in dataflow mode it should never happen.</para></summary>
internal static class LoweringWaves
{
    /// <summary>The counts of the sets lowering may both read and add to, taken before and after a wave (e.g. shift 4's
    /// Known, FatSigCount, RdOwnerCount). Equal counts mean every read saw a complete set.</summary>
    internal sealed class Guard(Func<long[]> counts)
    {
        public long[] Counts() => counts();
    }

    /// <summary>A compile's wave numbers (one per compile, never static: RULE 20261205-215248).</summary>
    internal sealed class Stats
    {
        public int Waves, Methods, SerialWaves, Fallbacks;
        public override string ToString() => $"waves {Waves} ({Methods} methods), serial {SerialWaves}, fallbacks {Fallbacks}";
    }

    internal readonly record struct Result(bool Grew, int Methods, bool Parallel);

    /// <summary>Lowers <paramref name="wave"/>: <paramref name="lowerOne"/> lowers one method with the symbols given and
    /// returns the function it filled; <paramref name="symbolsFor"/> gives a method's real symbols (IlCompiler.SymbolsFor).
    /// Serial (the executor is serial, or the wave is shorter than <paramref name="parallelFrom"/>): each method with its
    /// real symbols, in order: today's loop. Measuring modes that read callee names at emission (IL2NATIVE_COUNT_RC,
    /// IL2NATIVE_STATS) must pass a serial executor.</summary>
    public static Result Run<T>(IReadOnlyList<T> wave, Func<T, ISymbols> symbolsFor, Func<T, ISymbols, WasmFunction> lowerOne,
        IImportExecutor executor, Stats stats, Guard? guard = null, int parallelFrom = 2)
    {
        stats.Waves++;
        stats.Methods += wave.Count;
        if (executor is SerialImportExecutor || wave.Count < parallelFrom)
        {
            stats.SerialWaves++;
            foreach (var m in wave) lowerOne(m, symbolsFor(m));
            return new Result(false, wave.Count, false);
        }
        var before = guard?.Counts();
        // (each method's real symbols are asked for on this thread: SymbolsFor need not be thread-safe)
        var syms = new ISymbols[wave.Count];
        for (int i = 0; i < syms.Length; i++) syms[i] = symbolsFor(wave[i]);
        var logs = new SymbolLog[wave.Count];
        var fns = new WasmFunction[wave.Count];
        var index = new int[wave.Count];
        for (int i = 0; i < index.Length; i++) index[i] = i;
        executor.Run(index, i =>
        {
            var log = new SymbolLog(syms[i], buffer: true);
            logs[i] = log;
            fns[i] = lowerOne(wave[i], log);
        });
        for (int i = 0; i < wave.Count; i++)
        {
            logs[i].ApplyTo(syms[i]);
            logs[i].Patch(fns[i]);
        }
        bool grew = before != null && !Same(before, guard!.Counts());
        if (grew) stats.Fallbacks++;
        return new Result(grew, wave.Count, true);
    }

    static bool Same(long[] a, long[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }
}
