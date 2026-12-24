using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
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

    public override IReadOnlyList<string> Finish() => [.. kernels.Texts.Select(PtxWriter.Write)];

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
    public KernelReads AddCompact(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = recorder.Record(w => w.KeepMade(writes, body(w)));
        var words = writes.Sum(c => recorder.IsWide(c) ? 2 : 1);
        return kernels.Add(
            () => new(Role.Compact, rows) { Variant = words <= 2 ? 8 : words <= 6 ? 4 : words <= 12 ? 2 : 1, Inner = [Fill.Body(writer), .. writes.Select(c => new Fill(Role.Kept, c) { Kind = RegisterOf(c) })] }, [writer]);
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
        Traits = If(fact.Uses.Count > 0, Traits.Awaited) | If(fact.Words >= 0, Traits.Valued) | If(fact.IsSmallest, Traits.Least),
    };

    /// <summary>Whether there are few enough facts for an entry of the queue to say which it is of. Then they spread without rounds.</summary>
    static bool IsWithoutRounds(IReadOnlyList<Spreading> facts) => facts.Count(f => f.Uses.Count > 0) <= CudaLibrary.MostSpread;

    public override bool HasShortcuts(IReadOnlyList<Spreading> given) => IsWithoutRounds(given);

    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing)
    {
        // The facts that something waits for come first, so their numbers are those of parts.
        List<Spreading> all = [.. given.Where(f => f.Uses.Count > 0), .. given.Where(f => f.Uses.Count == 0)];
        var waited = all.Count(f => f.Uses.Count > 0);
        var writers = given.SelectMany(f => f.Uses).Where(u => u.Target < 0).ToDictionary(u => u, u => recorder.Record(u.Body!));
        var form = If(all.Any(f => f.Uses.Any(u => u.Target < 0)), SpreadForm.Fences) | If(all.Any(f => f.Words >= 0), SpreadForm.Ring) | If(passing > 0 || Spreading.LinksOf(given).Count > 0, SpreadForm.Stops) | If(passing > 0, SpreadForm.Passing);
        var reads = kernels.Add(() => (IsWithoutRounds(given) ? new Fill(Role.Spread, waited, passing) { Variant = (int)form } : new(Role.Push, changed)) with
        {
            Inner = [.. all.Select(f => FactOf(f) with { Inner = [.. f.Uses.Select(UseOf)] })],
        }, writers.Values, given.Select(f => f.Rows));
        return reads with { Columns = reads.Columns.With([.. given.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)]) };

        static SpreadForm If(bool holds, SpreadForm form) => holds ? form : SpreadForm.None;

        Fill UseOf(Waiting use) => new(Role.Use, use.Start, use.Members, use.Target, all.FindIndex(f => f.Known == use.Target))
        {
            Traits = Fill.If(use.Start < 0, Traits.Own) | Fill.If(use.Members < 0, Traits.Itself) | Fill.If(use.Target >= 0, Traits.Marks),
            Lines = use.Target >= 0 ? [] : writers[use].Lines.Code,
            Sizes = use.Target >= 0 ? [] : writers[use].Sizes,
        };
    }

    // The general form.

    /// <summary>The most words of a map. Eight of them must fit in what a block shares.</summary>
    const int MostInMap = 512;

    /// <summary>The most states for which each has statements of its own.</summary>
    const int MostWrittenOut = 16;

    static StateForm FormOf(int states) => states <= 8 ? StateForm.Word : states <= 16 ? StateForm.Wide : StateForm.Each;

    static int Rounded(int bytes, bool hasWide) => hasWide ? (bytes + 7) / 8 * 2 : bytes / 4;

    public override FoldShape? ShapeOf(int states, IReadOnlyList<bool> totals)
    {
        var form = FormOf(states);
        var hasWide = totals.Contains(true) || form == StateForm.Wide;
        var bytes = totals.Sum(isWide => isWide ? 8 : 4);
        var (map, start) = (Rounded(bytes * states + form switch { StateForm.Word => 4, StateForm.Wide => 8, _ => 4 * states }, hasWide), Rounded(bytes + 4, hasWide));
        return map > MostInMap ? null : new(256 * CudaFrames.RowsInFold, map, start);
    }

    public override int KernelsInFold => 1;

    public override KernelReads AddFold(
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        // Results whose places a total decides may have less room than there are.
        var bounded = counted.Any(c => c >= 0) ? new HashSet<int>() : null;
        var begin = recorder.Record(w => [start(w)]);
        var moving = recorder.Record(w => advance(w, w.Named("s", Primitive.I32)) is var (after, amounts) ? [after, .. amounts] : []);
        var making = recorder.Record(w =>
        {
            w.Bounded = bounded;
            var (after, amounts) = finish(w, w.Named("s", Primitive.I32), [.. totals.Select((isWide, i) => w.Named($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))]);
            return [after, .. amounts];
        });
        return kernels.Add(() => new(Role.Finishing, rows, states)
        {
            Variant = (int)FormOf(states),
            Texts = [begin.Lines.Given[0], moving.Lines.Given[0], making.Lines.Given[0]],
            Inner =
            [
                Fill.Body(begin, Role.Start), Fill.Body(moving, Role.Fold), Fill.Body(making), .. (bounded ?? []).Order().Select(c => new Fill(Role.Bounded, c)),
                .. states <= MostWrittenOut ? Enumerable.Range(0, states).Select(k => new Fill(Role.Case) { Texts = [$"{k}u"] }) : [new Fill(Role.Case) { Traits = Traits.Many, Texts = ["k"] }],
                .. totals.Select((isWide, i) => new Fill(Role.Total) { Kind = isWide ? Primitive.U64 : Primitive.U32, Texts = [moving.Lines.Given[1 + i], making.Lines.Given[1 + i]] }),
                .. counted.Select((c, r) => (c, r)).Where(p => p.c >= 0).Select(p => new Fill(Role.Counted, 2 + p.r, p.c)),
            ],
        }, [begin, moving, making], rows);
    }
}
