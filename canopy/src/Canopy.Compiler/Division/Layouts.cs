using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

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
sealed class Layouts(Library contents, ColumnsKept? columns = null)
{
    readonly Dictionary<string, TypeDeclaration> types = contents.Types.ToDictionary(t => t.Name);
    readonly Dictionary<string, Function> functions = contents.Functions.ToDictionary(f => f.Name);

    public Dictionary<string, TableLayout> Tables { get; } = [];

    readonly Dictionary<PlanType, IReadOnlyList<(Primitive Kind, IReadOnlyList<string> Values, int Stride)>> numbered = [];

    /// <summary>The values of each leaf of a type that a state has, in the order of their digits, and what the next digit adds.</summary>
    public IReadOnlyList<(Primitive Kind, IReadOnlyList<string> Values, int Stride)> Numbered(PlanType type) => numbered.TryGetValue(type, out var known) ? known : numbered[type] = Number(type);

    IReadOnlyList<(Primitive, IReadOnlyList<string>, int)> Number(PlanType type)
    {
        // The type's leaves and the values that it states are told to the rules, which number them.
        var stated = Stated(type).ToList();
        if (stated.Count == 0) return [];
        var input = new Rules.StateNumbering.Input();
        for (var i = 0; i < stated.Count; i++)
        {
            var leaf = input.StateLeaf.Add(new(i, i == stated.Count - 1));
            var values = stated[i].Values.ToList();
            for (var p = 0; p < values.Count; p++) input.LeafValue.Add(new(leaf, p, values.IndexOf(values[p])));
        }

        var result = OwnRules.Finish(options => Rules.StateNumbering.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var values_ = output.DigitValue.ToLookup(v => v.Place);
        return [.. output.LeafDigit.OrderBy(d => d.Place).Select(d => (stated[d.Place].Kind, (IReadOnlyList<string>)[.. values_[d.Place].OrderBy(v => v.Digit).Select(v => stated[d.Place].Values[v.Position])], d.Stride))];

        IEnumerable<(Primitive Kind, IReadOnlyList<string> Values)> Stated(PlanType of) =>
            Structure(of) is { } structure ? structure.Fields.SelectMany(f => Stated(f.Type))
            : of is NamedType named ? [(Leaves(of)[0], [.. Enumeration(named).Values.Select(v => v.Number)])]
            : [(Primitive.Bool, ["false", "true"])];
    }

    readonly Dictionary<string, Description> descriptions = contents.Descriptions.ToDictionary(d => d.Name);

    public Library Contents => contents;

    public Function Function(string name) => functions[name];

    public Description Description(string name) => descriptions[name];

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

    /// <summary>The words that order a value. A missing reference is -1.</summary>
    public IReadOnlyList<Primitive> Words(PlanType type) =>
        type is OptionalType { Of: RefType } ? [Primitive.I32] : [.. Leaves(type).SelectMany(k => Enumerable.Repeat(Primitive.U32, IsWide(k) ? 2 : 1))];

    /// <summary>How a value is stored, as <see cref="ColumnChoosing"/> says: a letter for each column.</summary>
    public string Storage(PlanType type) => columns!.Of(KindOf(type));

    /// <summary>The same for a column of a table.</summary>
    public string Storage(TableDeclaration table, int column) => columns!.Of(KindOf(table, column));

    public ColumnsKept.Kind KindOf(PlanType type) => new(Described(type).ToSeq(), false, false, false);

    public ColumnsKept.Kind KindOf(TableDeclaration table, int column) => new(
        Described(table.Columns[column].Type).ToSeq(), table is InputTable, table.Name == Reading.Model.Bytes.Name, table is FactTable { Combine: Combining.Sum } fact && column == fact.Keys);

    public static bool IsWide(Primitive kind) => kind is Primitive.I64 or Primitive.U64 or Primitive.F64;

    /// <summary>The leaves of a value, with what says how each is stored.</summary>
    /// <param name="isWhole">Whether it is all there is to store.</param>
    public IEnumerable<(Primitive Kind, bool FitsByte, bool IsOfReference, bool IsOfWhole)> Described(PlanType type, bool isWhole = true) => type switch
    {
        PrimitiveType primitive => [(primitive.Kind, IsSmall(primitive.Kind, null), false, false)],
        OptionalType optional => [(Primitive.Bool, true, optional.Of is RefType, isWhole), .. Described(optional.Of, false)],
        NamedType named when types[named.Name] is EnumDeclaration e => [(e.Underlying, IsSmall(e.Underlying, e), false, false)],
        NamedType => Structure(type)!.Fields.SelectMany(f => Described(f.Type, false)),
        _ => Leaves(type).Select(kind => (kind, false, false, false)),
    };

    /// <summary>Whether a byte without a sign holds every value.</summary>
    public static bool IsSmall(Primitive kind, EnumDeclaration? values) =>
        values is null ? kind is Primitive.Bool or Primitive.U8 : values.Values.All(v => byte.TryParse(v.Number, out _));
}

/// <summary>
/// How values and columns are stored, as rules say. It depends only on what their leaves are, so it is asked about those: plans may have types and
/// tables of the same name that are not the same, and whatever is asked for that was not asked before is asked for then.
/// </summary>
sealed class ColumnsKept
{
    /// <summary>All that says how something is stored.</summary>
    public readonly record struct Kind(Seq<(Primitive Kind, bool FitsByte, bool IsOfReference, bool IsOfWhole)> Leaves, bool IsInput, bool IsText, bool IsTotal);

    readonly Dictionary<Kind, string> known = [];

    public string Of(Kind kind)
    {
        if (!known.ContainsKey(kind)) Learn([kind]);
        return known[kind];
    }

    /// <summary>Has the rules say it for several at once.</summary>
    public void Learn(IEnumerable<Kind> kinds)
    {
        var asked = kinds.Where(k => !known.ContainsKey(k)).Distinct().ToList();
        if (asked.Count == 0) return;
        var input = new ColumnStoring.Input();
        var owners = new List<int>();
        foreach (var (of, kind) in asked.Index())
        {
            List<StoredLeaf> leaves = [.. kind.Leaves.Select((l, place) => new StoredLeaf(of, place, l.Kind, l.FitsByte, l.IsOfReference, l.IsOfWhole, kind.IsInput, kind.IsText, kind.IsTotal))];
            owners.AddRange(leaves.Select(_ => of));
            input.StoredLeaf.AddRange([.. leaves]);
        }

        var result = OwnRules.Finish(options => ColumnStoring.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var found = output.ColumnOfLeaf.ToLookup(c => owners[c.Leaf.Index]);
        foreach (var (of, kind) in asked.Index())
            known.Add(kind, string.Concat(found[of].OrderBy(c => c.Place).Select(c => c.As switch { Stored.Wide => 'w', Stored.Small => 's', Stored.Text => 'b', _ => 'n' })));
    }
}
