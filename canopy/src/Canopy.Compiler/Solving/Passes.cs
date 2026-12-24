using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Has Canopy's own rules put the rules of each pass together, and let rules compute the facts that they read. There every expression is
/// a row, once for each that is different, and a variable is what it stands for. So what rules share is there once by itself.
/// </summary>
sealed partial class Passes
{
    /// <summary>The variable that is the state before a row, inside what says the state after it.</summary>
    const int Here = -1;

    readonly RuleMerging.Input input = new();
    readonly FlatTables tables;
    readonly Formulas formulas;
    readonly List<Climbed> climbed = [];

    /// <param name="all">Everything that will be asked for.</param>
    /// <param name="facts">The facts that something will be said of.</param>
    Passes(Library contents, IEnumerable<object> all, IEnumerable<string> facts)
    {
        var (tableOf, typeOf) = (contents.Tables.ToDictionary(t => t.Name), contents.Types.ToDictionary(t => t.Name));
        tables = new(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => typeOf.GetValueOrDefault(name));
        foreach (var fact in facts) tables.LearnTable(fact);
        formulas = new(tables, input.Formula, all);
    }

    Ref<Formula> Of(object node) => formulas.Of(node);

    Ref<Formula> Add(NodeKind kind, PlanType type, int number, Ref<Formula>? a = null, Ref<Formula>? b = null) => formulas.Add(kind, type, number, a, b);

    /// <summary>One operation for the rules of each pass, which go over the same rows.</summary>
    public static IReadOnlyList<Solved> Together(IReadOnlyList<IReadOnlyList<General>> passes, Library contents)
    {
        if (passes.Count == 0) return [];

        // Rules of a pass have the variables of its rows in common, and all others are different.
        var numbers = new Numbers([.. passes.Select(p => p[0].Rows)]);
        var all = passes.Select(p => p.Select(rule => rule.Renamed(numbers, [.. p[0].RowVariables])).ToList()).ToList();
        var merging = new Passes(contents, all.SelectMany(p => p).SelectMany(ExpressionsOf), []);
        var makings = new List<(int Pass, string Rule)>();
        for (var i = 0; i < all.Count; i++)
        {
            var pass = merging.input.Merged.Add(new(i));
            foreach (var rule in all[i])
            {
                foreach (var part in rule.Parts) merging.Define(part);
                merging.input.Making.Add(new(pass, null, merging.Of(rule.Condition), merging.Of(rule.Output)));
                makings.Add((i, rule.Rule));
            }
        }

        var made = merging.Run();
        return [.. passes.Select((pass, i) =>
        {
            var rows = pass[0].Rows;
            var (parts, results) = merging.Written(i, [.. makings.Index().Where(m => m.Item.Pass == i).Select(m => m.Index)], made, numbers);
            return new Solved(
                "rows of " + (rows is Scan scan ? scan.Table : ((Scan)((Plan.Expand)rows).Input).Table), rows, parts.ToSeq(),
                results.Select(r => new Result(makings[r.Making].Rule, r.Condition, r.Output)).ToSeq());
        })];
    }

    static IEnumerable<object> ExpressionsOf(General rule) => [rule.Condition, rule.Output, .. rule.Parts.SelectMany(p => p is Climbed tree ? tree.Values : Nodes.Children(p))];

    RuleMerging.Output Run()
    {
        var result = OwnRules.Finish(options => RuleMerging.Run(input, Device.SingleCore, options));
        return result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
    }

    // From the plan.

    /// <summary>Says what the variables of a part stand for.</summary>
    void Define(Plan.Part part)
    {
        switch (part)
        {
            case Named named: Mean(named.Variable, Of(named.Value)); break;
            case CarriedTotal total: Mean(total.Before, Add(NodeKind.CarriedTotal, total.Before.Type, 0, Of(total.Amount))); break;

            case CarriedState state:
                var next = Of(Nodes.Replace(state.Next, new Dictionary<int, Expr> { [state.Before.Id] = new Local(state.Before.Type, Here) }));
                var number = state.States * 2 + (state.Restarts ? 1 : 0);
                Mean(state.Before, Add(NodeKind.StateBefore, state.Before.Type, number, Of(state.Start), next));
                Mean(state.After, Add(NodeKind.StateAfter, state.After.Type, number, Of(state.Start), next));
                break;

            case Climbed tree:
                var at = climbed.FindIndex(c => c.From.Equals(tree.From));
                if (at < 0)
                {
                    at = climbed.Count;
                    climbed.Add(tree);
                }

                for (var i = 0; i < tree.Values.Count; i++) Mean(tree.Values[i], Add(NodeKind.Climbed, tree.Values[i].Type, at * MostValues + i));
                break;
        }
    }

    /// <summary>More than the values that any tree or graph gives a row.</summary>
    const int MostValues = 8;

    void Mean(Local variable, Ref<Formula> value) => input.Meaning.Add(new(formulas.Of(variable), value));

    // Back to a plan.

    /// <summary>What is computed for each row of a pass, and what its rules make of that.</summary>
    (List<Plan.Part> Parts, IReadOnlyList<(int Making, Expr Condition, Output Output)> Results) Written(int pass, IReadOnlyList<int> makings, RuleMerging.Output made, Numbers numbers)
    {
        var named = made.IsNamed.Where(n => n.In.Index == pass).Select(n => n.Term.Index).ToHashSet();
        var (variables, parts) = (new Dictionary<int, Local>(), new List<Plan.Part>());
        var states = new Dictionary<(int, int, int), CarriedState>();
        var trees = new Dictionary<int, Climbed>();

        // Parts of a term come before it, so everything that a part uses is there already.
        foreach (var term in made.IsUsed.Where(u => u.In.Index == pass).Select(u => u.Term.Index).Order())
        {
            var node = made.Term[term];
            switch (node.Kind)
            {
                case NodeKind.CarriedTotal:
                    parts.Add(new CarriedTotal(New(term), Value(node.A!.Index)));
                    break;

                case NodeKind.StateBefore or NodeKind.StateAfter:
                    var key = (node.A!.Index, node.B!.Index, node.Number);
                    if (!states.TryGetValue(key, out var state))
                    {
                        var (before, after) = (numbers.New(TypeOf(node)), numbers.New(TypeOf(node)));
                        var next = Nodes.Replace(Value(node.B.Index), new Dictionary<int, Expr> { [Here] = before });
                        states.Add(key, state = new(before, after, Value(node.A.Index), next, node.Number / 2, node.Number % 2 == 1));
                        parts.Add(state);
                    }

                    variables.Add(term, node.Kind == NodeKind.StateBefore ? state.Before : state.After);
                    break;

                case NodeKind.Climbed:
                    if (!trees.TryGetValue(node.Number / MostValues, out var tree))
                    {
                        var given = climbed[node.Number / MostValues];
                        trees.Add(node.Number / MostValues, tree = given with { Values = given.Values.Select(v => numbers.New(v.Type)).ToSeq() });
                        parts.Add(tree);
                    }

                    variables.Add(term, tree.Values[node.Number % MostValues]);
                    break;

                case var _ when named.Contains(term):
                    var value = (Expr)Written(node, Any);
                    parts.Add(new Named(New(term), value));
                    break;
            }
        }

        return (parts, [.. makings.Select(making =>
        {
            var optionals = made.IsIn.Where(i => i.Making.Index == making).ToDictionary(i => i.Value.Index, i => i.Optional.Index);
            object Made(int term) =>
                optionals.TryGetValue(term, out var optional) ? new ValueOf(TypeOf(made.Term[term]), variables[optional])
                : IsHolder(made.Term[term].Kind) ? Written(made.Term[term], Made)
                : Any(term);
            var (condition, output) = (made.ConditionIs.Where(c => c.Making.Index == making).ToList(), made.OutputIs.Where(o => o.Making.Index == making).ToList());
            if (condition.Count == 0 || output.Count == 0) throw new InvalidOperationException($"Canopy's own rules did not say what rule {making} of a pipeline becomes.");
            return (making, Value(condition[0].Term.Index), (Output)Made(output[0].Term.Index));
        })]);

        Local New(int term) => variables[term] = numbers.New(TypeOf(made.Term[term]));

        Expr Value(int term) => (Expr)Any(term);

        object Any(int term) => variables.TryGetValue(term, out var variable) ? variable : Written(made.Term[term], Any);

        object Written(Term term, Func<int, object> partOf) => formulas.Written(term, i => made.Term[i], partOf);
    }

    /// <summary>Whether something is made of what is in it, and not a value.</summary>
    static bool IsHolder(NodeKind kind) => kind is NodeKind.Emit or NodeKind.WriteBytes or NodeKind.FixedPiece or NodeKind.LebPiece or NodeKind.RangePiece;

    PlanType TypeOf(Term term) => formulas.TypeOf(term);

    Ref<Typed> TypeOf(PlanType type) => formulas.TypeOf(type);
}
