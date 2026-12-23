using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Checks;

/// <summary>What Canopy's own rules find out about the rules of a project.</summary>
/// <param name="Faults">What is wrong with rules of repeats, whose facts must only grow.</param>
/// <param name="Reads">The tables whose rows each rule looks at, in order of name.</param>
/// <param name="CanTie">For each order, whether two different rows could be equal in it.</param>
sealed record Findings(IReadOnlyDictionary<Plan.Rule, string> Faults, IReadOnlyDictionary<Plan.Rule, Seq<string>> Reads, IReadOnlyList<bool> CanTie)
{
    /// <param name="groups">The rules of each repeat, and those that are in none.</param>
    /// <param name="orders">Everything that is put in an order.</param>
    public static Findings Of(
        IReadOnlyList<(IReadOnlyList<Plan.Rule> Rules, bool IsRepeat)> groups, IReadOnlyList<Number> orders,
        Func<string, RowFunction> functions, Func<string, TableDeclaration> tables, Func<string, TypeDeclaration?> types)
    {
        var input = new ProgramCheck.Input();
        var flat = new Flat(
            new(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, tables, types), (input.Node, input.Inside, input.Together, input.Owner), groups, orders, functions, out _);
        var result = ProgramCheck.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var needed = output.NeededAll.GroupBy(n => n.Rule).ToDictionary(g => g.Key, g => g.First().Declared);
        var columns = output.ChangingColumn.ToDictionary(c => c.Rule, c => c.Column);
        var ties = output.CanTie.Select(t => t.Order.Index).ToHashSet();
        return new(
            output.GrowthFault.ToDictionary(f => RuleOf(f.Rule), f => Text(f.Problem, RuleOf(f.Rule), f.Rule)),
            output.Reading.Where(r => flat.Owners[r.Owner.Index] is Plan.Rule).GroupBy(r => r.Owner).ToDictionary(g => RuleOf(g.Key), g => g.Select(r => flat.Tables[r.Declared.Index].Name).ToSeq()),
            [.. flat.Owners.Select((owner, i) => (owner, i)).Where(o => o.owner is Number).Select(o => ties.Contains(o.i))]);

        Plan.Rule RuleOf(Ref<Owner> owner) => (Plan.Rule)flat.Owners[owner.Index];

        string Text(GrowthProblem problem, Plan.Rule rule, Ref<Owner> owner) => problem switch
        {
            GrowthProblem.RowWithoutPlace =>
                "A row of an unfinished fact has no fixed place yet. Use its columns instead of the row, or let the fact state how deep its rows may refer to each other, as in [Fact(Combine.Any, Nesting = 8)].",
            GrowthProblem.ConditionMayStop =>
                "A condition may stop holding as the repeat goes on. Only a fact that was finished before the repeat can be tested for absence.",
            GrowthProblem.KeyMayChange => "A key depends on an unfinished value, which may still change.",
            GrowthProblem.UnknownSetOfUnfinished => "A set that may become unknown contains every row, and the repeat has not finished making these.",
            GrowthProblem.NeedsAll =>
                $"A total, an order or a tree needs every {Last(flat.Tables[needed[owner].Index].Name)}, and the repeat has not finished producing them.",
            GrowthProblem.WritesBytes => "A rule in a repeat cannot write bytes, which would be written again each round.",
            GrowthProblem.IsTotal => "A total changes with every round, so a fact combined by Sum cannot be produced inside a repeat.",
            GrowthProblem.ComparesPlaces => $"{FactOf(rule).Combine} compares places in a table, and rows of an unfinished fact have no final place yet.",
            _ => $"The column {FactOf(rule).Columns[columns[owner]].Name} depends on an unfinished fact in a way that could change a {Last(FactOf(rule).Name)} already produced. "
                + "Pass values on unchanged, or with Math.Min, Math.Max or Arithmetic.AddSaturating.",
        };

        FactTable FactOf(Plan.Rule rule) => (FactTable)tables(((Emit)rule.Output).Fact);

        static string Last(string name) => name[(name.LastIndexOf('.') + 1)..];
    }
}
