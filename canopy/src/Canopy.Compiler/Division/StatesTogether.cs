using System.Globalization;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// What two states of children are together, by their numbers, and the number of the start. It is only known where a state has few values, and
/// where <see cref="WorkingOut"/> can compute it.
/// </summary>
/// <param name="AddsOwn">
/// Whether what a row makes of its children's state is that together with what it makes of the start. Then each row can begin with its own part, and nobody
/// has to look at the row again when its children are through.
/// </param>
sealed record StatesTogether(int States, int Start, IReadOnlyList<int> All, bool AddsOwn)
{
    /// <summary>The same for each tree for which it is known.</summary>
    public static IReadOnlyDictionary<SolveUp, StatesTogether> Of(IEnumerable<(Library Contents, SolveUp Tree)> given)
    {
        var known = new Dictionary<SolveUp, StatesTogether>();
        var trees = new List<(SolveUp Tree, IReadOnlyList<IReadOnlyList<long?>> Values, Expr Combined, int SoFar)>();
        var casesOf = new Dictionary<SolveUp, Range>();
        var (types, functions, tableOf) = (new Dictionary<string, TypeDeclaration>(), new Dictionary<string, RowFunction>(), new Dictionary<string, TableDeclaration>());
        foreach (var (contents, tree) in given.DistinctBy(g => g.Tree))
        {
            var layouts = new Layouts(contents);
            var states = new Divider.States(layouts, tree.Start.Type);
            var values = states.Known();
            trees.Add((tree, values, tree.Combined, tree.SoFar.Id));
            var cases = CasesOf(tree, values);
            casesOf.Add(tree, trees.Count..(trees.Count + cases.Count));
            trees.AddRange(cases.Select(c => (tree, values, c, tree.Step.State.Id)));
            foreach (var type in contents.Types) types.TryAdd(type.Name, type);
            foreach (var table in contents.Tables) tableOf.TryAdd(table.Name, table);
            foreach (var function in contents.Functions.Concat<RowFunction>(contents.Descriptions)) functions.TryAdd(function.Name, function);
        }

        if (trees.Count == 0) return known;
        var input = new StateWorking.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => types.GetValueOrDefault(name));
        var flat = new Flat(names, (input.Node, input.Inside, input.Together, input.Owner), [], [.. trees.SelectMany(t => new[] { t.Tree.Start, t.Combined })], name => functions[name], out var owners);
        var first = owners.Count - 2 * trees.Count;
        foreach (var (i, (tree, values, _, soFar)) in trees.Index())
        {
            var place = input.WorkedTree.Add(new(owners[first + 2 * i], owners[first + 2 * i + 1], null, soFar, tree.Child.Id, values[0].Count, values.Count));
            foreach (var (number, value) in values.Index())
                foreach (var (leaf, part) in value.Index())
                    if (part is { } known_) input.StateValue.Add(new(place, number, leaf, known_));
        }

        Constants(input, flat, owners);

        var result = OwnRules.Finish(options => StateWorking.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var whole = output.IsAllKnown.Select(k => k.Tree.Index).ToHashSet();
        var found = output.ComesTo.ToLookup(c => output.WorkedCase[c.Case.Index].Tree.Index, c => (Case: output.WorkedCase[c.Case.Index], c.Number));

        // The start comes first, and then all pairs in their order.
        var all = Enumerable.Range(0, trees.Count).Select(i => whole.Contains(i) ? found[i].OrderBy(c => c.Case.One).ThenBy(c => c.Case.Other).Select(c => c.Number).ToList() : null).ToList();
        foreach (var (i, (tree, values, combined, _)) in trees.Index())
        {
            if (!ReferenceEquals(combined, tree.Combined) || all[i] is not { } table || known.ContainsKey(tree)) continue;
            var (start, pairs, cases) = (table[0], table[1..], all[casesOf[tree]]);
            known.Add(tree, new(values.Count, start, pairs, cases.Count > 0 && cases.All(c => c is not null && Enumerable.Range(0, values.Count).All(s => Made(c, s) == pairs[Made(c, start) * values.Count + s]))));

            // A case does not look at the second of the two states.
            int Made(List<int> one, int state) => one[1 + state * values.Count];
        }

        return known;
    }

    /// <summary>
    /// What a row makes of its children's state, for each way in which its conditions can be true or not: whatever is so of a row, it is one of these. None if
    /// they are too many, or if it takes more from the row than conditions and states.
    /// </summary>
    static IReadOnlyList<Expr> CasesOf(SolveUp tree, IReadOnlyList<IReadOnlyList<long?>> values)
    {
        const int Most = 64;
        var (step, type) = (tree.Step, tree.Start.Type);
        if (values[0].Count != 1 || values.Any(v => v[0] is null)) return [];
        IReadOnlyList<Expr> truths = [new Const(new PrimitiveType(Primitive.Bool), "false"), new Const(new PrimitiveType(Primitive.Bool), "true")];
        IReadOnlyList<Expr> states = type is PrimitiveType { Kind: Primitive.Bool } ? truths : [.. values.Select(v => new Const(type, v[0]!.Value.ToString(CultureInfo.InvariantCulture)))];
        var parts = new Dictionary<Expr, IReadOnlyList<Expr>>();
        if (!Find(step.Result)) return [];
        List<IReadOnlyDictionary<Expr, Expr>> ways = [new Dictionary<Expr, Expr>()];
        foreach (var (part, all) in parts)
        {
            ways = [.. ways.SelectMany(w => all.Select(a => new Dictionary<Expr, Expr>(w) { [part] = a }))];
            if (ways.Count > Most) return [];
        }

        return [.. ways.Select(w => Nodes.Exchange(step.Result, node => node is Expr part && w.TryGetValue(part, out var is_) ? is_ : null, variable => variable))];

        // The largest parts that only look at the row. Another variable may be one that depends on the state.
        bool Find(object node)
        {
            if (node is Expr and not Const)
            {
                var variables = Nodes.All(node).OfType<Local>().Select(l => l.Id).Distinct().ToList();
                if (variables is [var only] && only == step.Row.Id)
                {
                    var own = ((Expr)node).Type;
                    if (own is PrimitiveType { Kind: Primitive.Bool }) return parts.TryAdd((Expr)node, truths) || true;
                    if (own.Equals(type)) return parts.TryAdd((Expr)node, states) || true;
                    if (node is Local) return false;
                }
            }

            return Nodes.Read(node).All(Find);
        }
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
