using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Fold = Canopy.Compiler.Rules.Fold;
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

    Primitive RegisterOf(int column) => recorder.IsWide(column) ? Primitive.U64 : Primitive.U32;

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
        var storing = Add(() => new(Role.Emplace, rows) { Inner = [Fill.Body(writer)] }, [writer]);

        // Where each row makes at most one, a card with subgroups can count and store in one pass, which the run chooses.
        var words = writes.Sum(c => recorder.IsWide(c) ? 2 : 1);
        AddedOnePass = words is > 0 and <= MostKeptWords && !IsPartial(w => body(w)).GoesOver;
        if (AddedOnePass)
        {
            var kept = recorder.Record(w => w.KeepWords(writes, body(w)));
            Add(() => new(Role.Compact, rows) { Variant = words, Inner = [Fill.Body(kept), .. writes.Select(c => new Fill(Role.Delayed, c) { Kind = RegisterOf(c) })] }, [kept]);
        }

        return (counting, storing);
    }

    /// <summary>The most words of a row that a thread keeps for sixteen rows.</summary>
    const int MostKeptWords = 8;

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
        Traits = If(fact.IsAwaited, Traits.Awaited) | If(fact.IsSmallest, Traits.Least),
    };

    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing, int variant, bool inRounds)
    {
        // What a body does for a row is a function.
        List<Spreading> all = [.. given.OrderBy(f => f.Number)];
        List<Waiting> tasks = [.. all.SelectMany(f => f.Uses).Where(u => u.Target < 0)];
        var writers = tasks.ConvertAll(u => recorder.Record(u.Body!));
        var reads = Add(() => new(Role.Push, changed)
        {
            Variant = ((SpreadForm)variant).HasFlag(SpreadForm.Passing) ? 1 : 0, Inner = [.. all.Select(f => FactOf(f) with { Inner = [.. f.Uses.Select(UseOf)] }), .. writers.Select(w => Fill.Body(w, Role.Task))],
        }, writers, given.Select(f => f.Rows));
        return reads with { Columns = reads.Columns.With(all.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)) };

        Fill UseOf(Waiting use) => new(Role.Use, use.Start, use.Members, use.Target, use.Target >= 0 ? all.FindIndex(f => f.Known == use.Target) : tasks.FindIndex(t => ReferenceEquals(t, use)));
    }

    // The general form.

    /// <summary>Over rows, over workgroups, and over rows again to make the results.</summary>
    public override (KernelReads Reads, int Kernels) AddFold(
        IReadOnlyList<FoldPass> passes,
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        var (wide, narrow) = (totals.Count(isWide => isWide), totals.Count(isWide => !isWide));
        var (groupRows, startWords) = (Fold.GroupRows(Target.WebGpu, states, wide, narrow), Fold.StartWords(Target.WebGpu, wide, narrow));
        var begin = recorder.Record(w => [start(w)]);
        var moving = recorder.Record(w => advance(w, w.Named("s", Primitive.I32)) is var (after, amounts) ? [after, .. amounts] : []);
        var making = recorder.Record(w =>
            finish(w, w.Named("s", Primitive.I32), [.. totals.Select((isWide, i) => w.Named($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))]) is var (after, amounts) ? [after, .. amounts] : []);
        Fill Pass(Role role) => new(role, rows, states, groupRows / Fold.WgslRowsInThread, startWords, groupRows)
        {
            Texts = [begin.Lines.Given[0], moving.Lines.Given[0], making.Lines.Given[0]],
            Inner =
            [
                .. passes.Where(p => p.Pass == role).Select(p => BodyOf(p.Body)),
                .. Fold.IsWrittenOut(Target.WebGpu, states) ? Enumerable.Range(0, states).Select(k => new Fill(Role.Case) { Texts = [$"_{k}", $"{k}u"] }) : [new Fill(Role.Case) { Traits = Traits.Many, Texts = ["[i]", "i"] }],
                .. totals.Select((isWide, i) => new Fill(Role.Total, 1 + totals.Take(i).Sum(w => w ? 2 : 1)) { Kind = isWide ? Primitive.U64 : Primitive.U32, Texts = [moving.Lines.Given[1 + i], making.Lines.Given[1 + i]] }),
            ],
        };
        Fill BodyOf(Role body) => Fill.Body(body == Role.Start ? begin : body == Role.Fold ? moving : making, body);
        List<Role> roles = [.. passes.Select(p => p.Pass).Distinct()];
        var reads = Add(() => Pass(roles[0]), [begin, moving, making], rows);
        foreach (var role in roles.Skip(1)) Add(() => Pass(role), []);
        return (reads, roles.Count + InOnePass());

        // If there is one state and rows are only counted, a card with subgroups can find each result in one pass, as it does what a rule leaves out. Which
        // way it goes the run chooses.
        int InOnePass()
        {
            if (states != 1 || wide > 0 || narrow == 0 || counted.Any(c => c < 0)) return 0;
            var all = counted.Select(total =>
            {
                var columns = new List<int>();
                return (Kept: recorder.Record(w => OnlyOne(w, total, columns)), Columns: columns);
            }).ToList();
            if (all.Any(one => WordsOf(one.Columns) is not (> 0 and <= MostKeptWords))) return 0;
            foreach (var (kept, columns) in all)
                Add(() => new(Role.Compact, rows) { Variant = WordsOf(columns), Inner = [Fill.Body(kept), .. columns.Select(c => new Fill(Role.Delayed, c) { Kind = RegisterOf(c) })] }, [kept]);

            return counted.Count;
        }

        int WordsOf(IEnumerable<int> columns) => columns.Sum(c => recorder.IsWide(c) ? 2 : 1);

        void OnlyOne(KernelWriter w, int total, List<int> columns)
        {
            var state = w.Named("0i", Primitive.I32);
            List<Leaf> sums = [.. totals.Select((_, i) => w.Named($"sum{i}", Primitive.I32))];
            // A row is kept and counted under one condition. Where the two had one each, the same one, a filter that keeps 1 % of 10 M rows took 8 % longer.
            List<(int Column, Leaf Value)> stored = [];
            w.OnlyAt = (sums[total], stored);
            var (_, amounts) = finish(w, state, sums);
            columns.AddRange(stored.Select(s => s.Column));
            w.When(w.Op(BinaryKind.NotEqual, amounts[total], w.Int(0)), () => w.KeepWords(columns, [.. stored.Select(s => s.Value)]));
        }
    }
}
