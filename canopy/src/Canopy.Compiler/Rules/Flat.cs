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

    public Flat(
        FlatTables tables, (TableBuilder<Node>, TableBuilder<Inside>, TableBuilder<Together>, TableBuilder<Owner>) into,
        IReadOnlyList<(IReadOnlyList<Plan.Rule> Rules, bool IsRepeat)> given, IReadOnlyList<Number> orders, Func<string, RowFunction> functionOf, out Range<Owner> places)
    {
        this.tables = tables;
        (nodes, insides, var groups, owners) = into;
        var all = new List<(object Owner, int Group)>();
        for (var i = 0; i < given.Count; i++)
        {
            all.AddRange(given[i].Rules.Select(rule => ((object)rule, i)));
            all.AddRange(given[i].Rules.SelectMany(r => Checks.Dependencies.FunctionsCalledBy(r, functionOf)).Distinct().OrderBy(f => f, StringComparer.Ordinal).Select(f => ((object)functionOf(f), i)));
        }

        all.AddRange(orders.Select(order => ((object)order, given.Count)));
        Owners = [.. all.Select(o => o.Owner)];
        foreach (var node in Owners.SelectMany(Nodes.All)) Learn(node);
        tables.Fill();

        var together = groups.AddRange([.. given.Select(g => new Together(g.IsRepeat)), new(false)]);
        var ownerPlaces = places = owners.Reserve(all.Count);
        for (var i = 0; i < all.Count; i++) Add(all[i].Owner, ownerPlaces[i], together[all[i].Group]);

        void Learn(object node)
        {
            if (node is Plan.RangePiece) tables.LearnTable(Canopy.Compiler.Reading.Model.Bytes.Name);
            foreach (var property in Shape.Of(node.GetType()).Others)
                switch (property.GetValue(node))
                {
                    case string when node is Plan.TextPiece: break;
                    case string text when Shape.IsTable(property): tables.LearnTable(text); break;
                    case string text: tables.Learn(text); break;
                    case PlanType type: tables.LearnType(type); break;
                }
        }
    }

    /// <summary>Adds a rule, a function or an order. Its parts come before what they are in.</summary>
    void Add(object owner, Ref<Owner> at, Ref<Together> group)
    {
        var known = new Dictionary<object, Ref<Node>>();
        var (order, seen) = (new List<object>(), new HashSet<object>());
        Visit(owner);
        var places = nodes.Reserve(order.Count);
        for (var i = 0; i < order.Count; i++) known[order[i]] = places[i];
        foreach (var node in order)
        {
            var shape = Shape.Of(node.GetType());
            var (parts, singles) = (new List<Inside>(), new Ref<Node>?[3]);
            for (var (role, single) = (0, 0); role < shape.Parts.Count; role++)
            {
                var value = shape.Parts[role].GetValue(node);
                if (value is System.Collections.IEnumerable list)
                {
                    var place = 0;
                    foreach (var item in list) parts.Add(new(known[node], role, place++, known[item]));
                    continue;
                }

                if (single++ < 3) singles[single - 1] = value is null ? null : known[value];
                if (value is not null) parts.Add(new(known[node], role, 0, known[value]));
            }

            insides.AddRange([.. parts]);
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
                    case string text: name ??= text; break;
                    case Enum of: number = System.Convert.ToInt32(of, null); break;
                    case bool of: number = of ? 1 : 0; break;
                    case int of when number == 0: number = of; break;
                }

            nodes[known[node]] = new(shape.Kind, at, type is null ? null : tables.TypeOf(type), singles[0], singles[1], singles[2], table is null ? null : tables.TableOf(table), name is null ? null : tables.NameOf(name), number);
        }

        owners[at] = owner switch
        {
            Plan.Rule rule => new(OwnerKind.Rule, tables.NameOf(rule.Name), group, places, known[owner]),
            RowFunction function => new(OwnerKind.Function, tables.NameOf(function.Name), group, places, known[owner]),
            _ => new(OwnerKind.Order, null, group, places, known[owner]),
        };

        void Visit(object node)
        {
            if (seen.Contains(node)) return;
            foreach (var part in Nodes.Children(node)) Visit(part);
            if (seen.Add(node)) order.Add(node);
        }
    }

    /// <summary>The properties of one kind of node.</summary>
    sealed record Shape(NodeKind Kind, IReadOnlyList<PropertyInfo> Parts, IReadOnlyList<PropertyInfo> Others)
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
