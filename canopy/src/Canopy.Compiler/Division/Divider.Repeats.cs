using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>What is made of repeats.</summary>
sealed partial class Divider
{
    void RunRepeat()
    {
        var made = divided![plan, target, (now - 1) / 2]!;
        if (made.Way == RepeatWay.Unites) TakeUnited(made);
        else if (made.Way == RepeatWay.Spreads) TakeSpreading(made);
        else Take(made);
    }

    /// <summary>Facts whose rows are already in order and different.</summary>
    readonly HashSet<string> finished = [];

    void Fill(int column, int rows, int value) => Command(CommandKind.Scatter, RowNumber, RowNumber, never, rows, column, value);

    List<Source> SourcesOf(FactTable fact, IReadOnlyList<int> flat)
    {
        var next = 0;
        return [.. fact.Columns.Select((c, i) => new Source(c.Type, [.. layouts.Storage(fact, i).Select(_ => flat[next++])]))];
    }
}
