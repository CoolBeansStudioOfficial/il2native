using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace Canopy.Compiler.Rules;

/// <summary>Puts names, types and tables of a plan into the tables that Canopy's own rules read. All are learned before they are filled in.</summary>
sealed class FlatTables(
    TableBuilder<byte> bytes, TableBuilder<Name> names, TableBuilder<Typed> types, TableBuilder<Field> fields, TableBuilder<Declared> declared,
    Func<string, TableDeclaration> tableOf, Func<string, TypeDeclaration?> declarationOf)
{
    readonly SortedSet<string> texts = new(StringComparer.Ordinal);
    readonly SortedSet<string> tables = new(StringComparer.Ordinal);
    readonly HashSet<string> named = [];
    readonly Dictionary<string, Ref<Name>> nameOf = new(StringComparer.Ordinal);
    readonly Dictionary<string, Ref<Declared>> placeOf = new(StringComparer.Ordinal);
    readonly Dictionary<PlanType, Ref<Typed>> typeOf = [];

    /// <summary>The tables, by their numbers.</summary>
    public IReadOnlyList<TableDeclaration> Tables { get; private set; } = [];

    /// <summary>The names, by their numbers.</summary>
    public IReadOnlyList<string> Names { get; private set; } = [];

    /// <summary>Whether <see cref="FillNumbers"/> will be asked for. The names of all values of enums are learned only then.</summary>
    public bool HasNumbers { get; init; }

    public void Learn(string text) => texts.Add(text);

    public void LearnTable(string name)
    {
        if (!tables.Add(name)) return;
        texts.Add(name);
        foreach (var column in tableOf(name).Columns)
        {
            texts.Add(column.Name);
            LearnType(column.Type);
        }
    }

    public void LearnType(PlanType type)
    {
        switch (type)
        {
            case RefType row: LearnTable(row.Table); break;
            case RangeType range: LearnTable(range.Table); break;
            case OptionalType optional: LearnType(optional.Of); break;
            case SetType set: LearnType(set.Of); break;
            case NamedType { Name: var name } when named.Add(name):
                texts.Add(name);
                if (declarationOf(name) is StructDeclaration structure)
                    foreach (var field in structure.Fields)
                    {
                        texts.Add(field.Name);
                        LearnType(field.Type);
                    }
                else if (HasNumbers && declarationOf(name) is EnumDeclaration numbers)
                    foreach (var value in numbers.Values) texts.Add(value.Name);

                break;
        }
    }

    /// <summary>Learns what a node of a plan names itself, without its parts.</summary>
    /// <param name="hasTexts">Whether texts that are written are names too.</param>
    public void LearnNode(object node, bool hasTexts = false)
    {
        if (node is Plan.RangePiece) LearnTable(Model.Bytes.Name);
        foreach (var property in Flat.Shape.Of(node.GetType()).Others)
            switch (property.GetValue(node))
            {
                case string when node is Plan.TextPiece && !hasTexts: break;
                case string text when Flat.Shape.IsTable(property): LearnTable(text); break;
                case string text: Learn(text); break;
                case PlanType type: LearnType(type); break;
            }
    }

    /// <summary>Adds everything that was learned, names and tables in order.</summary>
    public void Fill()
    {
        Tables = [.. tables.Select(tableOf)];
        Names = [.. texts];
        foreach (var text in texts) nameOf.Add(text, names.Add(new(Bytes(text))));
        var places = declared.Reserve(Tables.Count);
        for (var i = 0; i < Tables.Count; i++) placeOf.Add(Tables[i].Name, places[i]);
        for (var i = 0; i < Tables.Count; i++)
        {
            var columns = Fields(Tables[i].Columns);
            declared[places[i]] = Tables[i] is FactTable fact
                ? new(nameOf[fact.Name], columns, true, fact.Combine, fact.Keys, fact.Limit, fact.Nesting, false, i)
                : new(nameOf[Tables[i].Name], columns, false, default, Tables[i].Columns.Count, 0, 0, Tables[i].Name == Model.Bytes.Name, i);
        }
    }

    /// <summary>The types, each with its row.</summary>
    public IReadOnlyDictionary<PlanType, Ref<Typed>> Types => typeOf;

    /// <summary>Adds the numbers of all enums that <see cref="TypeOf"/> was asked for so far.</summary>
    public void FillNumbers(TableBuilder<EnumNumber> numbers)
    {
        foreach (var (type, place) in typeOf)
            if (type is NamedType { Name: var name } && declarationOf(name) is EnumDeclaration declaration)
                foreach (var value in declaration.Values)
                    numbers.Add(new(place, nameOf[value.Name], value.Number.StartsWith('-') ? long.Parse(value.Number, System.Globalization.CultureInfo.InvariantCulture) : unchecked((long)ulong.Parse(value.Number, System.Globalization.CultureInfo.InvariantCulture))));
    }

    public Range<byte> Bytes(string text) => bytes.AddRange(Encoding.UTF8.GetBytes(text));

    public Ref<Name> NameOf(string text) => nameOf[text];

    /// <summary>Whether anything here has a name.</summary>
    public bool HasName(string text) => nameOf.ContainsKey(text);

    /// <summary>A name that is only known after <see cref="Fill"/>.</summary>
    public Ref<Name> Later(string text) => nameOf.TryGetValue(text, out var known) ? known : nameOf[text] = names.Add(new(Bytes(text)));

    public Ref<Declared> TableOf(string name) => placeOf[name];

    public Ref<Typed> TypeOf(PlanType type)
    {
        if (typeOf.TryGetValue(type, out var known)) return known;
        var none = Range<Field>.Empty;
        return typeOf[type] = types.Add(type switch
        {
            PrimitiveType primitive => new(TypeForm.Primitive, primitive.Kind, null, null, none, null, Layouts.IsSmall(primitive.Kind, null)),
            RefType row => new(TypeForm.Ref, default, placeOf[row.Table], null, none, null, false),
            RangeType range => new(TypeForm.Range, default, placeOf[range.Table], null, none, null, false),
            OptionalType optional => new(TypeForm.Optional, default, null, TypeOf(optional.Of), none, null, false),
            SetType set => new(TypeForm.Set, default, null, TypeOf(set.Of), none, null, false),
            NamedType named => declarationOf(named.Name) switch
            {
                StructDeclaration structure => new(TypeForm.Named, default, null, null, Fields(structure.Fields), nameOf[named.Name], false),
                EnumDeclaration numbers => new(TypeForm.Named, numbers.Underlying, null, null, none, nameOf[named.Name], Layouts.IsSmall(numbers.Underlying, numbers)),
                _ => new(TypeForm.Named, default, null, null, none, nameOf[named.Name], false),
            },
            _ => throw new NotSupportedException(type.GetType().Name),
        });
    }

    // The types come first, because a struct among them has fields of its own, and these must follow each other.
    Range<Field> Fields(Seq<Column> columns)
    {
        var known = columns.Select(c => new Field(nameOf[c.Name], TypeOf(c.Type))).ToList();
        return fields.AddRange([.. known]);
    }
}
