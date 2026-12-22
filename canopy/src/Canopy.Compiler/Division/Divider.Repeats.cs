using System.Runtime.CompilerServices;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>
/// What repeats need however they are divided. Each round first combines what the last one produced with what was known,
/// which leaves the facts that are new. Then each rule runs once for each place where it reads a growing fact, with only the
/// new facts there. When nothing was new, the repeat is finished.
/// </summary>
sealed partial class Divider
{
    /// <summary>A fact while its repeat runs.</summary>
    sealed class Growing(FactTable fact)
    {
        public FactTable Fact => fact;

        /// <summary>Whether it only says that something is so of a row.</summary>
        public bool IsFlag => fact.AtMostOnePerRow && fact.Combine == Combining.Any && fact.Columns.Count == fact.Keys;

        /// <summary>What rules produced since the last time it was combined.</summary>
        public (int Rows, IReadOnlyList<int> Columns) Candidates { get; set; }

        /// <summary>What is known.</summary>
        public (int Rows, IReadOnlyList<int> Columns) Known { get; set; }

        /// <summary>The new facts, as places in the table.</summary>
        public (int Rows, int Place) New { get; set; }

        /// <summary>The rows whose fact is new, once each.</summary>
        public (int Rows, int Row) Changed { get; set; }

        public List<(int Rows, IReadOnlyList<int> Columns)> Parts { get; } = [];
    }

    /// <summary>The rows of something finished, found by a row they refer to.</summary>
    /// <param name="First">For each row that may be referred to, where its referrers begin.</param>
    /// <param name="Rows">The numbers of the rows, those with one reference together.</param>
    sealed record Referrers(Relation Leaf, int First, int Count, int Rows);

    sealed class SameObject : IEqualityComparer<Relation>
    {
        public bool Equals(Relation? x, Relation? y) => ReferenceEquals(x, y);

        public int GetHashCode(Relation relation) => RuntimeHelpers.GetHashCode(relation);
    }

    /// <summary>Relations whose rows are known already, or that are to give only some of their rows.</summary>
    readonly Dictionary<Relation, Frame> ready = new(new SameObject());

    void Run(Repeat repeat)
    {
        // On a graphics card facts that only say that something is so spread as bits, if it is known beforehand what waits
        // for each. Everything else grows.
        if (isGpu)
        {
            var growing = repeat.Grows.ToDictionary(f => f, f => new Growing((FactTable)plan.Contents.Tables.First(t => t.Name == f)));
            if (CanSpread(repeat, growing) && WaitsOf(repeat, growing) is { } waits)
            {
                Push(repeat, growing, waits);
                return;
            }
        }

        Grow(repeat);
    }

    static bool CanSpread(Repeat repeat, Dictionary<string, Growing> growing) =>
        growing.Values.All(f => f.IsFlag) && repeat.Rules.All(r => StepsOf(r.Rows, growing) is not null);

    /// <summary>What a rule does to each row by itself, after something finished or a growing fact. Null if it does more than that.</summary>
    static (Relation From, IReadOnlyList<Relation> Steps)? StepsOf(Relation rows, Dictionary<string, Growing> growing)
    {
        var steps = new List<Relation>();
        while (rows is not Unit && Reads(rows, growing) && rows is not Scan)
        {
            steps.Insert(0, rows);
            switch (rows)
            {
                case Filter filter: rows = filter.Input; break;
                case Let let: rows = let.Input; break;
                case Present present: rows = present.Input; break;
                default: return null;
            }
        }

        return (rows, steps);
    }

    /// <summary>Facts whose rows are already in order and different.</summary>
    readonly HashSet<string> finished = [];

    void Produce(Rule step, Dictionary<string, Growing> growing)
    {
        var part = Emitted(step, (Emit)step.Output);
        growing[((Emit)step.Output).Fact].Parts.Add(part);
        Command("Tally", rules[rule].Rows, part.Rows);
    }

    static bool Reads(object part, Dictionary<string, Growing> growing) => Nodes.All(part).Any(n => n switch
    {
        Scan scan => growing.ContainsKey(scan.Table),
        FactOf fact => growing.ContainsKey(fact.Fact),
        ColumnOf column => growing.ContainsKey(column.Table),
        _ => false,
    });

    /// <summary>The largest parts of a relation that read nothing unfinished.</summary>
    static IEnumerable<Relation> Finished(Relation relation, Dictionary<string, Growing> growing) =>
        relation is Unit ? []
        : !Reads(relation, growing) ? [relation]
        : Nodes.Children(relation).OfType<Relation>().SelectMany(r => Finished(r, growing));

    /// <summary>Whether a rule gives nothing as long as there are no facts.</summary>
    static bool NeedsFacts(Rule step, Dictionary<string, Growing> growing) => Nodes.All(step.Rows).Any(n => n switch
    {
        Scan scan => growing.ContainsKey(scan.Table),
        Present { Optional: FactOf fact } => growing.ContainsKey(fact.Fact),
        Members { Set: FactOf fact } => growing.ContainsKey(fact.Fact),
        _ => false,
    });

    void Fill(int column, int rows, int value) => Command("Scatter", RowNumber, RowNumber, never, rows, column, value);

    List<Source> SourcesOf(FactTable fact, IReadOnlyList<int> flat)
    {
        var next = 0;
        return [.. fact.Columns.Select((c, i) => new Source(c.Type, [.. layouts.Storage(fact, i).Select(_ => flat[next++])]))];
    }

    /// <summary>One way to run a rule in a round.</summary>
    /// <param name="Leaf">The part of its rows that gives only those that something new concerns, or null to run it on everything.</param>
    /// <param name="Referrers">How to find them from the rows whose fact is new. Without it, they are the new facts themselves.</param>
    sealed record Use(Relation? Leaf, string Fact, Referrers? Referrers)
    {
        /// <summary>Whether the leaf's rows are those that the new facts are about, and not the facts.</summary>
        public bool IsAbout { get; init; }
    }

    /// <summary>One run for each place where a rule reads a growing fact.</summary>
    IReadOnlyList<Use> Uses(
        Rule step, Dictionary<string, Growing> growing, IReadOnlyList<Relation> leaves, Dictionary<(Relation, Expr, string), Referrers> cached)
    {
        var nodes = Nodes.All(step).ToList();
        var uses = nodes.OfType<Scan>().Where(s => growing.ContainsKey(s.Table)).Select(s => new Use(s, s.Table, null)).ToList();
        foreach (var fact in nodes.OfType<FactOf>().Where(f => growing.ContainsKey(f.Fact)).Distinct())
        {
            // The row of a growing fact is found by itself.
            if (fact.Row is Local own && nodes.OfType<Scan>().FirstOrDefault(s => s.Row.Equals(own)) is { } scan && growing.ContainsKey(scan.Table))
            {
                uses.Add(new(scan, fact.Fact, null) { IsAbout = true });
                continue;
            }

            // The rows that read a fact are found from it if only one finished part says which fact they read.
            if (LeafOf(fact.Row, step.Rows, growing, leaves) is not { } leaf) return [new(null, fact.Fact, null)];
            var table = ((RefType)growing[fact.Fact].Fact.Columns[0].Type).Table;
            if (!cached.TryGetValue((leaf, fact.Row, table), out var referrers))
                cached.Add((leaf, fact.Row, table), referrers = Refer(leaf, fact.Row, step.Rows, layouts.Tables[table].Rows));
            uses.Add(new(leaf, fact.Fact, referrers));
        }

        return uses;
    }

    /// <summary>What defines a variable outside the leaves, if it is an expression.</summary>
    static Expr? DefinitionOf(int variable, Relation rows) => Nodes.All(rows).Select(n => n switch
    {
        Let let when let.Variable.Id == variable => let.Value,
        Present present when present.Value.Id == variable => new ValueOf(present.Value.Type, present.Optional),
        _ => null,
    }).FirstOrDefault(e => e is not null);

    /// <summary>The one leaf that decides a value, or null if there is none.</summary>
    Relation? LeafOf(Expr value, Relation rows, Dictionary<string, Growing> growing, IReadOnlyList<Relation> leaves)
    {
        if (Reads(value, growing)) return null;
        Relation? found = null;
        foreach (var variable in VariablesOf([value]))
        {
            var leaf = leaves.FirstOrDefault(l => ready[l].Variables.ContainsKey(variable))
                ?? (DefinitionOf(variable, rows) is { } definition ? LeafOf(definition, rows, growing, leaves) : null);
            if (leaf is null || (found is not null && !ReferenceEquals(found, leaf))) return null;
            found = leaf;
        }

        return found;
    }

    Referrers Refer(Relation leaf, Expr reference, Relation rows, int targets)
    {
        var frame = new Frame(ready[leaf].Rows, new(ready[leaf].Variables));
        Define(reference);
        var (key, exists) = (Column(), Column());
        Apply(frame, [key, exists], w =>
        {
            // A reference that is missing may be anything here. The rule itself will drop its row.
            var row = w.Evaluate(reference).Only;
            w.Store(key, row);
            w.Store(exists, w.Op(BinaryKind.And, w.Op(BinaryKind.GreaterOrEqual, row, w.Int(0)), w.Op(BinaryKind.Less, row, w.RowCount(targets))));
        });
        var (kept, index) = Keep(exists, frame.Rows);
        var keys = Take(index, kept, [key]);
        var order = Sort(keys, kept);
        var (groups, start) = Groups(keys, order, kept);
        var target = Take(Pick(order, start, groups, last: false), groups, keys)[0];
        var count = Column();
        Apply(new(groups, NoVariables), [count], w => w.Store(count, w.Op(BinaryKind.Subtract, w.Column(start, after: 1), w.Column(start))));
        var (firsts, counts) = (Column(), Column());
        Command("Scatter", target, start, groups, targets, firsts, 0);
        Command("Scatter", target, count, groups, targets, counts, 0);
        return new(leaf, firsts, counts, Take(order, kept, [index])[0]);

        void Define(Expr value)
        {
            foreach (var variable in VariablesOf([value]))
            {
                if (frame.Variables.ContainsKey(variable)) continue;
                var definition = DefinitionOf(variable, rows)!;
                Define(definition);
                frame.Variables[variable] = Compute(frame, definition);
            }
        }
    }

    /// <summary>The rows of a leaf that something new concerns.</summary>
    Frame Seed(Use use, Dictionary<string, Growing> growing)
    {
        var fact = growing[use.Fact];
        if (use.IsAbout) return new(fact.Changed.Rows, new() { [((Scan)use.Leaf!).Row.Id] = new(((Scan)use.Leaf).Row.Type, [fact.Changed.Row]) });
        if (use.Referrers is not { } referrers)
            return new(fact.New.Rows, new() { [((Scan)use.Leaf!).Row.Id] = new(((Scan)use.Leaf).Row.Type, [fact.New.Place]) });

        var bounds = Take(fact.Changed.Row, fact.Changed.Rows, [referrers.First, referrers.Count]);
        var (rows, _, place) = Expand(bounds[0], bounds[1], fact.Changed.Rows);
        var all = ready[use.Leaf!];
        return Gather(all, Take(place, rows, [referrers.Rows])[0], rows, [.. all.Variables.Keys]);
    }
}
