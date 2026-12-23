using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Has Canopy's own rules put the rules of each pass together. There every expression is a row, once for each that is different, and a
/// variable is what it stands for. So what rules share is there once by itself.
/// </summary>
sealed class Passes
{
    /// <summary>The variable that is the state before a row, inside what says the state after it.</summary>
    const int Here = -1;

    readonly RuleMerging.Input input = new();
    readonly FlatTables tables;
    readonly Dictionary<object, Ref<Formula>> known = [];
    readonly List<Climbed> climbed = [];
    readonly List<PlanType> types = [];
    readonly Ref<Formula> absent;

    Passes(Library contents, IEnumerable<object> all)
    {
        var (tableOf, typeOf) = (contents.Tables.ToDictionary(t => t.Name), contents.Types.ToDictionary(t => t.Name));
        tables = new(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => typeOf.GetValueOrDefault(name));
        foreach (var text in (string[])["true", "false", "0"]) tables.Learn(text);
        foreach (var node in all.SelectMany(Nodes.All)) tables.LearnNode(node, hasTexts: true);
        tables.Fill();
        absent = input.Formula.Add(new(NodeKind.Absent, null, null, null, 0, null, null, null));

        // Rules may come to these where no one wrote them.
        var isSo = new PrimitiveType(Primitive.Bool);
        Of(new Const(isSo, "true"));
        Of(new Const(isSo, "false"));
    }

    /// <summary>One operation for the rules of each pass, which go over the same rows.</summary>
    public static IReadOnlyList<Solved> Together(IReadOnlyList<IReadOnlyList<General>> passes, Library contents)
    {
        if (passes.Count == 0) return [];

        // Rules of a pass have the variables of its rows in common, and all others are different.
        var numbers = new Numbers([.. passes.Select(p => p[0].Rows)]);
        var all = passes.Select(p => p.Select(rule => rule.Renamed(numbers, [.. p[0].RowVariables])).ToList()).ToList();
        var merging = new Passes(contents, all.SelectMany(p => p).SelectMany(r => new object[] { r.Condition, r.Output }.Concat(r.Parts.SelectMany(q => q is Climbed tree ? tree.Values : Nodes.Children(q)))));
        var makings = new List<(int Pass, General Rule, Ref<Formula> Condition, Ref<Formula> Output)>();
        for (var i = 0; i < all.Count; i++)
        {
            var pass = merging.input.Merged.Add(new(i));
            foreach (var rule in all[i])
            {
                foreach (var part in rule.Parts) merging.Define(part);
                var (condition, output) = (merging.Of(rule.Condition), merging.Of(rule.Output));
                merging.input.Making.Add(new(pass, condition, output));
                makings.Add((i, rule, condition, output));
            }
        }

        var result = RuleMerging.Run(merging.input, Device.SingleCore);
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        return [.. passes.Select((pass, i) => merging.Written(i, pass[0].Rows, [.. makings.Index().Where(m => m.Item.Pass == i).Select(m => (m.Index, m.Item.Rule, m.Item.Condition, m.Item.Output))], made, numbers))];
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

    void Mean(Local variable, Ref<Formula> value) => input.Meaning.Add(new(Of(variable), value));

    readonly Dictionary<Formula, Ref<Formula>> added = [];

    Ref<Formula> Add(Formula formula) => added.TryGetValue(formula, out var before) ? before : added[formula] = input.Formula.Add(formula);

    Ref<Formula> Add(NodeKind kind, PlanType type, int number, Ref<Formula>? a = null, Ref<Formula>? b = null) =>
        Add(new(kind, TypeOf(type), null, null, number, a ?? absent, b ?? absent, absent));

    Ref<Typed> TypeOf(PlanType type)
    {
        var place = tables.TypeOf(type);
        while (types.Count <= place.Index) types.Add(null!);
        types[place.Index] = type;
        return place;
    }

    Ref<Formula> Of(object node)
    {
        if (known.TryGetValue(node, out var before)) return before;
        var shape = Flat.Shape.Of(node.GetType());
        var parts = new Ref<Formula>[3];
        Array.Fill(parts, absent);
        for (var i = 0; i < shape.Parts.Count; i++)
            parts[i] = shape.Parts[i].GetValue(node) switch
            {
                null => absent,
                System.Collections.IEnumerable list => list.Cast<object>().Select(Of).Reverse().Aggregate(absent, (rest, first) => Add(new(NodeKind.Items, null, null, null, 0, first, rest, absent))),
                var part => Of(part),
            };
        var (type, table, name, number) = ((Ref<Typed>?)null, (Ref<Declared>?)null, (Ref<Name>?)null, 0);
        foreach (var property in shape.Others)
            switch (property.GetValue(node))
            {
                case PlanType of: type = TypeOf(of); break;
                case string text when Flat.Shape.IsTable(property): table = tables.TableOf(text); break;
                case string text:
                    name = tables.NameOf(text);
                    if (node is Const) number = text switch { "true" => 1, "false" => 2, "0" => 3, _ => 0 };
                    break;
                case Enum of: number = System.Convert.ToInt32(of, null); break;
                case bool of: number = of ? 1 : 0; break;
                case int of: number = of; break;
            }

        return known[node] = Add(new(shape.Kind, type, table, name, number, parts[0], parts[1], parts[2]));
    }

    // Back to a plan.

    static readonly IReadOnlyDictionary<NodeKind, Type> Kinds = typeof(Nodes).Assembly.GetTypes()
        .Where(t => t.Namespace == typeof(Nodes).Namespace && !t.IsAbstract && Enum.TryParse<NodeKind>(t.Name, out _)).ToDictionary(t => Enum.Parse<NodeKind>(t.Name));

    Solved Written(int pass, Relation rows, IReadOnlyList<(int Number, General Rule, Ref<Formula> Condition, Ref<Formula> Output)> makings, RuleMerging.Output made, Numbers numbers)
    {
        var said = made.Says.ToDictionary(s => s.Formula.Index, s => s.Term.Index);
        var named = made.IsNamed.Where(n => n.In.Index == pass).Select(n => n.Term.Index).ToHashSet();
        var inside = made.IsIn.ToLookup(i => i.Making.Index, i => (Value: i.Value.Index, Optional: i.Optional.Index));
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

        return new(
            "rows of " + (rows is Scan scan ? scan.Table : ((Scan)((Plan.Expand)rows).Input).Table), rows, parts.ToSeq(),
            makings.Select(m =>
            {
                var optionals = inside[m.Number].ToDictionary(i => i.Value, i => i.Optional);
                object Made(int term) =>
                    optionals.TryGetValue(term, out var optional) ? new ValueOf(TypeOf(made.Term[term]), variables[optional])
                    : IsHolder(made.Term[term].Kind) ? Written(made.Term[term], Made)
                    : Any(term);
                return new Result(m.Rule.Rule, Value(said[m.Condition.Index]), (Output)Made(said[m.Output.Index]));
            }).ToSeq());

        Local New(int term) => variables[term] = numbers.New(TypeOf(made.Term[term]));

        Expr Value(int term) => (Expr)Any(term);

        object Any(int term) => variables.TryGetValue(term, out var variable) ? variable : Written(made.Term[term], Any);

        // A term as what the plan has for it, with its parts as they are given.
        object Written(Term term, Func<int, object> partOf)
        {
            var constructor = Kinds[term.Kind].GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
            Ref<Term>[] own = [term.A!, term.B!, term.C!];
            var next = 0;
            return constructor.Invoke([.. constructor.GetParameters().Select(p =>
                p.ParameterType == typeof(PlanType) ? TypeOf(term)
                : p.ParameterType == typeof(string) ? p.Name is "Table" or "Fact" ? tables.Tables[term.Table!.Index].Name : tables.Names[term.Name!.Index]
                : p.ParameterType == typeof(bool) ? term.Number != 0
                : p.ParameterType == typeof(int) ? term.Number
                : p.ParameterType.IsEnum ? Enum.ToObject(p.ParameterType, term.Number)
                : p.ParameterType.IsGenericType ? ListOf(p.ParameterType, own[next++].Index)
                : (object?)partOf(own[next++].Index))]);

            object ListOf(Type type, int first)
            {
                var items = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type.GetGenericArguments()[0]))!;
                for (var at = made.Term[first]; at.Kind != NodeKind.Absent; at = made.Term[at.B!.Index]) items.Add(partOf(at.A!.Index));
                return Activator.CreateInstance(type, items)!;
            }
        }
    }

    /// <summary>Whether something is made of what is in it, and not a value.</summary>
    static bool IsHolder(NodeKind kind) => kind is NodeKind.Emit or NodeKind.WriteBytes or NodeKind.FixedPiece or NodeKind.LebPiece or NodeKind.RangePiece;

    PlanType TypeOf(Term term) => types[term.Type!.Index];
}
