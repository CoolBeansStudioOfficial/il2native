using System.Text;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>What an expression that a kernel asks for the value of has around it.</summary>
sealed class Around
{
    readonly StringBuilder key = new();

    public HashSet<int> Seen { get; } = [];

    /// <summary>What nodes stand for, and which variables are names for others.</summary>
    public List<(int Node, Ref<Recorded> Is)> Standing { get; } = [];
    public List<(int Variable, int Is)> Defined { get; } = [];

    /// <summary>Variables that are rows which the kernel goes over.</summary>
    public List<int> Own { get; } = [];
    public SortedSet<int> Places { get; } = [];

    /// <summary>The bodies that calls go to, and where sets are that still grow.</summary>
    public List<(int Node, int Body)> Calls { get; } = [];
    public List<(int Node, int Place)> Looks { get; } = [];

    /// <summary>Says all of it. Two that say the same are one.</summary>
    public string Key(int body)
    {
        key.Clear().Append(body);
        foreach (var (node, value) in Standing) key.Append($" {node}={value.Index}");
        foreach (var (node, value) in Defined) key.Append($" {node}:{value}");
        foreach (var node in Own) key.Append($" {node}!");
        foreach (var place in Places) key.Append($" @{place}");
        foreach (var (node, value) in Calls) key.Append($" {node}>{value}");
        foreach (var (node, value) in Looks) key.Append($" {node}?{value}");
        return key.ToString();
    }
}

/// <summary>Where a table is at some time, for the rules.</summary>
/// <param name="Columns">Where each column is, or null for one that is the number of the row.</param>
sealed record Placing(
    TableDeclaration Table, Ref<FactPlace>? Fact, Ref<Kept>? Members, Ref<Kept>? Nesting, int Grown, Ref<Kept>? Owners, PlanType? OwnedBy, Ref<Kept>? Finding,
    IReadOnlyList<(string Name, Ref<Kept>? Kept, bool IsWord)> Columns);

/// <summary>Puts the expressions that kernels ask for into tables, each once, with what is around them. Rules find their values.</summary>
sealed class Expressions(BodyLowering.Input input)
{
    /// <summary>Everything that is a part of one comes before it.</summary>
    readonly List<Expr> all = [];
    readonly Dictionary<Expr, int> numbers = [];
    readonly Dictionary<string, Ref<SaidSetting>> settings = [];
    readonly List<(Ref<SaidSetting> In, Around Is)> around = [];
    readonly List<Placing> places = [];
    readonly Dictionary<PlanType, (Ref<Shape>? Shape, int Size, Primitive Kind, int Words, Ref<Shape>? WordShape, Primitive WordKind)> types = [];
    readonly Dictionary<(PlanType Struct, string Field), int> fields = [];
    readonly Dictionary<string, TableDeclaration> tables = new() { [Reading.Model.Bytes.Name] = Reading.Model.Bytes };
    readonly Dictionary<string, TypeDeclaration> declarations = [];
    FlatTables? flat;

    /// <summary>Learns what is declared in a plan.</summary>
    public void Learn(Library contents)
    {
        foreach (var table in contents.Tables) tables.TryAdd(table.Name, table);
        foreach (var type in contents.Types) declarations.TryAdd(type.Name, type);
    }

    /// <summary>The number of an expression.</summary>
    public int NumberOf(Expr expr, Layouts layouts, Bodies bodies)
    {
        if (numbers.TryGetValue(expr, out var known)) return known;
        foreach (var part in Nodes.Children(expr)) NumberOf((Expr)part, layouts, bodies);
        LearnType(expr.Type, layouts, bodies);
        if (expr is FieldOf field)
            fields.TryAdd((field.Value.Type, field.Name), layouts.Structure(field.Value.Type)!.Fields.TakeWhile(f => f.Name != field.Name).Sum(f => layouts.Leaves(f.Type).Count));
        all.Add(expr);
        return numbers[expr] = all.Count - 1;
    }

    void LearnType(PlanType type, Layouts layouts, Bodies bodies)
    {
        if (types.ContainsKey(type)) return;
        var (leaves, words) = (layouts.Leaves(type), layouts.Words(type));
        types.Add(type, (bodies.ShapeOf(type, layouts), leaves.Count, leaves[0], words.Count, words.Count == 1 ? null : bodies.Shape(Grouped.Plain, words), words[0]));
    }

    public int Add(Placing place, Layouts layouts, Bodies bodies)
    {
        tables.TryAdd(place.Table.Name, place.Table);
        if (place.OwnedBy is { } type) LearnType(type, layouts, bodies);
        places.Add(place);
        return places.Count - 1;
    }

    /// <summary>What is around something, once for all that have the same.</summary>
    public Ref<SaidSetting> Add(Around one, Ref<SaidBody> body, int order)
    {
        var key = one.Key(body.Index);
        if (settings.TryGetValue(key, out var known)) return known;
        var place = settings[key] = input.SaidSetting.Add(new(body, order));
        around.Add((place, one));
        return place;
    }

    /// <summary>The names by their numbers.</summary>
    public IReadOnlyList<string> Names => flat!.Names;

    public Ref<Name> NameOf(string text) => flat!.NameOf(text);

    /// <summary>Fills the tables, once everything is asked.</summary>
    /// <param name="texts">What else has to have a name.</param>
    /// <returns>The nodes by the numbers of their expressions.</returns>
    public Range<Node> Fill(IEnumerable<string> texts)
    {
        flat = new(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], declarations.GetValueOrDefault);
        foreach (var text in texts) flat.Learn(text);
        foreach (var expr in all) flat.LearnNode(expr);
        foreach (var type in types.Keys) flat.LearnType(type);
        foreach (var place in places) flat.LearnTable(place.Table.Name);
        flat.Fill();
        var nodes = input.Node.Reserve(all.Count);
        if (all.Count == 0) return nodes;
        var owner = input.Owner.Add(new(OwnerKind.Order, null, input.Together.Add(new(false)), nodes, nodes[all.Count - 1]));
        for (var i = 0; i < all.Count; i++)
        {
            var (row, parts) = Flat.RowOf(all[i], nodes[i], owner, flat, part => nodes[numbers[(Expr)part]], i);
            input.Node[nodes[i]] = row;
            input.Inside.AddRange([.. parts]);
        }

        foreach (var (type, known) in types) input.TypeShape.Add(new(flat.TypeOf(type), known.Shape, known.Size, known.Kind, known.Words, known.WordShape, known.WordKind));
        foreach (var ((type, field), first) in fields) input.FieldPlace.Add(new(flat.TypeOf(type), flat.NameOf(field), first));
        List<Ref<Placement>> placed = [];
        foreach (var place in places)
        {
            placed.Add(input.Placement.Add(new(
                flat.TableOf(place.Table.Name), place.Fact, place.Members, place.Nesting, place.Grown, place.Owners, place.OwnedBy is { } type ? flat.TypeOf(type) : null, place.Finding)));
            foreach (var column in place.Columns) input.PlacedColumn.Add(new(placed[^1], flat.NameOf(column.Name), column.Kept, column.IsWord));
        }

        foreach (var (at, one) in around)
        {
            foreach (var (node, value) in one.Standing) input.SaidStanding.Add(new(at, nodes[node], value));
            foreach (var (node, value) in one.Defined) input.SaidDefinition.Add(new(at, nodes[node], nodes[value]));
            foreach (var node in one.Own) input.SaidRow.Add(new(at, nodes[node]));
            foreach (var place in one.Places) input.SaidPlacement.Add(new(at, placed[place]));
            foreach (var (node, body) in one.Calls) input.SaidCallee.Add(new(at, nodes[node], body));
            foreach (var (node, place) in one.Looks) input.SaidGrowing.Add(new(at, nodes[node], placed[place]));
        }

        return nodes;
    }
}
