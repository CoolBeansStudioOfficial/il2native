using System.Reflection;
using System.Text;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>Puts rules, row functions and tables of a plan into the tables that Canopy's own rules read.</summary>
sealed class Flat
{
    readonly TableBuilder<Name> names;
    readonly TableBuilder<Typed> types;
    readonly TableBuilder<Field> fields;
    readonly TableBuilder<Declared> declared;
    readonly TableBuilder<Node> nodes;
    readonly TableBuilder<Inside> insides;
    readonly TableBuilder<Together> groups;
    readonly TableBuilder<Owner> owners;
    readonly Func<string, TypeDeclaration?> declarationOf;
    readonly Dictionary<string, Ref<Name>> nameOf = new(StringComparer.Ordinal);
    readonly Dictionary<PlanType, Ref<Typed>> typeOf = [];
    readonly Dictionary<string, Ref<Declared>> tableOf = new(StringComparer.Ordinal);

    /// <summary>The names of the tables, by their numbers.</summary>
    public IReadOnlyList<TableDeclaration> Tables { get; }

    /// <summary>The rules, functions and orders, by their numbers.</summary>
    public IReadOnlyList<object> Owners { get; }

    public Flat(
        TableBuilder<byte> bytes, (TableBuilder<Name>, TableBuilder<Typed>, TableBuilder<Field>, TableBuilder<Declared>, TableBuilder<Node>, TableBuilder<Inside>, TableBuilder<Together>, TableBuilder<Owner>) into,
        IReadOnlyList<(IReadOnlyList<Plan.Rule> Rules, bool IsRepeat)> given, IReadOnlyList<Number> orders,
        Func<string, Function> functionOf, Func<string, TableDeclaration> tableOf, Func<string, TypeDeclaration?> declarationOf)
    {
        (names, types, fields, declared, nodes, insides, groups, owners) = into;
        this.declarationOf = declarationOf;
        var all = new List<(object Owner, int Group)>();
        for (var i = 0; i < given.Count; i++)
        {
            all.AddRange(given[i].Rules.Select(rule => ((object)rule, i)));
            all.AddRange(given[i].Rules.SelectMany(r => Checks.Dependencies.FunctionsCalledBy(r, functionOf)).Distinct().OrderBy(f => f, StringComparer.Ordinal).Select(f => ((object)functionOf(f), i)));
        }

        all.AddRange(orders.Select(order => ((object)order, given.Count)));
        Owners = [.. all.Select(o => o.Owner)];

        // Everything that is named anywhere comes first, and in order.
        var (texts, named, structs) = (new SortedSet<string>(StringComparer.Ordinal), new SortedSet<string>(StringComparer.Ordinal), new HashSet<string>());
        foreach (var node in Owners.SelectMany(Nodes.All)) Learn(node);
        Tables = [.. named.Select(tableOf)];
        foreach (var text in texts) nameOf.Add(text, names.Add(new(bytes.AddRange(Encoding.UTF8.GetBytes(text)))));
        var places = declared.Reserve(Tables.Count);
        for (var i = 0; i < Tables.Count; i++) this.tableOf.Add(Tables[i].Name, places[i]);
        for (var i = 0; i < Tables.Count; i++)
        {
            var columns = fields.AddRange([.. Tables[i].Columns.Select(c => new Field(nameOf[c.Name], TypeOf(c.Type)))]);
            declared[places[i]] = Tables[i] is FactTable fact
                ? new(nameOf[fact.Name], columns, true, fact.Combine, fact.Keys, fact.Limit, fact.Nesting)
                : new(nameOf[Tables[i].Name], columns, false, default, Tables[i].Columns.Count, 0, 0);
        }

        var together = groups.AddRange([.. given.Select(g => new Together(g.IsRepeat)), new(false)]);
        var ownerPlaces = owners.Reserve(all.Count);
        for (var i = 0; i < all.Count; i++) Add(all[i].Owner, ownerPlaces[i], together[all[i].Group]);

        void Learn(object node)
        {
            if (node is Plan.RangePiece) LearnTable(Canopy.Compiler.Reading.Model.Bytes.Name);
            foreach (var property in Shape.Of(node.GetType()).Others)
                switch (property.GetValue(node))
                {
                    case string text when Shape.IsTable(property): LearnTable(text); break;
                    case string text: texts.Add(text); break;
                    case PlanType type: LearnType(type); break;
                }
        }

        void LearnTable(string name)
        {
            if (!named.Add(name)) return;
            texts.Add(name);
            foreach (var column in tableOf(name).Columns)
            {
                texts.Add(column.Name);
                LearnType(column.Type);
            }
        }

        void LearnType(PlanType type)
        {
            switch (type)
            {
                case RefType row: LearnTable(row.Table); break;
                case RangeType range: LearnTable(range.Table); break;
                case OptionalType optional: LearnType(optional.Of); break;
                case SetType set: LearnType(set.Of); break;
                case NamedType named when structs.Add(named.Name) && declarationOf(named.Name) is StructDeclaration structure:
                    foreach (var field in structure.Fields)
                    {
                        texts.Add(field.Name);
                        LearnType(field.Type);
                    }

                    break;
            }
        }
    }

    Ref<Typed> TypeOf(PlanType type)
    {
        if (typeOf.TryGetValue(type, out var known)) return known;
        var none = Range<Field>.Empty;
        return typeOf[type] = types.Add(type switch
        {
            PrimitiveType primitive => new(TypeForm.Primitive, primitive.Kind, null, null, none),
            RefType row => new(TypeForm.Ref, default, tableOf[row.Table], null, none),
            RangeType range => new(TypeForm.Range, default, tableOf[range.Table], null, none),
            OptionalType optional => new(TypeForm.Optional, default, null, TypeOf(optional.Of), none),
            SetType set => new(TypeForm.Set, default, null, TypeOf(set.Of), none),
            NamedType named when declarationOf(named.Name) is StructDeclaration structure =>
                new(TypeForm.Named, default, null, null, fields.AddRange([.. structure.Fields.Select(f => (nameOf[f.Name], TypeOf(f.Type))).ToList().Select(f => new Field(f.Item1, f.Item2))])),
            _ => new(TypeForm.Named, default, null, null, none),
        });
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
                    case string text when Shape.IsTable(property): table ??= text; break;
                    case string text: name ??= text; break;
                    case Enum of: number = System.Convert.ToInt32(of, null); break;
                    case bool of: number = of ? 1 : 0; break;
                    case int of when number == 0: number = of; break;
                }

            nodes[known[node]] = new(shape.Kind, at, type is null ? null : TypeOf(type), singles[0], singles[1], singles[2], table is null ? null : tableOf[table], name is null ? null : nameOf[name], number);
        }

        owners[at] = owner switch
        {
            Plan.Rule rule => new(OwnerKind.Rule, nameOf[rule.Name], group, places, known[owner]),
            Function function => new(OwnerKind.Function, nameOf[function.Name], group, places, known[owner]),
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
