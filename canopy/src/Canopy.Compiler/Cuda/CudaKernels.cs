using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Fold = Canopy.Compiler.Rules.Fold;
using Canopy.Cuda;
using Waiting = Canopy.Compiler.Division.Waiting;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernels: what fills the frames of <see cref="CudaFrames"/>. They leave as PTX. A column is a pointer to its values, 64-bit
/// numbers and <c>double</c> are the card's own, and the threads of a warp work together.
/// </summary>
sealed partial class CudaKernels(KernelRecorder recorder) : CardKernels
{
    readonly DividedKernels kernels = recorder.Bodies.Kernels.Begin(recorder, 0);

    static Traits If(bool holds, Traits trait) => Fill.If(holds, trait);

    /// <summary>What kind of register holds a value of a column.</summary>
    Primitive RegisterOf(int column) => recorder.IsWide(column) ? Primitive.U64 : Primitive.U32;

    public override IReadOnlyList<string> Finish() => kernels.Texts.AsParallel().AsOrdered().Select(PtxWriter.Write).ToArray();

    public override KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = recorder.Record(body);
        return kernels.Add(() => new(Role.Apply, rows) { Inner = [Fill.Body(writer)] }, [writer]);
    }

    public override KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows, IReadOnlyList<int>? changes = null, bool isShared = false)
    {
        var writer = recorder.Record(body, changes);
        return kernels.Add(() => new(Role.Apply, rows) { Inner = [Fill.Body(writer), .. writes.Select(c => new Fill(Role.Cleared, c) { Kind = RegisterOf(c) })] }, [writer]);
    }

    public override (KernelReads Counting, KernelReads Storing) AddEmplace(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int sizes, int rows)
    {
        var counting = recorder.Record(w =>
        {
            body(w);
            w.CountMade();
        });
        var counted = kernels.Add(() => new(Role.Sizes, rows) { Inner = [Fill.Body(counting)] }, [counting]);
        var storing = recorder.Record(w =>
        {
            w.StoreMade(writes, body(w));
            w.CountMade();
        });
        return (counted, kernels.Add(() => new(Role.Emplace, rows) { Inner = [Fill.Body(storing)] }, [storing]));
    }

    /// <summary>Adds a kernel that makes at most one row from each.</summary>
    public override KernelReads AddCompact(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = recorder.Record(w => w.KeepMade(writes, body(w)));
        var words = writes.Sum(c => recorder.IsWide(c) ? 2 : 1);
        return kernels.Add(
            () => new(Role.Compact, rows) { Variant = words, Inner = [Fill.Body(writer), .. writes.Select(c => new Fill(Role.Delayed, c) { Kind = RegisterOf(c) })] }, [writer]);
    }

    public override (bool LeavesOut, bool GoesOver) IsPartial(Action<KernelWriter> body)
    {
        var writer = recorder.Try(body);
        return (writer.HasRequired, writer.GoesOver);
    }

    public override KernelReads AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next)
    {
        var writer = recorder.Record(w => [w.StoreKey(columns, words(w))]);
        return kernels.Add(() => new(Role.Chain, next, heads) { Texts = writer.Lines.Given, Inner = [Fill.Body(writer)] }, [writer]);
    }

    public override KernelReads AddLinks(Func<KernelWriter, IReadOnlyList<Leaf>> link)
    {
        var writer = recorder.Record(link);
        return kernels.Add(() => new(Role.Links) { Texts = writer.Lines.Given, Inner = [Fill.Body(writer)] }, [writer]);
    }

    static IEnumerable<Fill> PartsOf(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<KernelWriter> writers) => parts.Zip(writers, (p, w) => Fill.Body(w, Role.Part, p.Rows));

    public override KernelReads AddCount(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, int numbers, int rows)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return kernels.Add(() => new(Role.Count, rows, numbers) { Inner = [.. PartsOf(parts, writers)] }, writers, parts.Select(p => p.Rows));
    }

    public override KernelReads AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts, int changed, int rows)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return kernels.Add(() => new(Role.Begin, rows, changed) { Inner = [.. PartsOf(parts, writers), .. facts.Select(FactOf)] }, writers, parts.Select(p => p.Rows));
    }

    static Fill FactOf(Spreading fact) => new(Role.Fact, fact.Known, fact.Words, fact.Rows, fact.Next.Count > 0 ? fact.Next[0] : -1, fact.Next.Count > 1 ? fact.Next[1] : -1)
    {
        Traits = If(fact.IsAwaited, Traits.Awaited) | If(fact.IsSmallest, Traits.Least),
    };

    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing, int variant, bool inRounds)
    {
        List<Spreading> all = [.. given.OrderBy(f => f.Number)];
        var waited = all.Count(f => f.IsAwaited);
        var writers = given.SelectMany(f => f.Uses).Where(u => u.Target < 0).ToDictionary(u => u, u => recorder.Record(u.Body!));
        var reads = kernels.Add(() => (inRounds ? new(Role.Push, changed) : new Fill(Role.Spread, waited, passing) { Variant = variant }) with
        {
            Inner = [.. all.Select(f => FactOf(f) with { Inner = [.. f.Uses.Select(UseOf)] })],
        }, writers.Values, given.Select(f => f.Rows));
        return reads with { Columns = reads.Columns.With([.. given.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)]) };

        Fill UseOf(Waiting use) => new(Role.Use, use.Start, use.Members, use.Target, all.FindIndex(f => f.Known == use.Target))
        {
            Lines = use.Target >= 0 ? [] : writers[use].Lines.Code,
            Sizes = use.Target >= 0 ? [] : writers[use].Sizes,
        };
    }

    // The general form.

    public override (KernelReads Reads, int Kernels) AddFold(
        IReadOnlyList<FoldPass> passes,
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        // Results whose places a total decides may have less room than there are.
        var bounded = counted.Any(c => c >= 0) ? new HashSet<int>() : null;
        var begin = recorder.Record(w => [start(w)]);
        var moving = recorder.Record(w => advance(w, w.Named("s", Primitive.I32)) is var (after, amounts) ? [after, .. amounts] : []);
        // Totals of 32 bits count the rows that have a result, so each adds one or nothing. If there is one state and nothing else, and few columns,
        // what a row makes waits in registers until it is known where it goes. So each row is looked at once.
        const int MostDelayed = 8;
        var isCounting = states == 1 && totals.Count > 0 && !totals.Contains(true);
        var delayed = new List<(int Column, int By)>();
        var ofRows = new HashSet<int>();
        var making = isCounting && writes.Count is > 0 and <= MostDelayed && counted.All(c => c >= 0) ? Make(isDelayed: true) : Make(isDelayed: false);
        if (delayed.Any(d => d.By < 0))
        {
            delayed.Clear();
            making = Make(isDelayed: false);
        }

        var words = delayed.Sum(d => ofRows.Contains(d.Column) ? 0 : recorder.IsWide(d.Column) ? 2 : 1);
        var form = !isCounting ? Fold.FormOf(states) : delayed.Count == 0 ? StateForm.One : words <= 1 && !making.LooksElsewhere && !moving.LooksElsewhere ? words == 0 ? StateForm.DelayedRow : StateForm.DelayedOne : words <= 2 ? StateForm.DelayedLittle : words <= 4 ? StateForm.DelayedMany : words <= 6 ? StateForm.Delayed : StateForm.DelayedFew;
        return (kernels.Add(() => new(Role.Finishing, rows, states, totals.Count)
        {
            Variant = (int)form,
            Texts = [begin.Lines.Given[0], moving.Lines.Given[0], making.Lines.Given[0]],
            Inner =
            [
                Fill.Body(begin, Role.Start), Fill.Body(moving, Role.Fold), Fill.Body(making), .. (bounded ?? []).Order().Select(c => new Fill(Role.Bounded, c)),
                .. Fold.IsWrittenOut(Target.Cuda, states) ? Enumerable.Range(0, states).Select(k => new Fill(Role.Case) { Texts = [$"{k}u"] }) : [new Fill(Role.Case) { Traits = Traits.Many, Texts = ["k"] }],
                .. totals.Select((isWide, i) => new Fill(Role.Total) { Kind = isWide ? Primitive.U64 : Primitive.U32, Texts = [moving.Lines.Given[1 + i], making.Lines.Given[1 + i]] }),
                .. counted.Select((c, r) => (c, r)).Where(p => p.c >= 0).Select(p => new Fill(Role.Counted, 2 + p.r, p.c)),
                .. delayed.Select(d => new Fill(Role.Delayed, d.Column, d.By) { Kind = RegisterOf(d.Column), Traits = ofRows.Contains(d.Column) ? Traits.Itself : Traits.None }),
            ],
        }, [begin, moving, making], rows), 1);

        KernelWriter Make(bool isDelayed)
        {
            var places = new List<(int Column, Leaf Place)>();
            List<Leaf> sums = [];
            var made = recorder.Record(w =>
            {
                places.Clear();
                w.Bounded = bounded;
                w.Delayed = isDelayed ? places : null;
                var state = w.Named("s", Primitive.I32);
                sums = [.. totals.Select((isWide, i) => w.Named($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))];
                var (after, amounts) = finish(w, state, sums);
                return [after, .. amounts];
            });
            delayed.AddRange(places.Select(p => (p.Column, sums.IndexOf(p.Place))));
            ofRows.UnionWith(made.DelayedRows);
            return made;
        }
    }
}
