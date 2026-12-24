using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>What is made of repeats.</summary>
sealed partial class Divider
{
    /// <summary>A fact while its repeat runs.</summary>
    sealed class Growing(FactTable fact)
    {
        public FactTable Fact => fact;

        /// <summary>Whether it only says that something is so of a row.</summary>
        public bool IsFlag => fact.AtMostOnePerRow && fact.Combine == Combining.Any && fact.Columns.Count == fact.Keys;
    }

    void RunRepeat()
    {
        var made = divided![plan, target, (now - 1) / 2]!;
        if (made.Way == RepeatWay.Unites) TakeUnited(made);
        else if (made.Way == RepeatWay.Spreads) TakeSpreading(made);
        else Take(made);
    }

    /// <summary>What a rule of a repeat that spreads does to each row by itself, after something finished or a growing fact.</summary>
    static (Relation From, IReadOnlyList<Relation> Steps) StepsOf(Relation rows, Dictionary<string, Growing> growing)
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
                default: throw new NotSupportedException(rows.GetType().Name);
            }
        }

        return (rows, steps);
    }

    /// <summary>Facts whose rows are already in order and different.</summary>
    readonly HashSet<string> finished = [];

    static bool Reads(object part, Dictionary<string, Growing> growing) => Nodes.All(part).Any(n => n switch
    {
        Scan scan => growing.ContainsKey(scan.Table),
        FactOf fact => growing.ContainsKey(fact.Fact),
        ColumnOf column => growing.ContainsKey(column.Table),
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
