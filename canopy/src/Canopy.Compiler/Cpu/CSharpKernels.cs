using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Waiting = Canopy.Compiler.Division.Waiting;

namespace Canopy.Compiler.Cpu;

/// <summary>The CPU back end's kernels and row functions, as C# over columns: what fills the frames of <see cref="CpuFrames"/>.</summary>
/// <param name="depth">How deep the methods are.</param>
sealed class CSharpKernels(KernelRecorder recorder, int depth) : TargetKernels
{
    readonly DividedKernels kernels = recorder.Bodies.Kernels.Begin(recorder, depth);

    /// <summary>The columns of starts whose places the runtime chooses.</summary>
    public HashSet<int> Indexes => recorder.Indexes;

    /// <summary>The methods, named K0, K1 and so on.</summary>
    public string Finish() => string.Concat(kernels.Texts);

    static Traits If(bool holds, Traits trait) => Fill.If(holds, trait);

    /// <summary>What a body does for several rows at a time, if it can.</summary>
    static IEnumerable<Fill> VectorsOf(KernelWriter body) => body.Lines.Vectors is { } lines ? [new Fill(Role.Vectors) { Lines = lines }] : [];

    /// <summary>Adds a kernel, and returns the columns and the row counts it reads.</summary>
    public override KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows) => Apply(recorder.Record(body, of: BodyKind.Apply));

    /// <summary>Rows change columns that are there, and only there.</summary>
    public KernelReads AddUpdate(Action<KernelWriter> body, IReadOnlyList<int> changes) => Apply(recorder.Record(body, changes));

    KernelReads Apply(KernelWriter writer)
    {
        return kernels.Add(() => new(Role.Apply)
        {
            Traits = If(writer.CanStop, Traits.Stops),
            Inner = [Fill.Body(writer), .. VectorsOf(writer)],
        }, [writer]);
    }

    /// <summary>Adds a kernel that goes over the rows of several parts, one part after another.</summary>
    public KernelReads AddSweep(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<int> marks, bool isCount)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return kernels.Add(() => new(Role.Parts, marks[0]) { Traits = If(isCount, Traits.Counts), Inner = [.. PartsOf(parts, writers)] }, writers, parts.Select(p => p.Rows));
    }

    static IEnumerable<Fill> PartsOf(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<KernelWriter> writers) => parts.Zip(writers, (p, w) => Fill.Body(w, Role.Part, p.Rows));

    static Dictionary<int, (int Fact, Spreading Spreads)> Numbered(IReadOnlyList<Spreading> facts) =>
        facts.Select((f, i) => (f, i)).ToDictionary(p => p.f.Known, p => (p.f.IsAwaited ? p.i : -1, p.f));

    static Fill FactOf(Spreading fact) => new(Role.Fact, fact.Known, fact.Words, fact.Rows) { Traits = If(fact.IsAwaited, Traits.Awaited) };

    /// <summary>Adds a kernel that marks what is so before anything spreads.</summary>
    public override KernelReads AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts, int changed, int rows)
    {
        var spreads = Numbered(facts);
        var writers = parts.Select(p => recorder.Record(p.Body, spreads: spreads)).ToList();
        return kernels.Add(() => new(Role.Parts) { Inner = [.. PartsOf(parts, writers), .. facts.Select(FactOf)] }, writers, parts.Select(p => p.Rows).Concat(facts.Select(f => f.Rows)));
    }

    /// <summary>Adds a kernel that goes on with one fact after another until none is left, or until it has looked at enough rows.</summary>
    public override KernelReads AddCount(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, int numbers, int rows) => AddSweep(parts, [numbers], isCount: true);

    public override KernelReads AddPush(IReadOnlyList<Spreading> facts, int changed, int passing, int variant, bool inRounds)
    {
        var spreads = Numbered(facts);
        var writers = facts.SelectMany(f => f.Uses.Where(u => u.Body is not null).Select(u => (Fact: f, Use: u))).ToDictionary(p => p.Use, p => recorder.Record(w =>
        {
            w.Taken = (p.Fact.Known, p.Fact.Words);
            p.Use.Body!(w);
        }, spreads: spreads));
        var reads = kernels.Add(() => new(Role.Push) { Inner = [.. facts.Select(f => FactOf(f) with { Inner = [.. f.Uses.Select(UseOf)] }), .. facts.SelectMany((f, i) => f.Uses.Where(u => u.Start >= 0).SelectMany(u => ListedBy(u).Select(c => new Fill(Role.Listed, i, u.Start, c))))] }, writers.Values, facts.Select(f => f.Rows));
        return reads with { Columns = reads.Columns.With([.. facts.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Concat(facts.Where(f => f.IsAwaited).Select(f => f.Words)).Where(c => c >= 0)]) };

        // What its lines read in the order of the list, or the list itself.
        IEnumerable<int> ListedBy(Waiting use) => use.Target < 0 && writers[use].Listed is { Count: > 0 } listed ? listed : use.Members >= 0 ? [use.Members] : [];

        Fill UseOf(Waiting use) => new(Role.Use, use.Start, use.Members, use.Target, use.Target >= 0 ? spreads[use.Target].Fact : 0)
        {
            Lines = use.Target >= 0 ? [] : writers[use].Lines.Code,
            Traits = If(use.Target < 0 && writers[use].Lines.Code.Any(l => l.Operands.Any(o => IsOfRow(o.Text))), Traits.Numbered),
        };

        // Whether something says which row it is at. If nothing does, as where all columns are in the order of the list, no loop reads that number for each link.
        static bool IsOfRow(string text)
        {
            for (var at = text.IndexOf('i'); at >= 0; at = text.IndexOf('i', at + 1))
                if ((at == 0 || !IsOfName(text[at - 1])) && (at + 1 == text.Length || !IsOfName(text[at + 1]))) return true;
            return false;
        }

        static bool IsOfName(char one) => char.IsLetterOrDigit(one) || one == '_';
    }

    /// <summary>
    /// Adds a merged kernel. Its body makes rows by giving a list of values for the columns that are written, inside
    /// whatever loops it began.
    /// </summary>
    public KernelReads AddStream(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, IReadOnlyList<int> changes)
    {
        var writer = recorder.Record(w => w.Make(-1, body(w), writes), changes, changes.Count == 0 ? BodyKind.Stream : BodyKind.ChangingStream);
        return kernels.Add(() => new(Role.Stream) { Inner = [Fill.Body(writer), .. VectorsOf(writer), .. writes.Select(c => new Fill(Role.Write, c))] }, [writer]);
    }

    /// <summary>Adds a merged kernel whose rows all become one, which it adds at the end, or one for each row that it goes over.</summary>
    public KernelReads AddTotal(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int how, bool isOfRow)
    {
        var writer = recorder.Record(w => w.PutTogether(how, body(w), isOfRow), [], BodyKind.Stream);
        return kernels.Add(() => new(Role.Stream) { Traits = If(isOfRow, Traits.Totals), Inner = [Fill.Body(writer), .. writes.Select(c => new Fill(Role.Write, c))] }, [writer]);
    }

    /// <summary>
    /// Adds a kernel of the general form. Its body goes over one row, or over the range of one, and changes the leaves
    /// that are carried.
    /// </summary>
    /// <param name="carried">The kinds of what is carried from outside, and how each begins at the very first row.</param>
    /// <param name="writes">The columns of each result, null for one that writes bytes, or none for one that stores its rows itself.</param>
    /// <param name="stored">The columns that results store themselves.</param>
    /// <param name="mayBeVectors">Whether it may go over several rows at a time.</param>
    public KernelReads AddAlong(
        IReadOnlyList<Primitive> carried, Func<KernelWriter, IReadOnlyList<Leaf>> begin, Action<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<IReadOnlyList<int>?> writes, IReadOnlyCollection<int> stored,
        bool mayBeVectors = false)
    {
        var starts = recorder.Record(begin);
        var writer = recorder.Record(w => body(w, State(w, "s", carried)), stored, BodyKind.Along, isPlain: mayBeVectors);
        return kernels.Add(() => new(Role.Along)
        {
            Inner =
            [
                Fill.Body(writer), .. VectorsOf(writer), .. carried.Select(kind => new Fill(Role.State) { Kind = kind }),
                .. writes.Select(columns => new Fill(Role.Result) { Traits = If(columns is null, Traits.Writes) | If(columns is { Count: > 0 }, Traits.Stacked), Inner = [.. (columns ?? []).Select(c => new Fill(Role.Write, c))] }),
                .. starts.Lines.Given.Count > 0 ? [Fill.Body(starts, Role.Start) with { Inner = [.. starts.Lines.Given.Select(g => new Fill(Role.Given) { Texts = [g] })] }] : (Fill[])[],
            ],
        }, [writer, starts]);
    }

    /// <summary>What is known of a row, which the kernel around a body has names for and changes.</summary>
    static IReadOnlyList<Leaf> State(KernelWriter w, string name, IReadOnlyList<Primitive> kinds) => [.. kinds.Select((kind, i) => w.Variable($"{name}{i}", kind))];

    /// <summary>What is known of a row, with what it begins as and what it is after a body.</summary>
    static IEnumerable<Fill> StatesOf(IReadOnlyList<int> known, IReadOnlyList<Primitive> kinds, KernelWriter first, KernelWriter next) =>
        kinds.Select((kind, i) => new Fill(Role.State, known[i]) { Kind = kind, Texts = [first.Lines.Given[i], next.Lines.Given[i]] });

    /// <summary>
    /// Adds a kernel that solves rows from their parents'. See <see cref="Canopy.Compiler.Division"/>'s command Climb.
    /// </summary>
    /// <param name="begin">What a row without a parent gets.</param>
    /// <param name="step">What is known after a row, from what is known before it. Stores what is wanted of both.</param>
    /// <param name="known">The columns of what is known after each row, which its children read.</param>
    public KernelReads AddClimb(
        int link, int done, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> step)
    {
        var starts = recorder.Record(begin);
        starts.Prefix = "b";
        var writer = recorder.Record(w =>
        {
            w.BeginSeveral();
            return step(w, State(w, "s", kinds));
        });

        // The kernel itself sees to where the first part of a state goes, and when.
        writer.EndSeveral(column => column != known[0]);
        return kernels.Add(() => new(Role.Climb, link, done) { Inner = [Fill.Body(starts, Role.Start), Fill.Body(writer), .. StatesOf(known, kinds, starts, writer)] }, [writer, starts]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children. It begins at rows without any and climbs, and whoever solves the last
    /// child of a row goes on with that row.
    /// </summary>
    /// <param name="fold">Combines what is known of the children before one with that one.</param>
    public KernelReads AddAscend(
        int link, int waits, int start, int members, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> fold, Action<KernelWriter, IReadOnlyList<Leaf>> step)
    {
        var starts = recorder.Record(begin);
        starts.Prefix = "b";
        var folding = recorder.Record(w => fold(w, State(w, "s", kinds), [.. kinds.Select((kind, i) => w.Named($"a{i}", kind))]));
        folding.Prefix = "f";
        var writer = recorder.Record(w => step(w, [.. kinds.Select((kind, i) => w.Named($"s{i}", kind))]));
        return kernels.Add(
            () => new(Role.Ascend, link, waits, start, members) { Inner = [Fill.Body(starts, Role.Start), Fill.Body(folding, Role.Fold), Fill.Body(writer), .. StatesOf(known, kinds, starts, folding)] }, [starts, folding, writer]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children, whose states may be combined in any order. If parents come before
    /// or after all their children, one core goes over the rows once. Otherwise it climbs from those without children.
    /// </summary>
    /// <param name="step">Stores what a row has, given the number of its children's state, and gives the number of its own.</param>
    /// <param name="isOwnFirst">Whether a row makes of a state that together with what it makes of the start, and nobody asks for the state before it.</param>
    public KernelReads AddRise(int link, int words, IReadOnlyList<int> writes, int states, IReadOnlyList<int> combined, int start, bool isOwnFirst, Func<KernelWriter, Leaf, Leaf> step)
    {
        var writer = recorder.Record(w => [step(w, w.Named("state", Primitive.I32))]);

        // The same again, but it stores nothing.
        var going = recorder.Record(w =>
        {
            w.BeginSeveral();
            return [step(w, w.Named("state", Primitive.I32))];
        });
        going.EndSeveral(_ => false);
        going.Prefix = "b";
        const int Bits = 3;
        var table = Enumerable.Range(0, 1 << 2 * Bits).Select(i => (A: i >> Bits, B: i & (1 << Bits) - 1)).Select(p => p.A < states && p.B < states ? combined[p.A * states + p.B] : 0);
        return kernels.Add(() => new(Role.Rise, link, words, start) { Texts = [string.Join(", ", table), writer.Lines.Given[0], going.Lines.Given[0], isOwnFirst ? "true" : "false"], Inner = [Fill.Body(writer), Fill.Body(going, Role.Start)] }, [writer, going]);
    }
}
