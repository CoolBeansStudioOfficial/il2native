using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Has Canopy's own rules put the rules of each pass together, and let rules compute the facts that they read. There every expression is
/// a row, once for each that is different, and a variable is what it stands for. So what rules share is there once by itself.
/// </summary>
sealed partial class Passes
{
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
        merging.Define([.. all.SelectMany(p => p).SelectMany(r => r.Parts)]);
        for (var i = 0; i < all.Count; i++)
        {
            var pass = merging.input.Merged.Add(new(i));
            foreach (var rule in all[i])
            {
                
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

    /// <summary>Says what the variables of parts stand for, as each line of <see cref="Defining"/> says.</summary>
    void Define(IReadOnlyList<Plan.Part> parts)
    {
        if (parts.Count == 0) return;
        var input = new PartDefinitions.Input();
        var values = 0;
        var trees = new List<Climbed>();
        foreach (var part in parts)
        {
            var (shape, count, tree, states) = (PartShape.Named, 0, 0, 0);
            switch (part)
            {
                case CarriedTotal: shape = PartShape.Total; break;
                case CarriedState state: (shape, states) = (state.Restarts ? PartShape.StateAnew : PartShape.State, state.States); break;
                case Climbed climbs:
                    (shape, count, tree) = (PartShape.Tree, climbs.Values.Count, trees.FindIndex(c => c.From.Equals(climbs.From)));
                    if (tree < 0)
                    {
                        (tree, values) = (trees.Count, Math.Max(values, count));
                        trees.Add(climbs);
                    }

                    break;
            }

            input.DefinedPart.Add(new(shape, count, tree, states));
        }

        for (var i = 0; i < values; i++) input.ValuePlace.Add(new(i));
        climbed.AddRange(trees);
        var result = OwnRules.Finish(options => PartDefinitions.Run(input, Device.SingleCore, options));
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");

        // In the order of the parts, so that the formulas are numbered as they come.
        foreach (var line in made.VariableIs.OrderBy(d => d.Part.Index).ThenBy(d => d.Variable))
        {
            var part = parts[line.Part.Index];
            var variable = part is Climbed tree ? tree.Values[line.Variable] : (Local)PropertyOf(part, line.Variable);
            if (line.Kind == NodeKind.Absent) Mean(variable, Of(PropertyOf(part, line.A)));
            else if (part is Climbed) Mean(variable, Add(line.Kind, variable.Type, line.Number));
            else if (line.B < 0) Mean(variable, Add(line.Kind, variable.Type, line.Number, Of(PropertyOf(part, line.A))));
            else
            {
                var before = ((CarriedState)part).Before;
                var next = PropertyOf(part, line.B);
                if (line.Here) next = Nodes.Replace(next, new Dictionary<int, Expr> { [before.Id] = new Local(before.Type, Weighing.Here) });
                var start = Of(PropertyOf(part, line.A));
                Mean(variable, Add(line.Kind, variable.Type, line.Number, start, Of(next)));
            }
        }
    }

    void Mean(Local variable, Ref<Formula> value) => input.Meaning.Add(new(formulas.Of(variable), value));

    // Back to a plan.

    /// <summary>What is computed for each row of a pass, and what its rules make of that.</summary>
    (List<Plan.Part> Parts, IReadOnlyList<(int Making, Expr Condition, Output Output)> Results) Written(int pass, IReadOnlyList<int> makings, RuleMerging.Output made, Numbers numbers)
    {
        var (variables, parts) = (new Dictionary<int, Local>(), new List<Plan.Part>());
        var states = new Dictionary<int, CarriedState>();
        var trees = new Dictionary<int, Climbed>();

        // Parts of a term come before it, so everything that a part uses is there already. What each term is written as, rules say.
        foreach (var written in made.WritesAs.Where(w => w.In.Index == pass).OrderBy(w => w.Term.Index))
        {
            var term = written.Term.Index;
            var node = made.Term[term];
            switch (written.As)
            {
                case WrittenAs.Total:
                    parts.Add(new CarriedTotal(New(term), Value(node.A!.Index)));
                    break;

                case WrittenAs.StateBefore or WrittenAs.StateAfter:
                    if (!states.TryGetValue(written.First.Index, out var state))
                    {
                        var (before, after) = (numbers.New(TypeOf(node)), numbers.New(TypeOf(node)));
                        var next = Nodes.Replace(Value(node.B!.Index), new Dictionary<int, Expr> { [Weighing.Here] = before });
                        states.Add(written.First.Index, state = new(before, after, Value(node.A!.Index), next, written.States, written.Restarts));
                        parts.Add(state);
                    }

                    variables.Add(term, written.As == WrittenAs.StateBefore ? state.Before : state.After);
                    break;

                case WrittenAs.Tree:
                    if (!trees.TryGetValue(written.First.Index, out var tree))
                    {
                        var given = climbed[written.Tree];
                        trees.Add(written.First.Index, tree = given with { Values = given.Values.Select(v => numbers.New(v.Type)).ToSeq() });
                        parts.Add(tree);
                    }

                    variables.Add(term, tree.Values[written.Value]);
                    break;

                default:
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
