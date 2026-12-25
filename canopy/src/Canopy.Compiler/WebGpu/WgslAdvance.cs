using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.WebGpu;

/// <summary>What some part of all rules does, as the command says it.</summary>
readonly record struct WgslPart(bool HasFacts, bool GoesOn, bool HasLists);

/// <summary>
/// The kernels for a repeat whose rounds have the same few of them for all rules. The first parts of rules are one kernel, which goes over every use of every
/// new row. How many rows it finds for the second parts is added up, and each gets a thread of the next kernel, and so on. So none
/// waits for another that has more to do.
/// </summary>
sealed partial class WgslKernels
{
    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="given">The row counts of all there is to begin with.</param>
    /// <param name="uses">What the rows of each fact are for, and then those of all that is given.</param>
    /// <param name="record">How many words say all of a fact, as the rules say.</param>
    public KernelReads AddAdvance(IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> first, int record, out IReadOnlyList<WgslPart> parts)
    {
        int WordsOf(IEnumerable<int> columns) => columns.Sum(c => recorder.IsWide(c) ? 2 : 1);

        // Which words of a record tell facts apart, and how many follow that must be the same then. How deep a row is nested is after its columns, and says nothing about whether two are the same.
        List<(int First, int Count, int Others)> words = [.. facts.Select(f => f.Keys.Count > 0
            ? (1, WordsOf(f.Keys.Take(f.KeyColumns)), WordsOf(f.Keys.Skip(f.KeyColumns)))
            : (1 + WordsOf(f.Known), f.Identity, f.Held.Count - f.Identity))];
        recorder.Records = [.. facts.Select(f => new FactRecord(
            f.Known, [.. f.Known.Select((_, i) => 1 + WordsOf(f.Known.Take(i)))], [.. f.Held.Select((_, i) => 1 + WordsOf(f.Known) + i)], WordsOf(f.Known), f.Nesting))];
        List<int> given = [.. facts.Select(f => f.Candidates.Rows), .. first.Select(f => f.Rows)];
        List<IReadOnlyList<IReadOnlyList<FlowStage>>> sources =
        [
            .. facts.Select(f => (IReadOnlyList<IReadOnlyList<FlowStage>>)f.Uses),
            .. facts.Select((f, k) => (IReadOnlyList<IReadOnlyList<FlowStage>>)[[new((w, _) => { var (values, compared) = f.Candidate(w); w.Insert(k, values, compared); }, -1)]]),
            .. first.Select(f => (IReadOnlyList<IReadOnlyList<FlowStage>>)[f.Stages]),
        ];
        var all = sources.SelectMany(s => s).ToList();
        var most = all.Max(u => u.Count);
        parts = [.. Enumerable.Range(0, most).Select(p => new WgslPart(all.Any(u => u.Count == p + 1), all.Any(u => u.Count > p + 1), all.Any(u => u.Count > p + 1 && u[p + 1].Next >= 0)))];
        List<List<KernelWriter>> stages = [.. all.Select(u => u.Select((stage, number) => recorder.Record(w => stage.Body(w, [.. Enumerable.Range(0, number).Select(m => w.Named($"g{m}", Primitive.I32))]))).ToList())];
        List<List<KernelWriter>> indexes = [.. facts.Select(f => f.Indexes.ConvertAll(index => recorder.Record(w => [w.StoreKey(index.Columns, index.Words(w))])))];
        for (var p = 0; p < most; p++)
        {
            var number = p;
            Add(() => Part(number), []);
        }

        // Indexes have functions of their own, numbered through all facts.
        List<(FlowIndex Index, KernelWriter Writer)> found = [.. facts.SelectMany((f, k) => f.Indexes.Zip(indexes[k]))];
        Add(() => new(Role.Adding, record, facts.Count) { Inner = [.. found.Select(f => Fill.Body(f.Writer, Role.Index, f.Index.Next, f.Index.Heads) with { Texts = f.Writer.Lines.Given }), .. facts.Select(GrownOf)] }, []);

        // Most often the words of all facts are at the same places. Then the loops over them are none.
        Spelled Of(Func<(int First, int Count, int Others), int> which) =>
            words.TrueForAll(w => which(w) == which(words[0])) ? $"{which(words[0])}u" : $"array<u32, {words.Count}>({string.Join(", ", words.Select(w => $"{which(w)}u"))})[fact]";
        foreach (var role in (Role[])[Role.Claiming, Role.Placing]) Add(() => new(role, record, facts.Count) { Texts = [Of(w => w.First), Of(w => w.Count), Of(w => w.Others)] }, []);
        // The column that leads on along a list is named by the frame, not by a line of a part, so it is said here. Without it the column
        // was freed while the kernel still went along it, and whatever took its place made the list a circle.
        var reads = recorder.Bodies.ReadsOf([.. stages.SelectMany(s => s), .. indexes.SelectMany(i => i)], given);
        return reads with { Columns = reads.Columns.With(all.SelectMany(u => u).Select(stage => stage.Next).Where(c => c >= 0)) };

        Fill Part(int number)
        {
            string Met(int m) => m == number - 1 ? "one" : $"m{m}";
            var first = 0;
            return new(Role.Advance, number, record, all.Count, sources.Count)
            {
                Traits = If(number == 0, Traits.Begins) | If(all.Any(u => u.Count > number + 1), Traits.Goes) | If(all.Any(u => u.Count == number + 1), Traits.Gives),
                Inner =
                [
                    .. Enumerable.Range(0, Math.Max(number - 1, 0)).Select(_ => new Fill(Role.Met)), .. Enumerable.Range(0, number).Select(m => new Fill(Role.Passed) { Texts = [Met(m)] }),
                    .. sources.Select(s => new Fill(Role.Source, (first += s.Count) - s.Count)), .. all.Select((use, u) => (use, u)).Where(p => p.use.Count > number).Select(p => TaskOf(p.use, p.u)),
                ],
            };

            Fill TaskOf(IReadOnlyList<FlowStage> use, int label)
            {
                var next = use.Count > number + 1 ? use[number + 1].Next : -1;
                return Fill.Body(stages[label][number], Role.Task, label, -1, next) with
                {
                    Traits = If(number == 0, Traits.Begins) | If(next >= 0, Traits.Lists), Inner = [.. Enumerable.Range(0, number).Select(m => new Fill(Role.Found) { Texts = [Met(m)] })],
                };
            }
        }

        Fill GrownOf(FlowFact fact, int number)
        {
            var (at, before, layout) = (1, facts.Take(number).Sum(f => f.Indexes.Count), fact.Layout);
            Fill HeldAt(int column)
            {
                var place = at;
                at += recorder.IsWide(column) ? 2 : 1;
                return new(Role.Held, column, place) { Kind = recorder.IsWide(column) ? Primitive.U64 : Primitive.U32 };
            }

            return new(Role.Grown, -1, layout.Index, -1, layout.First, layout.Count, layout.Next)
            {
                Traits = If(layout.Index >= 0, Traits.Placed) | If(layout.First >= 0, Traits.Listed),
                Inner = [.. fact.Known.Select(HeldAt), .. fact.Indexes.Select((_, i) => new Fill(Role.Found) { Texts = [(before + i).ToString(System.Globalization.CultureInfo.InvariantCulture)] })],
            };
        }
    }
}
