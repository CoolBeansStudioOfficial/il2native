using System.Runtime.CompilerServices;
using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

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

    sealed class SameObject : IEqualityComparer<Relation>
    {
        public bool Equals(Relation? x, Relation? y) => ReferenceEquals(x, y);

        public int GetHashCode(Relation relation) => RuntimeHelpers.GetHashCode(relation);
    }

    /// <summary>Relations whose rows are known already, or that are to give only some of their rows.</summary>
    readonly Dictionary<Relation, Frame> ready = new(new SameObject());

    void Run(Repeat repeat)
    {
        if (divided?[plan, target, (now - 1) / 2] is { } made)
        {
            Take(made);
            return;
        }

        // Facts that only say that something is so spread as bits, and those with one word as that, if it is known beforehand what waits for each. Everything
        // else grows.
        var growing = GrowingOf(plan, repeat);
        if (isMerged && LinkedBothWays(repeat, growing, IsSolved, layouts) is { } links) Unite(repeat, growing, links);
        else if (SpreadsBy(repeat, growing, layouts) is { } waits) Push(repeat, growing, waits);
        else Grow(repeat);
    }

    static Dictionary<string, Growing> GrowingOf(Pipeline plan, Repeat repeat) => repeat.Grows.ToDictionary(f => f, f => new Growing((FactTable)plan.Contents.Tables.First(t => t.Name == f)));

    /// <summary>Whether the facts of a repeat are tables that get longer in each round, because no simpler way is found.</summary>
    public static bool Grows(Pipeline plan, Repeat repeat, bool isSolved, Layouts layouts)
    {
        var growing = GrowingOf(plan, repeat);
        return LinkedBothWays(repeat, growing, isSolved, layouts) is null && SpreadsBy(repeat, growing, layouts) is null;
    }

    /// <summary>What each rule waits for if the facts can spread, or null.</summary>
    static Dictionary<Rule, IReadOnlyList<Wait>>? SpreadsBy(Repeat repeat, Dictionary<string, Growing> growing, Layouts layouts) =>
        growing.Values.All(f => f.IsFlag || HasWord(f.Fact, layouts)) && repeat.Rules.All(r => StepsOf(r.Rows, growing) is not null) ? WaitsOf(repeat, growing) : null;

    /// <summary>Whether a fact has a value that spreads as one word for each row, of which the best is kept.</summary>
    static bool HasWord(FactTable fact, Layouts layouts) =>
        fact.AtMostOnePerRow && fact.HasValue && fact.Nesting == 0 && fact.Combine is (Combining.Min or Combining.Max) && IsReducible(layouts, fact.Combine, fact.Columns[fact.Keys].Type);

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
        if (rule >= 0) Command(CommandKind.Tally, rules[rule].Rows, part.Rows);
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

    void Fill(int column, int rows, int value) => Command(CommandKind.Scatter, RowNumber, RowNumber, never, rows, column, value);

    List<Source> SourcesOf(FactTable fact, IReadOnlyList<int> flat)
    {
        var next = 0;
        return [.. fact.Columns.Select((c, i) => new Source(c.Type, [.. layouts.Storage(fact, i).Select(_ => flat[next++])]))];
    }

    /// <summary>What defines a variable outside the leaves, if it is an expression.</summary>
    static Expr? DefinitionOf(int variable, Relation rows) => Nodes.All(rows).Select(n => n switch
    {
        Let let when let.Variable.Id == variable => let.Value,
        Present present when present.Value.Id == variable => new ValueOf(present.Value.Type, present.Optional),
        _ => null,
    }).FirstOrDefault(e => e is not null);
}
