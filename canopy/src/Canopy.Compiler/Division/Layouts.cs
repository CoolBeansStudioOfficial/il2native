using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>One number, bool or reference inside a kernel.</summary>
readonly record struct Leaf(string Text, Primitive Kind)
{
    /// <summary>Something whose kind does not matter.</summary>
    public static implicit operator Leaf(string text) => new(text, default);
}

/// <summary>A value inside a kernel, as the leaves of its type.</summary>
/// <param name="Set">For a set, the fact that holds its members.</param>
sealed record Value(PlanType Type, IReadOnlyList<Leaf> Leaves, string? Set = null)
{
    public Leaf Only => Leaves.Count == 1 ? Leaves[0] : throw new InvalidOperationException($"{Type} is not one leaf.");

    public Value Part(int start, PlanType type, int count) => new(type, [.. Leaves.Skip(start).Take(count)]);
}

/// <summary>Where the rows of a relation keep a variable.</summary>
/// <param name="Columns">Its columns, or none if it is the number of the row.</param>
/// <param name="IsInverted">Whether the column counts what makes a bool false.</param>
sealed record Source(PlanType Type, IReadOnlyList<int> Columns, string? Set = null, bool IsInverted = false);

/// <summary>A place for the fact of every row of another table.</summary>
/// <param name="IsThere">Says which rows have one, or -1 if the value does, or <see cref="Always"/>.</param>
/// <param name="Columns">The value, or the one word that orders it.</param>
/// <param name="IsWord">Whether it is that word. Then a row without a fact has what that means, if it means a value.</param>
sealed record Direct(int IsThere, IReadOnlyList<int> Columns, bool IsWord)
{
    /// <summary>In place of a column: every row has a fact.</summary>
    public const int Always = -2;
}

/// <summary>Where a table is.</summary>
sealed class TableLayout(TableDeclaration table, int rows, IReadOnlyList<IReadOnlyList<int>> columns)
{
    public TableDeclaration Table => table;

    public int Rows => rows;

    /// <summary>The stored columns of each column of the table.</summary>
    public IReadOnlyList<IReadOnlyList<int>> Columns => columns;

    /// <summary>For facts read through a row: the place of the row's fact, or -1.</summary>
    public int Index { get; set; } = -1;

    /// <summary>For facts that are only read through a row: where each row has its own. There is no table of them then.</summary>
    public Direct? Direct { get; init; }

    /// <summary>For facts that state a nesting: how deep each row is nested.</summary>
    public int Nesting { get; set; } = -1;

    /// <summary>For facts that the current repeat produces: the number of the growing table, or -1.</summary>
    public int Grown { get; init; } = -1;

    /// <summary>For growing sets read through a row: whose set each member is in.</summary>
    public int Owners { get; init; } = -1;

    /// <summary>For growing sets read through a row: the member after each one. <see cref="First"/> is then the first of a list.</summary>
    public int Next { get; init; } = -1;

    /// <summary>For growing facts on a graphics card: what finds them by the hash of their words, and those words.</summary>
    public int Slots { get; init; } = -1;

    public IReadOnlyList<int> Held { get; init; } = [];

    /// <summary>For growing sets on a graphics card: a mark for each row that they are about.</summary>
    public int Stamps { get; init; } = -1;

    /// <summary>For facts that are still spreading on a graphics card: a bit for each row, or -1.</summary>
    public int Bits { get; init; } = -1;

    /// <summary>For facts that are still spreading and have a value: the word of each row's value so far, or -1.</summary>
    public int Words { get; init; } = -1;

    /// <summary>For sets read through a row: the place of its first member.</summary>
    public int First { get; set; } = -1;

    /// <summary>For sets read through a row: how many members there are, or -1 if the set is unknown.</summary>
    public int Count { get; set; } = -1;

    public int UnknownRows { get; set; }

    public IReadOnlyList<int> Unknown { get; set; } = [];

    public int Position(string column) => table.Columns.ToList().FindIndex(c => c.Name == column);
}

/// <summary>How the types of a plan are stored and taken apart.</summary>
sealed class Layouts(Library contents)
{
    readonly Dictionary<string, TypeDeclaration> types = contents.Types.ToDictionary(t => t.Name);
    readonly Dictionary<string, Function> functions = contents.Functions.ToDictionary(f => f.Name);

    public Dictionary<string, TableLayout> Tables { get; } = [];

    readonly Dictionary<string, Description> descriptions = contents.Descriptions.ToDictionary(d => d.Name);

    public Function Function(string name) => functions[name];

    public Description Description(string name) => descriptions[name];

    public RowFunction RowFunction(string name) => functions.TryGetValue(name, out var function) ? function : descriptions[name];

    public EnumDeclaration Enumeration(NamedType type) => (EnumDeclaration)types[type.Name];

    public StructDeclaration? Structure(PlanType type) => type is NamedType named ? types[named.Name] as StructDeclaration : null;

    /// <summary>
    /// The leaves of a value. An optional begins with whether there is one. A range is its start and count, and a set
    /// is its first member's place and its count, or -1 if it is unknown.
    /// </summary>
    public IReadOnlyList<Primitive> Leaves(PlanType type) => type switch
    {
        PrimitiveType primitive => [primitive.Kind],
        RefType => [Primitive.I32],
        RangeType or SetType => [Primitive.I32, Primitive.I32],
        OptionalType optional => [Primitive.Bool, .. Leaves(optional.Of)],
        NamedType named when types[named.Name] is EnumDeclaration e => [e.Underlying],
        _ => [.. Structure(type)!.Fields.SelectMany(f => Leaves(f.Type))],
    };

    /// <summary>How a value is stored. A missing reference is -1, so it needs no column of its own.</summary>
    public string Storage(PlanType type) =>
        type is OptionalType { Of: RefType } ? "n" : string.Concat(Leaves(type).Select(k => IsWide(k) ? 'w' : 'n'));

    public static bool IsWide(Primitive kind) => kind is Primitive.I64 or Primitive.U64 or Primitive.F64;

    /// <summary>How a column of a table is stored. Totals keep 64 bits, and are narrowed when they are read.</summary>
    public string Storage(TableDeclaration table, int column) =>
        table is FactTable { Combine: Combining.Sum } fact && column == fact.Keys ? "w"
        : table.Name == Reading.Model.Bytes.Name ? "b"
        : table is InputTable ? SmallStorage(table.Columns[column].Type)
        : Storage(table.Columns[column].Type);

    /// <summary>
    /// The same with a byte for each value that fits in one. Only the host writes these columns, so it does not matter that
    /// threads of a graphics card cannot write parts of a word.
    /// </summary>
    string SmallStorage(PlanType type) => type switch
    {
        PrimitiveType { Kind: var kind } when IsSmall(kind, null) => "s",
        NamedType named when Structure(type) is null => IsSmall(Enumeration(named).Underlying, Enumeration(named)) ? "s" : Storage(type),
        NamedType => string.Concat(Structure(type)!.Fields.Select(f => SmallStorage(f.Type))),
        OptionalType { Of: not RefType } optional => "s" + SmallStorage(optional.Of),
        _ => Storage(type),
    };

    /// <summary>Whether a byte without a sign holds every value.</summary>
    public static bool IsSmall(Primitive kind, EnumDeclaration? values) =>
        values is null ? kind is Primitive.Bool or Primitive.U8 : values.Values.All(v => byte.TryParse(v.Number, out _));
}
