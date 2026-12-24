using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Has Canopy's own rules say which relations are written the same but for the names of their variables. See <see cref="Likening"/>.</summary>
static class Likeness
{
    /// <summary>For each relation the number of the first that is like it.</summary>
    public static IReadOnlyList<int> Of(IReadOnlyList<Relation> relations, Library contents)
    {
        var numbers = new int[relations.Count];
        if (relations.Count == 0) return numbers;
        var (tables, types) = (contents.Tables.ToDictionary(t => t.Name), contents.Types.ToDictionary(t => t.Name));
        var input = new Likenesses.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        _ = new Flat(names, (input.Node, input.Inside, input.Together, input.Owner), [], [.. relations], null, out _);
        var result = OwnRules.Finish(options => Likenesses.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        foreach (var one in output.Alike) numbers[one.Relation.Index] = one.First.Index;
        return numbers;
    }
}
