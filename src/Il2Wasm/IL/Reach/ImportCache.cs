#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Reach;

/// <summary>Imports kept across the rounds of one compilation (on by default, IL2WASM_NO_IMPORT_CACHE=1: off; MEMORY-IR 3.4's phase 2).
/// A method's import is its IL, the substitutions and switches, the compile-time calls (PureCalls, whose answers are a
/// function of the call since its memo is order-free) and the round before's facts. Of those only the facts change
/// between rounds, and the import reads them through RoundFacts' accessors: each read, with its answer, is recorded.
/// In a later round, when every recorded read gives the same answer from that round's facts, the import is the same.
/// Then the constant propagation and the first import are skipped: the body is imported once with the decisions kept
/// (ImportFacts), and the summary is the one made then. Summaries are never written after they are built
/// (ProgramFacts.Meet copies), so one can serve again.</summary>
public sealed class ImportCache
{
    public static readonly bool On = Environment.GetEnvironmentVariable("IL2WASM_NO_IMPORT_CACHE") != "1";

    sealed record Entry(List<(char Kind, object Key, int Index, string Answer)> Reads, ImportFacts? Facts, Il2Wasm.IL.Memory.MethodSummary Summary);

    readonly Dictionary<MethodDesc, Entry> _entries = new();
    public int Hits, Misses;

    /// <summary>Shift 1 measurement (docs/design/SHIFT-1.md 3.5): IL2WASM_IMPORT_DUMP=file writes, at exit, each kept import's
    /// method and its reads with their answers as stable text, one line per method, sorted; two programs' files compared say
    /// how many imports a cache persisted from one would serve in the other.</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2WASM_IMPORT_DUMP") is { Length: > 0 } d ? d : null;
    static readonly List<ImportCache> s_all = [];

    public ImportCache()
    {
        if (s_dump == null) return;
        lock (s_all)
        {
            if (s_all.Count == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Dump();
            s_all.Add(this);
        }
    }

    static void Dump()
    {
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in s_all)
            foreach (var (m, e) in c._entries)
                lines[m.ToString()!] = string.Join("\u001f", e.Reads.Select(r => $"{r.Kind}|{r.Key}|{r.Index}|{r.Answer}"));
        System.IO.File.WriteAllLines(s_dump!, lines.Select(kv => kv.Key + "\t" + kv.Value));
    }

    internal void Put(MethodDesc m, List<(char, object, int, string)> reads, ImportFacts? facts, Il2Wasm.IL.Memory.MethodSummary summary)
    {
        // (one copy of each answer: a slot's implementations as text can be long, and many imports read the same)
        for (int i = 0; i < reads.Count; i++)
        {
            var r = reads[i];
            if (r.Item4.Length < 64) continue;
            if (_answers.TryGetValue(r.Item4, out var same)) reads[i] = (r.Item1, r.Item2, r.Item3, same);
            else _answers.Add(r.Item4, r.Item4);
        }
        reads.TrimExcess();
        _entries[m] = new Entry(reads, facts, summary);
    }

    readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);

    /// <summary>The kept import, when the facts answer every read it made as before.</summary>
    internal (ImportFacts? Facts, Il2Wasm.IL.Memory.MethodSummary Summary)? Hit(MethodDesc m, RoundFacts facts)
    {
        if (!_entries.TryGetValue(m, out var e)) { Misses++; return null; }
        foreach (var (kind, key, index, answer) in e.Reads)
            if (facts.Answer(kind, key, index) != answer) { Misses++; return null; }
        Hits++;
        return (e.Facts, e.Summary);
    }
}
