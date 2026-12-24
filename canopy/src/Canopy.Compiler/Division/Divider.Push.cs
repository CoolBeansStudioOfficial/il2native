using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Rounds = Canopy.Parallel.Rounds;
using SpreadFact = Canopy.Parallel.SpreadFact;
using SpreadLink = Canopy.Parallel.SpreadLink;

namespace Canopy.Compiler.Division;

/// <summary>
/// Repeats whose facts only say that something is so of a row. A fact is one bit for each row that could have it. Before the first round
/// every rule's rows are put together by the fact they wait for. Then a round visits only what waits for something new,
/// so all rounds together look at each row about once, however many rounds there are.
/// </summary>
sealed partial class Divider
{
    /// <summary>One place where a rule reads a growing fact.</summary>
    /// <param name="Read">How it reads it, or null if it goes through the facts themselves.</param>
    sealed record Wait(string Fact, FactOf? Read);

    /// <summary>What each rule waits for, or null if a rule must know one growing fact to find out which other it needs.</summary>
    static Dictionary<Rule, IReadOnlyList<Wait>>? WaitsOf(Repeat repeat, Dictionary<string, Growing> growing)
    {
        var all = new Dictionary<Rule, IReadOnlyList<Wait>>();
        foreach (var step in repeat.Rules)
        {
            if (Reads(step.Output, growing)) return null;
            var (from, steps) = StepsOf(step.Rows, growing)!.Value;
            List<Wait> waits = from is Scan scan && growing.ContainsKey(scan.Table) ? [new(scan.Table, null)] : [];
            var open = OpenVariables(steps, growing);
            foreach (var read in Nodes.All(step.Rows).OfType<FactOf>().Where(f => growing.ContainsKey(f.Fact)).Distinct())
            {
                if (IsOpen(read.Row, open, growing)) return null;
                waits.Add(new(read.Fact, read));
            }

            all.Add(step, waits);
        }

        return all;
    }

    static bool IsOpen(object part, HashSet<int> open, Dictionary<string, Growing> growing) => Reads(part, growing) || VariablesOf([part]).Overlaps(open);

    /// <summary>The variables whose value depends on growing facts.</summary>
    static HashSet<int> OpenVariables(IReadOnlyList<Relation> steps, Dictionary<string, Growing> growing)
    {
        var open = new HashSet<int>();
        foreach (var part in steps)
        {
            if (part is Let let && IsOpen(let.Value, open, growing)) open.Add(let.Variable.Id);
            if (part is Present present && IsOpen(present.Optional, open, growing)) open.Add(present.Value.Id);
        }

        return open;
    }

    /// <summary>Whether a condition is false as long as nothing is known.</summary>
    static bool NeedsAny(Expr condition, Dictionary<string, Growing> growing) => condition switch
    {
        FactOf fact => growing.ContainsKey(fact.Fact),
        Binary { Kind: BinaryKind.And } both => NeedsAny(both.Left, growing) || NeedsAny(both.Right, growing),
        _ => false,
    };

    void Push(Repeat repeat, Dictionary<string, Growing> growing, Dictionary<Rule, IReadOnlyList<Wait>> waits)
    {
        // The rows of rules that begin with the facts themselves are the rows that could have them.
        var frames = repeat.Rules.ToDictionary(r => r, r =>
        {
            var from = StepsOf(r.Rows, growing)!.Value.From;
            return Reads(from, growing) && from is Scan scan
                ? new(KeyRows(growing[scan.Table].Fact), new() { [scan.Row.Id] = new(scan.Row.Type, []) })
                : Rows(from, VariablesOf([r]));
        });
        var (news, rounds, changed) = (Count(), Count(), Column());
        Fill(changed, One, 0);
        var bits = new Dictionary<string, (int Rows, int Words, int Known, List<int> Next, List<Waiting> Uses, int Values)>();
        foreach (var fact in growing.Values)
        {
            var (rows, words) = (KeyRows(fact.Fact), Count());
            Command(CommandKind.Quotient, rows, 32, words);
            bits.Add(fact.Fact.Name, (rows, words, Column(), [], [], fact.IsFlag ? -1 : Column()));
            Fill(bits[fact.Fact.Name].Known, words, 0);
            var columns = ColumnsFor(fact.Fact);
            if (Nodes.All(repeat).OfType<Scan>().Any(s => s.Table == fact.Fact.Name)) Command(CommandKind.Scatter, RowNumber, RowNumber, rows, rows, columns[0][0], 0);
            if (!fact.IsFlag) Fill(bits[fact.Fact.Name].Values, rows, fact.Fact.Combine == Combining.Min ? -1 : 0);
            layouts.Tables.Add(fact.Fact.Name, new(fact.Fact, rows, columns) { Bits = bits[fact.Fact.Name].Known, Words = bits[fact.Fact.Name].Values });
        }

        var passing = new List<Passing>();
        foreach (var step in repeat.Rules)
            foreach (var wait in waits[step])
            {
                var waiting = Prepare(step, wait);
                bits[wait.Fact].Uses.Add(waiting);
                if (isGpu && waits[step].Count == 1 && LinkOf(step, wait, frames[step], growing, (w, isKnown) => Walk(w, step, isKnown ? wait : null, !isKnown)) is { } link)
                    passing.Add(new(bits[wait.Fact].Known, bits[((Emit)step.Output).Fact].Known, frames[step].Rows, waiting.Members, link));
            }

        foreach (var fact in bits.Values.Where(f => f.Uses.Count > 0 && isGpu))
            for (var i = 0; i < 2; i++)
            {
                fact.Next.Add(Column());
                Fill(fact.Next[i], fact.Words, 0);
            }

        List<Spreading> spreading = [.. bits.Select(f => new Spreading(f.Value.Rows, f.Value.Known, f.Value.Next, f.Value.Uses, f.Value.Values, growing[f.Key].Fact.Combine == Combining.Min))];
        int[] marks = [.. spreading.SelectMany(f => f.Next.Prepend(f.Known).Concat(f.Words < 0 ? [] : [f.Words]))];

        // What is so from the start: what other rules found, and what these find without knowing anything.
        var first = growing.Values.SelectMany(f => produced[f.Fact.Name].Select(p =>
            (p.Rows, (Action<KernelWriter>)(w =>
            {
                if (f.IsFlag) w.SetBit(w.Bool(true), bits[f.Fact.Name].Known, w.Column(p.Columns[0]));
                else w.SetWord(w.Bool(true), bits[f.Fact.Name].Known, w.Column(p.Columns[0]), w.Words(w.Read(SourcesOf(f.Fact, p.Columns)[1]))[0]);
            })))).ToList();
        foreach (var step in repeat.Rules)
        {
            var (from, steps) = StepsOf(step.Rows, growing)!.Value;
            if (Reads(from, growing) || steps.OfType<Filter>().Any(f => NeedsAny(f.Condition, growing))
                || steps.OfType<Present>().Any(p => p.Optional is FactOf fact && growing.ContainsKey(fact.Fact))) continue;
            first.Add((frames[step].Rows, w =>
            {
                w.Bind(frames[step].Variables);
                Mark(w, step, null);
            }));
        }

        if (first.Count > 0)
        {
            var all = Count();
            foreach (var part in first) Command(CommandKind.Tally, all, part.Rows);
            var (reads, looked) = isGpu ? card.AddFirst(first, spreading, changed, all) : cpu.AddFirst(first, spreading);
            Command(CommandKind.Mark, kernels++, all, reads, looked, marks, changed);
        }

        // On a processor the best values are gone on with first, if none can lead to a better one.
        var preferred = !isGpu && growing.Values.All(f => !f.IsFlag) && PreferenceOf(repeat, growing) is var (_, improving) ? improving : -1;

        void Go()
        {
            // Along links that change values shortcuts are found once. Only whether something is so can be learned from any row far away.
            var links = Spreading.LinksOf(spreading).Select(l => new SpreadLink(l.From, l.Start, l.Members, l.To)).ToList();
            var numbers = spreading.ConvertAll(f => f.Known);
            List<Passing> passed = spreading.Any(f => f.Words >= 0) && card.HasShortcuts(spreading) ? [.. passing.Where(p => spreading[numbers.IndexOf(p.To)].Uses.Count > 0)] : [];
            var (reads, looked) = isGpu ? card.AddPush(spreading, changed, passed.Count) : cpu.AddPush(spreading);
            var kernel = kernels++;
            foreach (var list in passed)
            {
                var needs = card.AddLinks(list.Link);
                (reads, looked) = (reads.With(needs.Columns), looked.With(needs.Counts).With([list.Rows]));
                links.Add(new(numbers.IndexOf(list.From), -1, list.Members, numbers.IndexOf(list.To), kernels++, list.Rows));
            }

            Command(CommandKind.Push, kernel, spreading.Where(f => f.Uses.Count > 0).Select(f => f.Rows), reads, looked, marks, changed, news, rounds, 4,
                spreading.Select(f => new SpreadFact(f.Words, f.IsSmallest, f.Rows, f.Known, f.Next.Append(-1).First(), f.Next.Count == 0 ? -1 : f.Next[^1])).ToList(), isGpu ? links : [], preferred);
        }

        if (spreading.Any(f => f.Uses.Count > 0))
        {
            if (!isGpu) Go();
            else
                Loop(0, Rounds.Waits, () =>
                {
                    Go();
                    Command(CommandKind.Break, new List<int> { news });
                });
        }

        // At the end every row that ever marked something still would. Counting them means looking at all rows again, and
        // keeping them until then, so only an unsolved program does it.
        var counted = IsSolved ? [.. repeat.Rules.Select(_ => -1)] : CountOf([.. repeat.Rules.Select(step => (frames[step].Rows, (Func<KernelWriter, Leaf>)(w =>
        {
            w.Bind(frames[step].Variables);
            return Walk(w, step, null, false);
        })))]);
        for (var i = 0; i < repeat.Rules.Count; i++)
            rules.Add((repeat.Rules[i].Name, counted[i], RowNumber, waits[repeat.Rules[i]].Count > 0 ? rounds : One));
        foreach (var fact in growing.Values)
        {
            var (kept, index) = (Count(), Column());
            Command(CommandKind.Unpack, bits[fact.Fact.Name].Known, bits[fact.Fact.Name].Words, kept, index);
            IReadOnlyList<int> values = fact.IsFlag ? [] : ColumnsFor(fact.Fact)[fact.Fact.Keys];
            if (!fact.IsFlag) Apply(new(kept, NoVariables), values, w => w.Store(values, w.FromWord(fact.Fact.Columns[fact.Fact.Keys].Type, w.ColumnAt(bits[fact.Fact.Name].Values, w.Column(index), Primitive.U32))));
            produced[fact.Fact.Name] = [(kept, [index, .. values])];
            finished.Add(fact.Fact.Name);
            layouts.Tables.Remove(fact.Fact.Name);
        }

        // Whether a rule's row gives something. It may take what it waits for as known, or leave out all that is still open.
        Leaf Walk(KernelWriter w, Rule step, Wait? known, bool onlyFinished)
        {
            var (from, steps) = StepsOf(step.Rows, growing)!.Value;
            var open = OpenVariables(steps, growing);
            if (known?.Read is { } read) w.Suppose(read);
            var holds = from is Scan scan && growing.ContainsKey(scan.Table) && known is not { Read: null } && !onlyFinished
                ? w.Bit(bits[scan.Table].Known, w.Here)
                : w.Bool(true);
            foreach (var part in steps)
            {
                switch (part)
                {
                    case Filter filter when !onlyFinished || !IsOpen(filter.Condition, open, growing):
                        holds = w.Op(BinaryKind.And, holds, w.Evaluate(filter.Condition).Only);
                        break;
                    case Let let when !onlyFinished || !open.Contains(let.Variable.Id): w.Define(let.Variable.Id, w.Evaluate(let.Value)); break;
                    case Present present when !onlyFinished || !open.Contains(present.Value.Id):
                        var optional = w.Evaluate(present.Optional);
                        holds = w.Op(BinaryKind.And, holds, optional.Leaves[0]);
                        w.Define(present.Value.Id, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
                        break;
                }
            }

            return holds;
        }

        void Mark(KernelWriter w, Rule step, Wait? known)
        {
            var holds = Walk(w, step, known, false);
            var emit = (Emit)step.Output;
            if (growing[emit.Fact].IsFlag) w.SetBit(holds, bits[emit.Fact].Known, w.Evaluate(emit.Columns[0]).Only);
            else w.SetWord(holds, bits[emit.Fact].Known, w.Evaluate(emit.Columns[0]).Only, w.Words(w.Evaluate(emit.Columns[1]))[0]);
        }

        // What the body reads of its rows is laid out in the order in which they are visited, so that it is read one after another.
        Action<KernelWriter> InOrder(Rule step, Frame frame, int key, int members)
        {
            const int Most = 6;
            var read = Nodes.All(step).OfType<ColumnOf>().Distinct()
                .Where(c => c.Row is Local row && frame.Variables.TryGetValue(row.Id, out var source) && source.Columns.Count == 0 && !growing.ContainsKey(c.Table)).Take(Most).ToList();
            if (read.Count == 0) return Body;
            var waiting = CountOf(frame.Rows, w => IsRow(w, w.Column(key)));
            var laid = read.ConvertAll(c => ColumnsFor(c.Type));
            var row = new Local(read[0].Row.Type, -1);
            Apply(new(waiting, new() { [row.Id] = new(row.Type, [members]) }), [.. laid.SelectMany(c => c)], w =>
            {
                for (var i = 0; i < read.Count; i++) w.Store(laid[i], w.Evaluate(read[i] with { Row = row }));
            });
            return w =>
            {
                for (var i = 0; i < read.Count; i++) w.Suppose(read[i], w.ReadAt(new(read[i].Type, laid[i]), w.Member));
                Body(w);
            };

            void Body(KernelWriter w)
            {
                w.Bind(frame.Variables);
                Mark(w, step, null);
            }
        }

        // Puts a rule's rows together by what they wait for. If that is all they wait for, what they mark is known now.
        Waiting Prepare(Rule step, Wait wait)
        {
            var frame = frames[step];
            var emit = (Emit)step.Output;
            var isLast = waits[step].Count == 1 && growing[emit.Fact].IsFlag && growing[wait.Fact].IsFlag;
            var isOwn = wait.Read is null || (wait.Read.Row is Local row && frame.Variables.TryGetValue(row.Id, out var source) && source.Columns.Count == 0);
            var target = isLast ? bits[emit.Fact].Known : -1;
            Action<KernelWriter>? body = isLast ? null : w =>
            {
                w.Bind(frame.Variables);
                Mark(w, step, null);
            };
            var isOnly = waits[step].Count == 1;
            if (isOwn && !isLast) return new(-1, -1, target, body, isOnly);
            var (key, value) = (isOwn ? -1 : Column(), isLast ? Column() : RowNumber);
            Apply(frame, [.. new[] { key, value }.Where(c => c >= 0)], w =>
            {
                var holds = Walk(w, step, isLast ? wait : null, onlyFinished: !isLast);
                if (key >= 0) w.Store(key, w.If(holds, w.Evaluate(wait.Read!.Row).Only, w.Int(-1)));
                if (value >= 0) w.Store(value, w.If(holds, w.Evaluate(emit.Columns[0]).Only, w.Int(-1)));
            });
            if (isOwn) return new(-1, value, target, body, isOnly);
            var (start, members) = (Column(), Column());
            Command(CommandKind.Gather, key, value, frame.Rows, layouts.Tables[((RefType)growing[wait.Fact].Fact.Columns[0].Type).Table].Rows, start, members);
            return new(start, members, target, isLast ? null : InOrder(step, frame, key, members), isOnly);
        }
    }
}
