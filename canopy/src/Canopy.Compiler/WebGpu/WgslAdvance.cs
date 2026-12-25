using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.WebGpu;

/// <summary>
/// The kernels for a repeat whose rounds have the same few of them for all rules. The first parts of rules are one kernel, which goes over every use of every
/// new row. How many rows it finds for the second parts is added up, and each gets a thread of the next kernel, and so on. So none
/// waits for another that has more to do.
/// </summary>
sealed partial class WgslKernels
{
    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="arranged">Where records have what, and which numbers the parts have, as rules say.</param>
    /// <param name="given">The row counts of all there is to begin with.</param>
    /// <param name="record">How many words say all of a fact, as the rules say.</param>
    public override (KernelReads Reads, int Kernels) AddFlow(FlowCall flow) => (AddAdvance(flow.Facts, flow.First, flow.Arranged, flow.Record()), flow.Arranged.Kernel.Turns + 3);

    KernelReads AddAdvance(IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> first, PlanDivision.FlowArrangement arranged, int record)
    {
        recorder.Records = [.. facts.Select(f => new FactRecord(f.Known, f.At, [.. f.Held.Select((_, i) => f.Record.HeldAt + i)], f.Record.KnownWords, f.Nesting))];
        List<int> given = [.. facts.Select(f => f.Candidates.Rows), .. first.Select(f => f.Rows)];

        // The parts of each use, by its number, which is that of its first part.
        List<List<FlowPartAt>> uses = [.. arranged.Parts.GroupBy(p => (p.Item, p.Use)).Select(g => g.OrderBy(p => p.Turn).ToList()).OrderBy(g => g[0].Number)];
        var turns = arranged.Kernel.Turns;
        List<List<KernelWriter>> stages = [.. uses.Select(u => u.Select(p =>
        {
            var stage = StageOf(p);
            return recorder.Record(w => stage.Body(w, [.. Enumerable.Range(0, p.Turn).Select(m => w.Named($"g{m}", Primitive.I32))]));
        }).ToList())];
        List<List<KernelWriter>> indexes = [.. facts.Select(f => f.Indexes.ConvertAll(index => recorder.Record(w => [w.StoreKey(index.Columns, index.Words(w))])))];
        for (var p = 0; p < turns; p++)
        {
            var number = p;
            Add(() => Part(number), []);
        }

        // Indexes have functions of their own, numbered through all facts.
        List<(FlowIndex Index, KernelWriter Writer)> found = [.. facts.SelectMany((f, k) => f.Indexes.Zip(indexes[k]))];
        Add(() => new(Role.Adding, record, facts.Count) { Inner = [.. found.Select(f => Fill.Body(f.Writer, Role.Index, f.Index.Next, f.Index.Heads) with { Texts = f.Writer.Lines.Given }), .. facts.Select(GrownOf)] }, []);

        // Most often the words of all facts are at the same places. Then the loops over them are none.
        Spelled Of(int which, Func<FlowRecord, int> word) =>
            !arranged.Differs.Contains(which) ? $"{word(facts[0].Record)}u" : $"array<u32, {facts.Count}>({string.Join(", ", facts.Select(f => $"{word(f.Record)}u"))})[fact]";
        foreach (var role in (Role[])[Role.Claiming, Role.Placing]) Add(() => new(role, record, facts.Count) { Texts = [Of(0, r => r.First), Of(1, r => r.Count), Of(2, r => r.Others)] }, []);
        // The column that leads on along a list is named by the frame, not by a line of a part, so it is said here. Without it the column
        // was freed while the kernel still went along it, and whatever took its place made the list a circle.
        var reads = recorder.Bodies.ReadsOf([.. stages.SelectMany(s => s), .. indexes.SelectMany(i => i)], given);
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

        Fill Part(int number)
        {
            string Met(int m) => m == number - 1 ? "one" : $"m{m}";
            var turn = arranged.Turns[number];
            return new(Role.Advance, number, record, uses.Count, arranged.Kernel.Sources)
            {
                Traits = If(number == 0, Traits.Begins) | If(turn.GoesOn, Traits.Goes) | If(turn.GivesFacts, Traits.Gives),
                Inner =
                [
                    .. Enumerable.Range(0, Math.Max(number - 1, 0)).Select(_ => new Fill(Role.Met)), .. Enumerable.Range(0, number).Select(m => new Fill(Role.Passed) { Texts = [Met(m)] }),
                    .. arranged.FirstUse.Select(u => new Fill(Role.Source, u)), .. uses.Select((use, u) => (use, u)).Where(p => p.use.Count > number).Select(p => TaskOf(p.use, p.u)),
                ],
            };

            Fill TaskOf(IReadOnlyList<FlowPartAt> use, int label)
            {
                var next = use.Count > number + 1 ? StageOf(use[number + 1]).Next : -1;
                return Fill.Body(stages[label][number], Role.Task, label, -1, next) with
                {
                    Traits = If(number == 0, Traits.Begins) | If(next >= 0, Traits.Lists), Inner = [.. Enumerable.Range(0, number).Select(m => new Fill(Role.Found) { Texts = [Met(m)] })],
                };
            }
        }

        Fill GrownOf(FlowFact fact, int number)
        {
            var (before, layout) = (facts.Take(number).Sum(f => f.Indexes.Count), fact.Layout);
            return new(Role.Grown, -1, layout.Index, -1, layout.First, layout.Count, layout.Next)
            {
                Traits = If(layout.Index >= 0, Traits.Placed) | If(layout.First >= 0, Traits.Listed),
                Inner =
                [
                    .. fact.Known.Select((c, i) => new Fill(Role.Held, c, fact.At[i]) { Kind = recorder.IsWide(c) ? Primitive.U64 : Primitive.U32 }),
                    .. fact.Indexes.Select((_, i) => new Fill(Role.Found) { Texts = [(before + i).ToString(System.Globalization.CultureInfo.InvariantCulture)] }),
                ],
            };
        }
    }
}
