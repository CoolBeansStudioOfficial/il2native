using System.Globalization;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// What two states of children are together, by their numbers, and the number of the start. It is only known where a state has few values, and
/// where <see cref="WorkingOut"/> can compute it.
/// </summary>
sealed record StatesTogether(int States, int Start, IReadOnlyList<int> All)
{
    /// <summary>The same for each tree for which it is known.</summary>
    public static IReadOnlyDictionary<SolveUp, StatesTogether> Of(IEnumerable<(Library Contents, SolveUp Tree)> given)
    {
        var known = new Dictionary<SolveUp, StatesTogether>();
        var trees = new List<(SolveUp Tree, IReadOnlyList<IReadOnlyList<long?>> Values)>();
        var (types, functions, tableOf) = (new Dictionary<string, TypeDeclaration>(), new Dictionary<string, RowFunction>(), new Dictionary<string, TableDeclaration>());
        foreach (var (contents, tree) in given.DistinctBy(g => g.Tree))
        {
            var layouts = new Layouts(contents);
            var states = new Divider.States(layouts, tree.Start.Type);
            trees.Add((tree, states.Known(layouts)));
            foreach (var type in contents.Types) types.TryAdd(type.Name, type);
            foreach (var table in contents.Tables) tableOf.TryAdd(table.Name, table);
            foreach (var function in contents.Functions.Concat<RowFunction>(contents.Descriptions)) functions.TryAdd(function.Name, function);
        }

        if (trees.Count == 0) return known;
        var input = new StateWorking.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => types.GetValueOrDefault(name));
        var flat = new Flat(names, (input.Node, input.Inside, input.Together, input.Owner), [], [.. trees.SelectMany(t => new[] { t.Tree.Start, t.Tree.Combined })], name => functions[name], out var owners);
        var first = owners.Count - 2 * trees.Count;
        foreach (var (i, (tree, values)) in trees.Index())
        {
            var place = input.WorkedTree.Add(new(owners[first + 2 * i], owners[first + 2 * i + 1], null, tree.SoFar.Id, tree.Child.Id, values[0].Count, values.Count));
            foreach (var (number, value) in values.Index())
                foreach (var (leaf, part) in value.Index())
                    if (part is { } known_) input.StateValue.Add(new(place, number, leaf, known_));
        }

        Constants(input, flat, owners);

        var result = OwnRules.Finish(options => StateWorking.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var whole = output.IsAllKnown.Select(k => k.Tree.Index).ToHashSet();
        var found = output.ComesTo.ToLookup(c => output.WorkedCase[c.Case.Index].Tree.Index, c => (Case: output.WorkedCase[c.Case.Index], c.Number));
        foreach (var (i, (tree, values)) in trees.Index())
        {
            // The start comes first, and then all pairs in their order.
            var all = found[i].OrderBy(c => c.Case.One).ThenBy(c => c.Case.Other).Select(c => c.Number).ToList();
            if (whole.Contains(i)) known.Add(tree, new(values.Count, all[0], all[1..]));
        }

        return known;
    }

    /// <summary>What the constants and loops are of the expressions that are to be worked out.</summary>
    public static void Constants(StateWorking.Input input, Flat flat, Range<Owner> owners)
    {
        for (var i = 0; i < owners.Count; i++)
            foreach (var node in Enumerable.Range(0, input.Owner[owners[i]].Nodes.Count).Select(n => input.Owner[owners[i]].Nodes[n]))
                switch (flat.Parts[node.Index])
                {
                    case Const { Type: PrimitiveType { Kind: Primitive.Bool } } truth: input.ConstantNumber.Add(new(node, truth.Value == "true" ? 1 : 0)); break;
                    case Const { Type: NamedType or PrimitiveType { Kind: not (Primitive.U64 or Primitive.F32 or Primitive.F64) } } number when long.TryParse(number.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value):
                        input.ConstantNumber.Add(new(node, value));
                        break;
                    case Loop loop: input.LoopNumbers.Add(new(node, loop.Start, loop.Step, loop.Count)); break;
                }
    }
}
