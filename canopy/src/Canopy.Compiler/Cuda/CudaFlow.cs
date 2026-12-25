using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

sealed partial class CudaKernels
{
    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="rules">How many rules count what they make.</param>
    /// <param name="control">The column of counters that <see cref="CudaFlowing"/> describes.</param>
    /// <param name="arranged">Where records have what, and which numbers the parts have, as rules say.</param>
    /// <param name="given">The row counts of all there is to begin with.</param>
    /// <param name="sizes">How many tasks a block keeps and can have, and how many words each has.</param>
    public override (KernelReads Reads, int Kernels) AddFlow(FlowCall flow) => (AddFlow(flow.Facts, flow.First, flow.Rules, flow.Control(), flow.Arranged, flow.Sizes!.Value, out _), 1);

    KernelReads AddFlow(
        IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> first, int rules, int control,
        PlanDivision.FlowArrangement arranged, FlowTasks sizes, out IReadOnlyList<int> given)
    {
        var kernel = arranged.Kernel;
        recorder.Records = [.. facts.Select(f => new FactRecord(f.Known, f.At, [.. f.Held.Select((_, i) => f.Record.HeldAt + i)]))];
        var live = new HashSet<int> { control };
        foreach (var fact in facts)
            live.UnionWith([
                .. fact.Known, .. fact.Held, fact.Layout.Next, fact.Layout.Index, fact.Layout.First, fact.Layout.Count, fact.Layout.Slots, fact.Ready, fact.Better?.Pending ?? -1, fact.Better?.List ?? -1,
                .. fact.Indexes.SelectMany(i => (int[])[.. i.Columns, i.Heads, i.Next])]);
        live.RemoveWhere(c => c < 0);
        given = [.. facts.Select(f => f.Candidates.Rows), .. first.Select(f => f.Rows)];
        List<int> rows = [.. facts.Select(_ => -1), .. given];
        var writers = arranged.Parts.Select(p =>
        {
            var stage = StageOf(p);
            return recorder.Record(w => stage.Body(w, [.. Enumerable.Range(0, p.Turn).Select(m => w.Named($"g{m}", Primitive.I32))]));
        }).ToList();
        List<List<KernelWriter>> indexes = [.. facts.Select(f => f.Indexes.ConvertAll(index => recorder.Record(w => [w.StoreKey(index.Columns, index.Words(w))])))];
        // The column that leads on along a list is named by the frame, not by a line of a part, so it is said here: see AddAdvance for WebGPU.
        var reads = kernels.Add(Flow, [.. writers, .. indexes.SelectMany(i => i)], given);
        return reads with { Columns = reads.Columns.With(arranged.Parts.Select(p => StageOf(p).Next).Where(c => c >= 0)) };

        FlowStage StageOf(FlowPartAt part)
        {
            if (part.Use >= 0) return (part.Item >= 0 ? facts[part.Item].Uses[part.Use] : first[part.Use].Stages)[part.Turn];
            var (fact, item) = (facts[part.Item], part.Item);
            return new((w, _) =>
            {
                var (values, words) = fact.Candidate(w);
                w.Insert(item, values, words);
            }, -1);
        }

        Fill Flow()
        {
            Fill StepOf(FlowPartAt part)
            {
                string Met(int m) => m == part.Turn - 1 ? "one" : $"m{m}";
                var walked = StageOf(part).Next;
                return Fill.Body(writers[part.Number], Role.Step, part.Number, part.Next, walked, part.Turn) with
                {
                    Traits = If(part.Turn == 0, Traits.Begins) | If(walked >= 0, Traits.Lists) | If(part.Next >= 0, Traits.Goes),
                    Inner = [.. Enumerable.Range(0, part.Turn).Select(m => new Fill(Role.Found) { Texts = [Met(m)] }), .. Enumerable.Range(0, Math.Min(part.Turn, kernel.Met)).Select(m => new Fill(Role.Passed) { Texts = [Met(m)] })],
                };
            }

            string[] arrays = ["what", "row", "first", "count", .. Enumerable.Range(0, kernel.Met).Select(m => $"m{m}")];
            return new(Role.Flow, control, facts.Count, kernel.Sources, kernel.Uses, kernel.Begun, rules)
            {
                Traits = If(rules > 0, Traits.Counts) | If(kernel.Begun > 0, Traits.Awaits) | If(kernel.IsImproving, Traits.Improves),
                Texts = [Text(sizes.Room), Text(sizes.Words), Text(CudaFlowing.NumbersAt(kernel.Sources)), Text(sizes.Usual)],
                Inner =
                [
                    .. live.Order().Select(c => new Fill(Role.Live, c)), .. arrays.Select(a => new Fill(Role.Array) { Texts = [a] }), .. Enumerable.Range(0, kernel.Met).Select(_ => new Fill(Role.Met)),
                    .. Enumerable.Range(0, kernel.Narrow + kernel.Wide).Select(i => new Fill(Role.Register) { Kind = i < kernel.Narrow ? Primitive.U32 : Primitive.U64 }),
                    .. rows.Select((r, i) => new Fill(Role.Source, arranged.FirstUse[i], r) { Traits = If(r >= 0, Traits.Stated) }), .. facts.Select((f, k) => GrownOf(f, indexes[k])), .. arranged.Parts.Select(StepOf),
                    .. facts.SelectMany(f => f.Uses.Select(_ => TableOf(f))),
                ],
            };
        }
    }

    static Spelled Text(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Whether its rows are taken from a list, because rules read a value that can improve.</summary>
    static Fill TableOf(FlowFact fact) => fact.Record.IsTaken
        ? new(Role.Table, fact.Ready, 0, fact.Better!.Pending, fact.Better.List) { Traits = Traits.Alone | Traits.Listed }
        : new(Role.Table, fact.Ready) { Traits = Traits.Alone };

    static Fill GrownOf(FlowFact fact, IReadOnlyList<KernelWriter> indexes)
    {
        var (values, record, layout) = (fact.At, fact.Record, fact.Layout);
        var form = fact.Form switch { FlowForm.Keyed => Traits.Keyed, FlowForm.Hashed => Traits.Hashed, _ => Traits.Placed };
        IEnumerable<Fill> Words(Role role, int from, int to) => Enumerable.Range(from, Math.Max(to - from, 0)).Select(i => new Fill(role, fact.Held[i], record.HeldAt + i));
        return new(Role.Grown, layout.Slots, form == Traits.Placed ? layout.Index : -1, fact.Ready, layout.First, layout.First >= 0 ? layout.Count : -1, layout.First >= 0 ? layout.Next : -1)
        {
            Traits = form | If(record.IsPaired, Traits.Paired) | If(record.IsListed, Traits.Listed) | If(record.IsNested, Traits.Nested) | If(record.IsAwaited, Traits.Awaited),
            Texts = [Text(values[0]), Text(values.Count > 1 ? values[1] : 0), Text(values[^1]), Text(fact.Nesting)],
            Inner =
            [
                .. Words(Role.Word, 0, record.Hashed), .. Words(Role.Other, record.Count, fact.Held.Count), .. fact.Known.Select((c, i) => new Fill(Role.Held, c, values[i])),
                .. fact.Held.Select((c, i) => (c, i)).Where(h => h.c >= 0).Select(h => new Fill(Role.Held, h.c, record.HeldAt + h.i)),
                .. fact.Better is not { } better ? (Fill[])[] :
                [
                    new(Role.Better, fact.Known[^1], values[^1], better.Pending, better.List) { Texts = [better.Type], Traits = If(record.IsTaken, Traits.Awaited) | If(better.IsLeast, Traits.Least) },
                ],
                .. fact.Indexes.Zip(indexes, (index, writer) => Fill.Body(writer, Role.Index, index.Next, index.Heads) with { Texts = writer.Lines.Given }),
            ],
        };
    }
}
