using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

/// <summary>How much of a repeat fits into one kernel without rounds. See <see cref="CudaFlowFrame"/>.</summary>
static class CudaFlow
{
    /// <summary>The most facts that a repeat may have, and how often rules may read them. In each step, a thread looks for work for each fact, and there is room for a task for each use.</summary>
    public const int MostFacts = 48, MostUses = 200;
}

sealed partial class CudaKernels
{
    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="rules">How many rules count what they make.</param>
    /// <param name="control">The column of counters that <see cref="CudaFlowing"/> describes.</param>
    /// <param name="given">The row counts of all there is to begin with.</param>
    /// <param name="tasks">How many tasks a block can have, and how many words each has.</param>
    public KernelReads AddFlow(
        IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> first, int rules, int control,
        out IReadOnlyList<int> given, out int tasks, out int taskWords)
    {
        // A thread makes one fact at a time, so all have the same registers.
        var narrow = facts.Max(f => f.Known.Count(c => !recorder.IsWide(c)) + f.Held.Count);
        var wides = facts.Max(f => f.Known.Count(recorder.IsWide));
        var (records, live) = (new List<FactRecord>(), new HashSet<int> { control });
        foreach (var fact in facts)
        {
            var (small, wide) = (0, narrow);
            records.Add(new(fact.Known, [.. fact.Known.Select(c => recorder.IsWide(c) ? wide++ : small++)], [.. fact.Held.Select(_ => small++)]));
            live.UnionWith([
                .. fact.Known, .. fact.Held, fact.Layout.Next, fact.Layout.Index, fact.Layout.First, fact.Layout.Count, fact.Layout.Slots, fact.Ready, fact.Better?.Pending ?? -1, fact.Better?.List ?? -1,
                .. fact.Indexes.SelectMany(i => (int[])[.. i.Columns, i.Heads, i.Next])]);
        }

        live.RemoveWhere(c => c < 0);
        recorder.Records = records;

        // Every source of rows has some uses, one after another. Parts of rules have numbers: the first parts of all uses, and then the others.
        List<(int Rows, IReadOnlyList<IReadOnlyList<FlowStage>> Uses)> sources =
        [
            .. facts.Select(f => (-1, (IReadOnlyList<IReadOnlyList<FlowStage>>)f.Uses)),
            .. facts.Select((f, k) => (f.Candidates.Rows, (IReadOnlyList<IReadOnlyList<FlowStage>>)[[new((w, _) => { var (values, words) = f.Candidate(w); w.Insert(k, values, words); }, -1)]])),
            .. first.Select(f => (f.Rows, (IReadOnlyList<IReadOnlyList<FlowStage>>)[f.Stages])),
        ];
        given = [.. facts.Select(f => f.Candidates.Rows), .. first.Select(f => f.Rows)];
        var uses = sources.SelectMany(s => s.Uses).ToList();
        var most = Math.Max(uses.Max(u => u.Count) - 2, 0);
        var usual = 512 + uses.Count + sources.Count;
        var (room, taskSize) = (tasks, taskWords) = (usual + (2 * uses.Max(u => u.Count)), 4 + most);
        var parts = new List<(FlowStage Stage, int Number, int Next)>();
        var others = uses.Count;
        foreach (var use in uses)
        {
            parts.Add((use[0], 0, use.Count > 1 ? others : -1));
            others += use.Count - 1;
        }

        foreach (var use in uses)
            for (var i = 1; i < use.Count; i++)
                parts.Add((use[i], i, i + 1 < use.Count ? parts.Count + 1 : -1));

        var writers = parts.ConvertAll(p => recorder.Record(w => p.Stage.Body(w, [.. Enumerable.Range(0, p.Number).Select(m => w.Named($"g{m}", Primitive.I32))])));
        List<List<KernelWriter>> indexes = [.. facts.Select(f => f.Indexes.ConvertAll(index => recorder.Record(w => [w.StoreKey(index.Columns, index.Words(w))])))];
        return kernels.Add(Flow, [.. writers, .. indexes.SelectMany(i => i)], given);

        Fill Flow()
        {
            var firstOf = new int[sources.Count + 1];
            for (var s = 0; s < sources.Count; s++) firstOf[s + 1] = firstOf[s] + sources[s].Uses.Count;
            var begun = firstOf[facts.Count];

            // Parts are often the same but for a column or two, because the rows that they are for were found in different ways. Those are there once, and are told the columns.
            List<IReadOnlyList<CodeLine>> codes = writers.ConvertAll(w => w.Lines.Code);
            var (tasksOf, calls, renamed) = (new List<Fill>(), new Fill[parts.Count], new SortedDictionary<int, int>());
            foreach (var group in GroupsOf(parts, codes, live))
            {
                var (stage, number, next) = parts[group[0]];
                var columnsTold = Shared(group.ConvertAll(p => codes[p]), live, out var code);
                var traits = If(group.Count > 1, Traits.Shared) | If(group.Any(p => parts[p].Stage.Next != stage.Next), Traits.Follows) | If(next >= 0 && group.Count > 1, Traits.Leads);
                string Met(int m) => m == number - 1 ? "one" : $"m{m}";
                tasksOf.Add(new(Role.Task, group[0], next, stage.Next)
                {
                    Traits = traits | If(number == 0, Traits.Begins) | If(stage.Next >= 0, Traits.Lists) | If(next >= 0, Traits.Goes),
                    Lines = code,
                    Sizes = writers[group[0]].Sizes,
                    Inner = [.. Enumerable.Range(0, number).Select(m => new Fill(Role.Found) { Texts = [Met(m)] }), .. Enumerable.Range(0, Math.Min(number, most)).Select(m => new Fill(Role.Passed) { Texts = [Met(m)] })],
                });
                for (var i = 0; i < group.Count; i++)
                    calls[group[i]] = new(Role.Branch, group[0], parts[group[i]].Next, parts[group[i]].Stage.Next)
                    {
                        Traits = group.Count == 1 ? Traits.Alone : traits,
                        Inner = [.. columnsTold.Select(t => new Fill(Role.Told, t.Name, t.Columns[i], t.IsChecked ? t.Columns[i] : -1) { Traits = If(t.IsChecked, Traits.Checked) })],
                    };
                foreach (var t in columnsTold) renamed[t.Name] = t.Columns[0];
            }

            string[] arrays = ["what", "row", "first", "count", .. Enumerable.Range(0, most).Select(m => $"m{m}")];
            return new(Role.Flow, control, facts.Count, sources.Count, uses.Count, begun, rules)
            {
                Traits = If(rules > 0, Traits.Counts) | If(begun > 0, Traits.Awaits) | If(facts.Any(IsListed), Traits.Improves),
                Texts = [Text(room), Text(taskSize), Text(CudaFlowing.NumbersAt(sources.Count)), Text(usual)],
                Inner =
                [
                    .. live.Order().Select(c => new Fill(Role.Live, c)), .. arrays.Select(a => new Fill(Role.Array) { Texts = [a] }), .. Enumerable.Range(0, most).Select(_ => new Fill(Role.Met)),
                    .. Enumerable.Range(0, narrow + wides).Select(i => new Fill(Role.Register) { Kind = i < narrow ? Primitive.U32 : Primitive.U64 }), .. renamed.Select(c => new Fill(Role.Renamed, c.Key, c.Value)),
                    .. sources.Select((s, i) => new Fill(Role.Source, firstOf[i], s.Rows) { Traits = If(s.Rows >= 0, Traits.Stated) }), .. facts.Select((f, k) => GrownOf(f, records[k], indexes[k])), .. tasksOf,
                    .. Choose(Role.Branch, 3, 0, parts.Count, p => calls[p]),
                    .. begun == 0 ? [] : Choose(Role.Wait, 1, 0, begun, u => WaitFor(facts[Array.FindLastIndex(firstOf, f => f <= u)])),
                ],
            };
        }
    }

    static Spelled Text(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>One of many by a number, in as few steps as that takes.</summary>
    /// <param name="field">Which field says below which number the first half is.</param>
    static IEnumerable<Fill> Choose(Role role, int field, int from, int count, Func<int, Fill> one)
    {
        if (count == 1) return [one(from)];
        var half = count / 2;
        return
        [
            new(role, [.. Enumerable.Repeat(-1, field), from + half]) { Traits = Traits.Opens }, .. Choose(role, field, from, half, one), new(role) { Traits = Traits.Turns },
            .. Choose(role, field, from + half, count - half, one), new(role) { Traits = Traits.Closes },
        ];
    }

    /// <summary>Whether its rows are taken from a list, because rules read a value that can improve.</summary>
    static bool IsListed(FlowFact fact) => fact.Better is not null && fact.Uses.Count > 0;

    static Fill WaitFor(FlowFact fact) => IsListed(fact)
        ? new(Role.Wait, fact.Ready, 0, fact.Better!.Pending, fact.Better.List) { Traits = Traits.Alone | Traits.Listed }
        : new(Role.Wait, fact.Ready) { Traits = Traits.Alone };

    static Fill GrownOf(FlowFact fact, FactRecord record, IReadOnlyList<KernelWriter> indexes)
    {
        var (values, words, layout) = (record.Values, record.Words, fact.Layout);
        var isKeyed = fact.Keys.Count > 0;
        var form = isKeyed ? Traits.Keyed : layout.Slots >= 0 ? Traits.Hashed : Traits.Placed;
        IEnumerable<Fill> Words(Role role, int from, int to) => Enumerable.Range(from, Math.Max(to - from, 0)).Select(i => new Fill(role, fact.Held[i], words[i]));
        return new(Role.Grown, layout.Slots, form == Traits.Placed ? layout.Index : -1, fact.Ready, layout.First, layout.First >= 0 ? layout.Count : -1, layout.First >= 0 ? layout.Next : -1)
        {
            Traits = form | If(isKeyed && fact.Keys.Count > 1, Traits.Paired) | If(layout.First >= 0, Traits.Listed) | If(fact.Nesting > 0, Traits.Nested) | If(fact.Uses.Count > 0 && !IsListed(fact), Traits.Awaited),
            Texts = [Text(values[0]), Text(values.Count > 1 ? values[1] : 0), Text(values[^1]), Text(fact.Nesting)],
            Inner =
            [
                .. Words(Role.Word, 0, form == Traits.Hashed ? fact.Identity : 0), .. Words(Role.Other, fact.Identity, fact.Held.Count), .. fact.Known.Select((c, i) => new Fill(Role.Held, c, values[i])),
                .. fact.Held.Select((c, i) => (c, i)).Where(h => h.c >= 0).Select(h => new Fill(Role.Held, h.c, words[h.i])),
                .. fact.Better is not { } better ? (Fill[])[] :
                [
                    new(Role.Better, fact.Known[^1], values[^1], better.Pending, better.List) { Texts = [better.Type], Traits = If(IsListed(fact), Traits.Awaited) | If(better.IsLeast, Traits.Least) },
                ],
                .. fact.Indexes.Zip(indexes, (index, writer) => Fill.Body(writer, Role.Index, index.Next, index.Heads) with { Texts = writer.Lines.Given }),
            ],
        };
    }

    /// <summary>Where parts that are otherwise the same have different columns: what that is called in the one that is left, and which it is in each.</summary>
    readonly record struct Told(int Name, IReadOnlyList<int> Columns, bool IsChecked);

    /// <summary>From how many lines on it is worth it that parts are there only once, and the first name for a column that they are told.</summary>
    const int WorthSharing = 20, FirstTold = 1_000_000;

    /// <summary>Puts parts together that differ only in the columns that they load.</summary>
    List<List<int>> GroupsOf(IReadOnlyList<(FlowStage Stage, int Number, int Next)> parts, IReadOnlyList<IReadOnlyList<CodeLine>> codes, HashSet<int> live)
    {
        var groups = new List<List<int>>();
        for (var p = 0; p < parts.Count; p++)
        {
            var one = p;
            var same = codes[p].Count < WorthSharing ? null : groups.Find(g => parts[g[0]].Number == parts[one].Number && parts[g[0]].Next < 0 == parts[one].Next < 0
                && parts[g[0]].Stage.Next < 0 == parts[one].Stage.Next < 0 && codes[g[0]].Count == codes[one].Count && codes[g[0]].Zip(codes[one], AreAlike).All(a => a));
            if (same is null) groups.Add([p]);
            else same.Add(p);
        }

        return groups;

        bool AreAlike(CodeLine a, CodeLine b) =>
            a.Do == b.Do && a.Depth == b.Depth && a.Result == b.Result && a.Kind == b.Kind && a.From == b.From && a.B == b.B && a.Operands.SequenceEqual(b.Operands)
            && (a.A == b.A || (a.Do == Act.Load && recorder.StoredAs(a.A) == recorder.StoredAs(b.A) && recorder.IsText(a.A) == recorder.IsText(b.A) && live.Contains(a.A) == live.Contains(b.A)));
    }

    /// <summary>The code that stands for several, and the columns that it must be told.</summary>
    List<Told> Shared(List<IReadOnlyList<CodeLine>> codes, HashSet<int> live, out IReadOnlyList<CodeLine> code)
    {
        var told = new List<Told>();
        code = [.. codes[0].Select((line, l) =>
        {
            List<int> columns = codes.ConvertAll(c => c[l].A);
            if (columns.TrueForAll(c => c == line.A)) return line;
            var at = told.FindIndex(t => t.Columns.SequenceEqual(columns));
            if (at < 0)
            {
                // Columns of one kind have names of their own, because a register has a type.
                var kind = (live.Contains(line.A) ? 1 : 0) + (recorder.StoredAs(line.A) switch { Primitive.I64 => 2, Primitive.U8 => 4, _ => 0 });
                at = told.Count;
                told.Add(new(FirstTold + (1000 * kind) + told.Count(t => (t.Name - FirstTold) / 1000 == kind), columns, false));
            }

            if (line.B == 1) told[at] = told[at] with { IsChecked = true };
            return line with { A = told[at].Name };
        })];
        return told;
    }
}
