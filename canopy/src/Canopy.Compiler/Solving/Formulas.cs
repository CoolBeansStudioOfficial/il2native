using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Puts expressions, and what rules make of them, into the table of formulas, once for each that is different. And makes them of terms again.</summary>
sealed class Formulas
{
    readonly FlatTables tables;
    readonly TableBuilder<Formula> all;
    readonly Dictionary<object, Ref<Formula>> known = [];
    readonly Dictionary<Formula, Ref<Formula>> added = [];
    readonly List<PlanType> types = [];
    readonly Ref<Formula> absent;

    /// <param name="tables">What is not filled in yet.</param>
    /// <param name="given">Everything that will be asked for.</param>
    public Formulas(FlatTables tables, TableBuilder<Formula> all, IEnumerable<object> given)
    {
        (this.tables, this.all) = (tables, all);
        foreach (var text in (string[])["true", "false", "0"]) tables.Learn(text);
        foreach (var node in given.SelectMany(Nodes.All)) tables.LearnNode(node, hasTexts: true);
        tables.Fill();
        absent = all.Add(new(NodeKind.Absent, null, null, null, 0, null, null, null));

        // Rules need these where no one wrote them.
        var isSo = new PrimitiveType(Primitive.Bool);
        Of(new Const(isSo, "true"));
        Of(new Const(isSo, "false"));
    }

    Ref<Formula> Add(Formula formula) => added.TryGetValue(formula, out var before) ? before : added[formula] = all.Add(formula);

    public Ref<Formula> Add(NodeKind kind, PlanType type, int number, Ref<Formula>? a = null, Ref<Formula>? b = null) =>
        Add(new(kind, TypeOf(type), null, null, number, a ?? absent, b ?? absent, absent));

    public Ref<Typed> TypeOf(PlanType type)
    {
        var place = tables.TypeOf(type);
        while (types.Count <= place.Index) types.Add(null!);
        types[place.Index] = type;
        return place;
    }

    public Ref<Formula> Of(object node)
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

    public PlanType TypeOf(Term term) => types[term.Type!.Index];

    /// <summary>A term as what the plan has for it, with its parts as they are given.</summary>
    public object Written(Term term, Func<int, Term> termAt, Func<int, object> partOf)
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
            for (var at = termAt(first); at.Kind != NodeKind.Absent; at = termAt(at.B!.Index)) items.Add(partOf(at.A!.Index));
            return Activator.CreateInstance(type, items)!;
        }
    }
}
