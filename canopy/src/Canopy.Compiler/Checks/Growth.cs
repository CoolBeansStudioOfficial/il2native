using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Checks;

/// <summary>Asks Canopy's own rules whether the facts of a repeat only grow, and puts what they find into words.</summary>
static class Growth
{
    /// <summary>What is wrong with each rule of a repeat, for those with which something is.</summary>
    public static IReadOnlyDictionary<Plan.Rule, string> FaultsOf(IReadOnlyList<Plan.Rule> rules, Func<string, Function> functions, Func<string, TableDeclaration> tables)
    {
        var input = new GrowthCheck.Input();
        var flat = new Flat(input.Bytes, (input.Name, input.Typed, input.Field, input.Declared, input.Node, input.Inside, input.Owner), rules, functions, tables);
        var result = GrowthCheck.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var needed = output.NeededAll.GroupBy(n => n.Rule).ToDictionary(g => g.Key, g => g.First().Declared);
        var columns = output.ChangingColumn.ToDictionary(c => c.Rule, c => c.Column);
        return output.GrowthFault.ToDictionary(f => (Plan.Rule)flat.Owners[f.Rule.Index], f => Text(f.Problem, (Plan.Rule)flat.Owners[f.Rule.Index], f.Rule));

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
