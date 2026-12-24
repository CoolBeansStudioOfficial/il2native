using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Waiting = Canopy.Compiler.Division.Waiting;

namespace Canopy.Compiler.WebGpu;

/// <summary>
/// The WebGPU back end's kernels: what fills the frames of <see cref="WgslFrames"/>, which are WGSL over one heap of 32-bit words. A second buffer
/// holds the run's state: row counts, and where each column is and how many words it has.
/// </summary>
sealed partial class WgslKernels(KernelRecorder recorder) : CardKernels
{
    readonly DividedKernels kernels = recorder.Bodies.Kernels.Begin(recorder, 0);

    static Traits If(bool holds, Traits trait) => Fill.If(holds, trait);

    public override IReadOnlyList<string> Finish() => kernels.Texts;

    /// <summary>Adds a kernel, with whether all that it does with the heap is atomic.</summary>
    KernelReads Add(Func<Fill> kernel, IEnumerable<KernelWriter> parts, params IEnumerable<int> counts) => kernels.Add(
        () => kernel() is var made ? made with { Traits = made.Traits | If(WgslFrames.IsAtomic(made.Role, made.Variant), Traits.Atomic) } : made, parts, counts);

    public override KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = recorder.Record(body);
        return Add(() => new(Role.Apply, rows) { Inner = [Fill.Body(writer)] }, [writer]);
    }

    public override KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows, IReadOnlyList<int>? changes = null, bool isShared = false) =>
        AddStage(body, writes, -1, rows, changes, isShared);

    /// <param name="made">If the body counts what it makes: the column for that.</param>
    KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int made, int rows, IReadOnlyList<int>? changes = null, bool isShared = false)
    {
        var writer = recorder.Record(body, changes);
        return Add(() => new(Role.Stage, rows, made)
        {
            Variant = isShared ? 1 : 0, Traits = If(made >= 0, Traits.Counts), Inner = [Fill.Body(writer), .. writes.Select(c => new Fill(Role.Cleared, c))],
        }, [writer]);
    }

    public override (KernelReads Counting, KernelReads Storing) AddEmplace(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int sizes, int rows)
    {
        var counting = AddStage(
            w =>
            {
                body(w);
                w.CountMade();
            }, [], sizes, rows);
        var writer = recorder.Record(w =>
        {
            w.StoreMade(writes, body(w));
            w.CountMade();
        });
        return (counting, Add(() => new(Role.Emplace, rows) { Inner = [Fill.Body(writer)] }, [writer]));
    }

    public override (bool LeavesOut, bool GoesOver) IsPartial(Action<KernelWriter> body)
    {
        var writer = recorder.Try(body);
        return (writer.HasRequired, writer.GoesOver);
    }

    public override KernelReads AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next)
    {
        var writer = recorder.Record(w => [w.StoreKey(columns, words(w))]);
        return Add(() => new(Role.Chain, next, heads) { Texts = writer.Lines.Given, Inner = [Fill.Body(writer)] }, [writer]);
    }

    public override bool HasShortcuts(IReadOnlyList<Spreading> given) => true;

    public override KernelReads AddLinks(Func<KernelWriter, IReadOnlyList<Leaf>> link)
    {
        var writer = recorder.Record(link);
        return Add(() => new(Role.Links) { Texts = writer.Lines.Given, Inner = [Fill.Body(writer)] }, [writer]);
    }

    static IEnumerable<Fill> PartsOf(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<KernelWriter> writers) => parts.Zip(writers, (p, w) => Fill.Body(w, Role.Part, p.Rows));

    public override KernelReads AddCount(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, int numbers, int rows)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return Add(() => new(Role.Count, rows, numbers, parts.Count) { Inner = [.. PartsOf(parts, writers)] }, writers, parts.Select(p => p.Rows));
    }

    public override KernelReads AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts, int changed, int rows)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return Add(() => new(Role.Begin, rows, changed) { Inner = [.. PartsOf(parts, writers), .. facts.Select(FactOf)] }, writers, parts.Select(p => p.Rows));
    }

    static Fill FactOf(Spreading fact) => new(Role.Fact, fact.Known, fact.Words, fact.Rows, fact.Next.Count > 0 ? fact.Next[0] : -1, fact.Next.Count > 1 ? fact.Next[1] : -1)
    {
        Traits = If(fact.Uses.Count > 0, Traits.Awaited) | If(fact.Words >= 0, Traits.Valued) | If(fact.IsSmallest, Traits.Least),
    };

    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing)
    {
        // The facts that something waits for come first, so their numbers are those of parts. What a body does for a row is a function.
        List<Spreading> all = [.. given.Where(f => f.Uses.Count > 0), .. given.Where(f => f.Uses.Count == 0)];
        List<Waiting> tasks = [.. all.SelectMany(f => f.Uses).Where(u => u.Target < 0)];
        var writers = tasks.ConvertAll(u => recorder.Record(u.Body!));
        var reads = Add(() => new(Role.Push, changed)
        {
            Variant = passing > 0 ? 1 : 0, Inner = [.. all.Select(f => FactOf(f) with { Inner = [.. f.Uses.Select(UseOf)] }), .. writers.Select(w => Fill.Body(w, Role.Task))],
        }, writers, given.Select(f => f.Rows));
        return reads with { Columns = reads.Columns.With(all.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)) };

        Fill UseOf(Waiting use) => new(Role.Use, use.Start, use.Members, use.Target, use.Target >= 0 ? all.FindIndex(f => f.Known == use.Target) : tasks.FindIndex(t => ReferenceEquals(t, use)))
        {
            Traits = If(use.Start < 0, Traits.Own) | If(use.Members < 0, Traits.Itself) | If(use.Target >= 0, Traits.Marks),
        };
    }

    // The general form.

    /// <summary>The most states among which one is picked by comparing with each.</summary>
    const int MostPicked = 8;

    /// <summary>The most memory a workgroup has on every device, in words.</summary>
    const int WordsInGroup = 4096;

    public override FoldShape? ShapeOf(int states, IReadOnlyList<bool> totals)
    {
        var start = 1 + totals.Sum(isWide => isWide ? 2 : 1);
        var threads = new[] { 256, 64 }.FirstOrDefault(t => t * (states * start + start) <= WordsInGroup);
        return threads == 0 ? null : new(threads * WgslFrames.RowsInThread, states * start, start);
    }

    /// <summary>Over rows, over workgroups, and over rows again to make the results.</summary>
    public override int KernelsInFold => 3;

    public override KernelReads AddFold(
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        var shape = ShapeOf(states, totals)!;
        var begin = recorder.Record(w => [start(w)]);
        var moving = recorder.Record(w => advance(w, w.Named("s", Primitive.I32)) is var (after, amounts) ? [after, .. amounts] : []);
        var making = recorder.Record(w =>
            finish(w, w.Named("s", Primitive.I32), [.. totals.Select((isWide, i) => w.Named($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))]) is var (after, amounts) ? [after, .. amounts] : []);
        Fill Pass(Role role) => new(role, rows, states, shape.GroupRows / WgslFrames.RowsInThread, shape.StartWords, shape.GroupRows)
        {
            Texts = [begin.Lines.Given[0], moving.Lines.Given[0], making.Lines.Given[0]],
            Inner =
            [
                .. role == Role.Carrying ? [Fill.Body(begin, Role.Start)] : role == Role.Folding ? [Fill.Body(moving, Role.Fold)] : (Fill[])[Fill.Body(moving, Role.Fold), Fill.Body(making)],
                .. states <= MostPicked ? Enumerable.Range(0, states).Select(k => new Fill(Role.Case) { Texts = [$"_{k}", $"{k}u"] }) : [new Fill(Role.Case) { Traits = Traits.Many, Texts = ["[i]", "i"] }],
                .. totals.Select((isWide, i) => new Fill(Role.Total, 1 + totals.Take(i).Sum(w => w ? 2 : 1)) { Kind = isWide ? Primitive.U64 : Primitive.U32, Texts = [moving.Lines.Given[1 + i], making.Lines.Given[1 + i]] }),
            ],
        };
        var reads = Add(() => Pass(Role.Folding), [begin, moving, making], rows);
        Add(() => Pass(Role.Carrying), []);
        Add(() => Pass(Role.Finishing), []);
        return reads;
    }
}
