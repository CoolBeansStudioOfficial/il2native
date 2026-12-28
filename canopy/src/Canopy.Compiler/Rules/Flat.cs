using System.Reflection;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>Puts rules, row functions and tables of a plan into the tables that Canopy's own rules read.</summary>
sealed class Flat
{
    readonly TableBuilder<Node> nodes;
    readonly TableBuilder<Inside> insides;
    readonly TableBuilder<Owner> owners;
    readonly FlatTables tables;

    /// <summary>The tables, by their numbers.</summary>
    public IReadOnlyList<TableDeclaration> Tables => tables.Tables;

    /// <summary>The rules, functions and orders, by their numbers.</summary>
    public IReadOnlyList<object> Owners { get; }

    /// <summary>What each node is in the plan, by its number.</summary>
    public List<object> Parts { get; } = [];

    /// <summary>The rules that belong together, in the order given.</summary>
    public IReadOnlyList<Ref<Together>> Groups { get; }

    /// <param name="others">Orders and solutions. They come after all rules and functions.</param>
    /// <param name="functionOf">The row functions, or null if they are of no interest.</param>
    /// <param name="addsOnlyFunctionsOfOthers">Whether only the functions that <paramref name="others"/> call are added, and after everything else, so that the
    /// rest has the places that it has without them.</param>
    public Flat(
        FlatTables tables, (TableBuilder<Node>, TableBuilder<Inside>, TableBuilder<Together>, TableBuilder<Owner>) into,
        IReadOnlyList<(IReadOnlyList<Plan.Rule> Rules, bool IsRepeat)> given, IReadOnlyList<object> others, Func<string, RowFunction>? functionOf, out Range<Owner> places, bool addsOnlyFunctionsOfOthers = false)
    {
        this.tables = tables;
        (nodes, insides, var groups, owners) = into;
        var all = new List<(object Owner, int Group)>();
        var last = new List<(object Owner, int Group)>();
        for (var i = 0; i < given.Count; i++)
        {
            all.AddRange(given[i].Rules.Select(rule => ((object)rule, i)));
            if (!addsOnlyFunctionsOfOthers) AddFunctions(given[i].Rules, i);
        }

        AddFunctions(others.Where(o => o is Solved or RowFunction or Expr), given.Count);
        all.AddRange(others.Select(other => (other, given.Count)));
        all.AddRange(last);
        Owners = [.. all.Select(o => o.Owner)];
        foreach (var node in Owners.SelectMany(Nodes.All)) tables.LearnNode(node);
        tables.Fill();

        var together = groups.AddRange([.. given.Select(g => new Together(g.IsRepeat)), new(false)]);
        Groups = [.. given.Select((_, i) => together[i])];
        var ownerPlaces = places = owners.Reserve(all.Count);
        for (var i = 0; i < all.Count; i++) Add(all[i].Owner, ownerPlaces[i], together[all[i].Group]);

        void AddFunctions(IEnumerable<object> callers, int group)
        {
            if (functionOf is null) return;
            var known = new HashSet<string>();
            foreach (var caller in callers) known.UnionWith(Nodes.AllCalled(caller, functionOf).OfType<RowFunction>().Select(f => f.Name));
            (addsOnlyFunctionsOfOthers ? last : all).AddRange(known.OrderBy(name => name, StringComparer.Ordinal).Select(name => ((object)functionOf(name), group)));
        }
    }

    /// <summary>Adds a rule, a function, an order or a solution. Its parts come before what they are in.</summary>
    void Add(object owner, Ref<Owner> at, Ref<Together> group)
    {
        var known = new Dictionary<object, Ref<Node>>();
        var (order, seen) = (new List<object>(), new HashSet<object>());
        Visit(owner);
        var places = nodes.Reserve(order.Count);
        for (var i = 0; i < order.Count; i++) known[order[i]] = places[i];
        foreach (var node in order)
        {
            var (row, parts) = RowOf(node, known[node], at, tables, part => known[part], known[node].Index);
            insides.AddRange([.. parts]);
            nodes[known[node]] = row;
            Parts.Add(node);
        }

        owners[at] = owner switch
        {
            Plan.Rule rule => new(OwnerKind.Rule, tables.NameOf(rule.Name), group, places, known[owner]),
            RowFunction function => new(OwnerKind.Function, tables.NameOf(function.Name), group, places, known[owner]),
            Solved solution => new(OwnerKind.Solution, tables.NameOf(solution.Name), group, places, known[owner]),
            _ => new(OwnerKind.Order, null, group, places, known[owner]),
        };

        void Visit(object node)
        {
            if (seen.Contains(node)) return;
            foreach (var part in Nodes.Children(node)) Visit(part);
            if (seen.Add(node)) order.Add(node);
        }
    }

    /// <summary>The row of a node, and where its parts are in it.</summary>
    /// <param name="partOf">The row of a part.</param>
    /// <param name="rank">Its number among all.</param>
    internal static (Node Row, IReadOnlyList<Inside> Parts) RowOf(object node, Ref<Node> at, Ref<Owner> owner, FlatTables tables, Func<object, Ref<Node>> partOf, int rank)
    {
        var shape = Shape.Of(node.GetType());
        var (parts, singles) = (new List<Inside>(), new Ref<Node>?[3]);
        for (var (role, single) = (0, 0); role < shape.Parts.Count; role++)
        {
            var value = shape.Parts[role].GetValue(node);
            if (value is System.Collections.IEnumerable list)
            {
                var place = 0;
                foreach (var item in list) parts.Add(new(at, role, place++, partOf(item)));
                continue;
            }

            if (single++ < 3) singles[single - 1] = value is null ? null : partOf(value);
            if (value is not null) parts.Add(new(at, role, 0, partOf(value)));
        }

        PlanType? type = null;
        string? table = null, name = null;
        var number = 0;
        if (node is Plan.RangePiece) table = Canopy.Compiler.Reading.Model.Bytes.Name;
        foreach (var property in shape.Others)
            switch (property.GetValue(node))
            {
                case PlanType of: type = of; break;
                case string when node is Plan.TextPiece: break;
                case string text when Shape.IsTable(property): table ??= text; break;
                case string text:
                    name ??= text;
                    if (node is Plan.Const) number = text switch { "true" => 1, "false" => 2, "0" => 3, _ => 0 };
                    break;
                case Enum of: number = System.Convert.ToInt32(of, null); break;
                case bool of: number = of ? 1 : 0; break;
                case int of when number == 0: number = of; break;
            }

        return (new Node(shape.Kind, owner, type is null ? null : tables.TypeOf(type), singles[0], singles[1], singles[2], table is null ? null : tables.TableOf(table), name is null ? null : tables.NameOf(name), number, rank), parts);
    }

    /// <summary>The properties of one kind of node.</summary>
    internal sealed record Shape(NodeKind Kind, IReadOnlyList<PropertyInfo> Parts, IReadOnlyList<PropertyInfo> Others)
    {
        static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Shape> Known = new();

        public static Shape Of(Type type) => Known.GetOrAdd(type, static type =>
        {
            var properties = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First().GetParameters().Select(p => type.GetProperty(p.Name!)!).ToList();
            return new(Enum.Parse<NodeKind>(type.Name), [.. properties.Where(p => Nodes.IsPart(p.PropertyType))], [.. properties.Where(p => !Nodes.IsPart(p.PropertyType))]);
        });

        /// <summary>Whether a text names a table and not a column or a function.</summary>
        public static bool IsTable(PropertyInfo property) => property.Name is "Table" or "Fact" or "Links";
    }
}
