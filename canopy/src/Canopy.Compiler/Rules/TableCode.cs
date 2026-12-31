using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What Canopy adds to a table: what scalar execution needs to know about it, the columns of a referenced row, and the fact of one.

/// <summary>A table that a project declares, and what the C# compiler says about it.</summary>
/// <param name="Namespace">Empty for none.</param>
/// <param name="Type">Its whole name in C#.</param>
/// <param name="Name">Its own name.</param>
/// <param name="Local">The same after the types that it is in, as part of an identifier.</param>
/// <param name="Identifier">Its whole name as an identifier.</param>
/// <param name="In">The types that it is in, the outermost first.</param>
/// <param name="Columns">One for each column of the table.</param>
/// <param name="Steps">All that there are, which are the same for every table.</param>
[Table] public readonly partial record struct Source(
    Ref<Declared> Table, Range<byte> Namespace, Range<byte> Type, Range<byte> Name, Range<byte> Local, Range<byte> Identifier, bool IsPublic,
    Range<Container> In, Range<SourceColumn> Columns, Range<LineStep> Steps);

/// <param name="Keyword">What it is declared as, such as a record struct.</param>
[Table] public readonly partial record struct Container(Range<byte> Keyword, Range<byte> Name);

/// <param name="Type">Its type in C#.</param>
/// <param name="Row">For a reference: the type that it refers to.</param>
[Table] public readonly partial record struct SourceColumn(Range<byte> Type, Range<byte> Row);

/// <summary>A column of a table, or a field of a struct in one, once for each place where it is.</summary>
/// <param name="Place">Its number among those beside it.</param>
/// <param name="Of">For a field: what holds the struct.</param>
[Fact(Combine.Any, Nesting = 16)] public readonly partial record struct Part(Ref<Source> In, int Place, Ref<Field> Field, Ref<Part>? Of);

/// <summary>A part and everything that it is inside, with itself.</summary>
[Fact(Combine.Any)] public readonly partial record struct Within(Ref<Part> Part, Ref<Part> Outer);

/// <summary>The column that a part is, or is in.</summary>
[Fact(Combine.Only)] public readonly partial record struct ColumnOfPart(Ref<Part> Part, Ref<Part> Column);

/// <summary>How many places a part takes: one where it begins and one where it ends, and those of everything inside it.</summary>
[Fact(Combine.Sum)] public readonly partial record struct Places(Ref<Part> Part, int Count);

/// <summary>The places of all parts before one that are beside it, or beside others.</summary>
[Fact(Combine.Only)] public readonly partial record struct Beside(Ref<Part> Part, int Before);

/// <summary>The least of these for parts that are beside each other.</summary>
[Fact(Combine.Min)] public readonly partial record struct BesideFirst(Ref<Source> In, Ref<Part>? Of, int Before);

/// <summary>The place where a part begins, in the order in which they are written.</summary>
[Fact(Combine.Sum)] public readonly partial record struct Opens(Ref<Part> Part, int Place);

/// <summary>For a part that is no struct: how many of them and how many stored columns are before it in all tables.</summary>
[Fact(Combine.Only)] public readonly partial record struct LeafNumber(Ref<Part> Part, int Number);

[Fact(Combine.Only)] public readonly partial record struct StoredBefore(Ref<Part> Part, int Count);

[Fact(Combine.Min)] public readonly partial record struct FirstLeaf(Ref<Part> Column, int Number);

[Fact(Combine.Max)] public readonly partial record struct LastLeaf(Ref<Part> Column, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstLeafOf(Ref<Source> Table, int Number);

[Fact(Combine.Max)] public readonly partial record struct LastLeafOf(Ref<Source> Table, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstStored(Ref<Source> Table, int Number);

[Fact(Combine.Sum)] public readonly partial record struct RowSize(Ref<Source> Table, int Bytes);

/// <summary>That the value of a fact has several parts to compare.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsLongValue(Ref<Source> Table);

/// <summary>The first column that has references, which a run changes to its own.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstMoved(Ref<Source> Table, int Place);

/// <summary>The lines of what is written, in their order.</summary>
public enum Line
{
    Begin, Container, Record, Import, Columns, Save, Load, Order, Keys, Combine, NestingOf, Merge, EndOfInfo, EndOfContainer, Properties, Property,
    EndOfProperties, Fact, EndOfNamespace, Access,
}

/// <summary>The pieces of a line, in their order. What there is for each part is between them.</summary>
public enum Step { Begin, Each, Path, Then, PathAgain, Rest, Middle, Open, Zero, Close, End }

/// <summary>A step that a line may have. There is one of each.</summary>
[Table] public readonly partial record struct LineStep(Line Line, Step Step);

/// <summary>Something that is written.</summary>
/// <param name="Phase">Lines that go over all parts more than once do so in phases, and others have one for all steps of a part.</param>
/// <param name="Place">The place of what it is about, for steps that there are several of.</param>
/// <param name="Deep">Which name of a path it is.</param>
/// <param name="About">The part it is about.</param>
/// <param name="Name">For a path: the name.</param>
[Fact(Combine.Any)] public readonly partial record struct Written(Ref<Source> Table, Line Line, Step Phase, int Place, Step Step, int Deep, Ref<Part>? About, Ref<Field>? Name);

/// <summary>How many bytes there are for each table. They follow each other in the order of the tables.</summary>
[Fact(Combine.Sum)] public readonly partial record struct CodeSize(Ref<Source> Table, long Bytes);

[Stage(
    Reads = [typeof(Source), typeof(Container), typeof(SourceColumn), typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(LineStep), typeof(byte)],
    Rules = [typeof(Parting), typeof(Surrounding)])]
public static class TableCode
{
    static Ref<Typed> TypeOf(Ref<Part> part) => part.Field.Type;

    internal static bool IsStruct(Ref<Part> part) => part.Field.Type.Fields.Count > 0;

    static bool IsFact(Ref<Source> table) => table.Table.IsFact;

    static bool HasValue(Ref<Source> table) => table.Table.IsFact && table.Table.Keys < table.Table.Columns.Count;

    /// <summary>Whether a part is the value of a fact, or in it.</summary>
    static bool IsValue(Ref<Part> part) => part.ColumnOfPart is { } column && HasValue(part.In) && column.Place == part.In.Table.Keys;

    static bool IsMoved(Ref<Part> column) => column.Of is null && TypeOf(column).Form is TypeForm.Ref or TypeForm.Range or TypeForm.Optional;

    /// <summary>The nested table that a column refers to a row of, if it does.</summary>
    static bool IsNested(Ref<Part> column)
    {
        var type = TypeOf(column).Form == TypeForm.Optional ? TypeOf(column).Of : TypeOf(column);
        return column.Of is null && type is { } row && row.Form == TypeForm.Ref && row.Declared is { } table && table.IsFact && table.Nesting > 0;
    }

    static bool ComparesValues(Ref<Source> table) => HasValue(table) && table.Table.Combine is Combining.Min or Combining.Max;

    // Where everything is.

    [Rule]
    static Facts<ColumnOfPart> Columns(Table<Within> withins) => from one in withins where one.Outer.Of is null select new ColumnOfPart(one.Part, one.Outer);

    [Rule]
    static Facts<Places> Count(Table<Within> withins) => from one in withins select new Places(one.Outer, 2);

    [Rule]
    static Facts<Beside> BeforeEach(Table<Part> parts) =>
        from one in (from part in parts.Rows orderby part.In, part.Of, part.Place, part select part).RunningTotal(part => part.Places)
        select new Beside(one.Row, (int)one.Before);

    [Rule]
    static Facts<BesideFirst> BeforeFirst(Table<Part> parts) =>
        from part in parts.Rows from before in part.Beside select new BesideFirst(part.In, part.Of, before);

    [Rule]
    static Facts<Opens> Open(Table<Within> withins, Table<BesideFirst> firsts) =>
        from one in withins
        join first in firsts on new { one.Outer.In, one.Outer.Of } equals new { first.In, first.Of }
        select new Opens(one.Part, (one.Outer.Beside ?? 0) - first.Before + (one.Outer.Of is null ? 0 : 1));

    [Rule]
    static Facts<LeafNumber> NumberLeaves(Table<Part> parts) =>
        from one in (from part in parts.Rows where !IsStruct(part) orderby part.In, part.Opens, part select part).Number()
        select new LeafNumber(one.Row, one.Position);

    [Rule]
    static Facts<StoredBefore> CountStored(Table<Part> parts) =>
        from one in (from part in parts.Rows where !IsStruct(part) orderby part.In, part.Opens, part select part).RunningTotal(part => TypeOf(part).Form == TypeForm.Range ? 2 : 1)
        select new StoredBefore(one.Row, (int)one.Before);

    [Rule] static Facts<FirstLeaf> First(Table<Within> withins) => from one in withins from number in one.Part.LeafNumber select new FirstLeaf(one.Outer, number);

    [Rule] static Facts<LastLeaf> Last(Table<Within> withins) => from one in withins from number in one.Part.LeafNumber select new LastLeaf(one.Outer, number);

    [Rule]
    static Facts<IsLongValue> LongValues(Table<Part> parts) =>
        from part in parts.Rows where part.Of is null && IsValue(part) && part.FirstLeaf != part.LastLeaf select new IsLongValue(part.In);

    [Rule] static Facts<FirstLeafOf> FirstIn(Table<Part> parts) => from part in parts.Rows from number in part.LeafNumber select new FirstLeafOf(part.In, number);

    [Rule] static Facts<LastLeafOf> LastIn(Table<Part> parts) => from part in parts.Rows from number in part.LeafNumber select new LastLeafOf(part.In, number);

    [Rule] static Facts<FirstStored> FirstStoredIn(Table<Part> parts) => from part in parts.Rows from number in part.StoredBefore select new FirstStored(part.In, number);

    [Rule] static Facts<RowSize> Size(Table<Part> parts) => from part in parts.Rows where !IsStruct(part) select new RowSize(part.In, SizeOf(TypeOf(part)));

    [Rule] static Facts<FirstMoved> Moved(Table<Part> parts) => from part in parts.Rows where IsMoved(part) select new FirstMoved(part.In, part.Place);

    static int SizeOf(Ref<Typed> type) => type.Form switch
    {
        TypeForm.Range => 8,
        TypeForm.Primitive or TypeForm.Named => type.Primitive switch
        {
            Primitive.Bool or Primitive.I8 or Primitive.U8 => 1,
            Primitive.I16 or Primitive.U16 => 2,
            Primitive.I64 or Primitive.U64 or Primitive.F64 => 8,
            _ => 4,
        },
        _ => 4,
    };

    // What is written.

    static bool IsWritten(Ref<Source> table, Line line) => line switch
    {
        Line.Order or Line.Keys or Line.Combine or Line.Merge or Line.Access => IsFact(table),
        Line.NestingOf => IsFact(table) && table.Table.Nesting > 0,
        Line.Fact => IsFact(table) && table.Table.Keys == 1 && table.Table.Columns.At(0) is { } key && key.Type.Form == TypeForm.Ref,
        Line.Container or Line.EndOfContainer or Line.Property => false,
        _ => true,
    };

    /// <summary>Which steps a line has once.</summary>
    static bool HasStep(Line line, Step step) => line switch
    {
        Line.Keys => step is Step.Begin or Step.Middle or Step.Zero or Step.End,
        Line.NestingOf => step is Step.Begin or Step.Zero or Step.End,
        Line.Import or Line.Columns or Line.Save or Line.Load or Line.Order or Line.Merge => step is Step.Begin or Step.End,
        _ => step == Step.Begin,
    };

    /// <summary>Whether a line says something for a part in this step.</summary>
    static bool HasPart(Ref<Part> part, Line line, Step step) => line switch
    {
        Line.Property => step == Step.Each && part.Of is null,
        Line.Import => step == Step.Each && IsMoved(part),
        Line.Columns => step == Step.Each && !IsStruct(part),
        Line.Save => step is Step.Each or Step.Rest && !IsStruct(part),
        Line.Load => step == Step.Each || (step == Step.Close && IsStruct(part)),
        Line.Order => step is Step.Each or Step.Then or Step.Rest && !IsStruct(part) && IsFact(part.In),
        Line.Merge => step is Step.Each or Step.Then or Step.Rest && !IsStruct(part) && ComparesValues(part.In) && IsValue(part),
        Line.Keys => step is Step.Each or Step.Open or Step.Close && IsFact(part.In) && part.Of is null && part.Place < part.In.Table.Keys,
        Line.NestingOf => step is Step.Open or Step.Close && IsFact(part.In) && part.In.Table.Nesting > 0 && IsNested(part),
        _ => false,
    };

    /// <summary>The names of what a part is in come between two steps.</summary>
    static bool HasPath(Ref<Part> part, Line line, Step step) => step switch
    {
        Step.Path => line is Line.Save or Line.Order or Line.Merge && HasPart(part, line, Step.Rest),
        Step.PathAgain => line is Line.Order or Line.Merge && HasPart(part, line, Step.Rest),
        _ => false,
    };

    static Step PhaseOf(Line line, Step step) => line is Line.Keys or Line.NestingOf ? step : Step.Each;

    [Rule]
    static Facts<Written> Once(Table<Source> tables) =>
        from table in tables.Rows
        from form in table.Steps.Rows
        where IsWritten(table, form.Line) && HasStep(form.Line, form.Step)
        select new Written(table, form.Line, form.Step, 0, form.Step, 0, null, null);

    // The innermost is closed first.
    [Rule]
    static Facts<Written> Containers(Table<Source> tables) =>
        from table in tables.Rows
        from container in table.In.Rows
        from form in table.Steps.Rows
        where form.Line is Line.Container or Line.EndOfContainer && form.Step == Step.Each
        let place = table.In.IndexOf(container) ?? 0
        select new Written(table, form.Line, Step.Each, form.Line == Line.Container ? place : -place, Step.Each, 0, null, null);

    [Rule]
    static Facts<Written> OfParts(Table<Part> parts) =>
        from part in parts.Rows
        from form in part.In.Steps.Rows
        where HasPart(part, form.Line, form.Step)
        let isEnd = form.Line == Line.Load && form.Step == Step.Close
        select new Written(part.In, form.Line, PhaseOf(form.Line, form.Step), part.Opens + (isEnd ? part.Places - 1 : 0), form.Step, 0, part, null);

    [Rule]
    static Facts<Written> OfPaths(Table<Within> withins) =>
        from one in withins
        from form in one.Part.In.Steps.Rows
        where HasPath(one.Part, form.Line, form.Step)
        select new Written(one.Part.In, form.Line, Step.Each, one.Part.Opens, form.Step, one.Outer.Nesting, one.Part, one.Outer.Field);

    [Rule]
    static Facts<CodeSize> Sizes(Table<Written> pieces) => from piece in pieces.Rows select new CodeSize(piece.Table, Code(piece).Size);

    [Rule]
    static Bytes Text(Table<Written> pieces) => (from piece in pieces.Rows orderby piece select piece).WriteBytes(piece => Code(piece));

    static Write Code(Ref<Written> piece) =>
        piece.About is { } part
            ? piece.Name is { } name ? Write.Text(".") + Write.Bytes(name.Name.Text) : CodeOf(part, piece.Line, piece.Step)
            : CodeOf(piece.Table, piece.Line, piece.Step, piece.Place);

    /// <summary>How deep everything is that is in the table's namespace.</summary>
    static int Outside(Ref<Source> table) => table.Namespace.Count > 0 ? 1 : 0;

    /// <summary>How deep everything is that is in the table.</summary>
    static int Inside(Ref<Source> table) => Outside(table) + table.In.Count + 1;

    static Write CodeOf(Ref<Source> table, Line line, Step step, int place) => line switch
    {
        Line.Begin => Write.Text("// <auto-generated/>\n#nullable enable\n#pragma warning disable CS1591\n")
            + (table.Namespace.Count > 0 ? Write.Text("namespace ") + Write.Bytes(table.Namespace) + Write.Text("\n{\n") : Write.Nothing),
        Line.Container => Texts.Indent(Outside(table) + place) + Write.Text("partial ") + ContainerName(table, place) + Texts.Begin(Outside(table) + place),
        Line.Record => Record(table),
        Line.Import => step == Step.Begin
            ? Texts.Indent(Inside(table) + 1) + (table.FirstMoved is null ? Write.Text("Import = static (row, _) => row") : Write.Text("Import = static (row, importer) => row with { "))
            : table.FirstMoved is null ? Write.Text(",\n") : Write.Text(" },\n"),
        Line.Columns => step == Step.Begin ? Texts.Indent(Inside(table) + 1) + Write.Text("Columns = \"") : Write.Text("\",\n"),
        Line.Save => step == Step.Begin ? Texts.Indent(Inside(table) + 1) + Write.Text("Save = static (row, at, to) => { ") : Write.Text("},\n"),
        Line.Load => step == Step.Begin
            ? Texts.Indent(Inside(table) + 1) + Write.Text("Load = static (from, at) => new ") + Write.Bytes(table.Type) + Write.Text("(") : Write.Text("),\n"),
        Line.Order => step == Step.Begin
            ? Texts.Indent(Inside(table) + 1) + Write.Text("Order = static (a, b) => ") + (HasSeveralLeaves(table) ? Write.Text("(") : Write.Nothing)
            : HasSeveralLeaves(table) ? Write.Text("),\n") : Write.Text(",\n"),
        Line.Keys => step switch
        {
            Step.Begin => Texts.Indent(Inside(table) + 1) + Write.Text("Keys = new global::Canopy.Scalar.KeyComparer<") + Write.Bytes(table.Type) + Write.Text(">(static (a, b) => ")
                + (table.Table.Keys == 0 ? Write.Text("true") : Write.Nothing),
            Step.Middle => Write.Text(", static row => "),
            Step.Zero => Write.Text("0"),
            _ => Write.Text("),\n"),
        },
        Line.Combine => Texts.Indent(Inside(table) + 1) + Write.Text("Combine = global::Canopy.Combine.") + Texts.NameOf(table.Table.Combine) + Write.Text(",\n")
            + Texts.Indent(Inside(table) + 1) + Write.Text("Limit = ") + Texts.Decimal(table.Table.Limit) + Write.Text(",\n"),
        Line.NestingOf => step switch
        {
            Step.Begin => Texts.Indent(Inside(table) + 1) + Write.Text("Nesting = ") + Texts.Decimal(table.Table.Nesting) + Write.Text(",\n")
                + Texts.Indent(Inside(table) + 1) + Write.Text("NestingOf = static row => "),
            Step.Zero => Write.Text("0"),
            _ => Write.Text(",\n"),
        },
        Line.Merge => step == Step.Begin ? Texts.Indent(Inside(table) + 1) + Write.Text("Merge = static (held, next) => ") + Merged(table) : EndOfMerge(table),
        Line.EndOfInfo => Texts.Indent(Inside(table)) + Write.Text("};\n") + Texts.End(Inside(table) - 1),
        Line.EndOfContainer => Texts.End(Outside(table) - place),
        Line.Properties => Write.Text("\n") + Texts.Indent(Outside(table)) + Write.Text("/// <summary>The columns of a referenced ") + Write.Bytes(table.Name) + Write.Text(".</summary>\n")
            + Texts.Indent(Outside(table)) + Access(table) + Write.Bytes(table.Local) + Write.Text("_Columns") + Texts.Begin(Outside(table))
            + Texts.Indent(Outside(table) + 1) + Write.Text("extension(global::Canopy.Ref<") + Write.Bytes(table.Type) + Write.Text("> row)") + Texts.Begin(Outside(table) + 1),
        Line.EndOfProperties =>
            (IsFact(table) && table.Table.Nesting > 0
                ? Write.Text("\n") + Texts.Indent(Outside(table) + 2) + Write.Text("/// <summary>How deep the row is nested. One that refers to no such row has nesting 0.</summary>\n")
                    + Texts.Indent(Outside(table) + 2) + Write.Text("public int Nesting => global::Canopy.Scalar.Access.Nesting(row);\n")
                : Write.Nothing)
            + Texts.End(Outside(table) + 1) + Texts.End(Outside(table)),
        Line.Fact => FactOfRow(table),
        Line.EndOfNamespace => table.Namespace.Count > 0 ? Write.Text("}\n") : Write.Nothing,
        _ => Write.Text("namespace Canopy.Generated\n{\n    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n    public static class ")
            + Write.Bytes(table.Identifier) + Write.Text("\n    {\n        public static void Declare(global::Canopy.Scalar.ScalarRun run) => run.Declare<")
            + Write.Bytes(table.Type) + Write.Text(">();\n        public static object Rows(global::Canopy.Scalar.ScalarRun run) => run.Rows<")
            + Write.Bytes(table.Type) + Write.Text(">();\n        public static void Finish(global::Canopy.Scalar.ScalarRun run) => run.Finish<")
            + Write.Bytes(table.Type) + Write.Text(">();\n    }\n}\n"),
    };

    static Write ContainerName(Ref<Source> table, int place) =>
        table.In.At(place) is { } container ? Write.Bytes(container.Keyword) + Write.Text(" ") + Write.Bytes(container.Name) : Write.Nothing;

    static Write Record(Ref<Source> table) =>
        Texts.Indent(Inside(table) - 1) + Write.Text("partial record struct ") + Write.Bytes(table.Name) + Write.Text(" : global::Canopy.Scalar.ITable<") + Write.Bytes(table.Type)
        + Write.Text(">") + Texts.Begin(Inside(table) - 1)
        + Texts.Indent(Inside(table)) + Write.Text("static global::Canopy.Scalar.TableInfo<") + Write.Bytes(table.Type) + Write.Text("> global::Canopy.Scalar.ITable<") + Write.Bytes(table.Type)
        + Write.Text(">.Info { get; } = new()") + Texts.Begin(Inside(table))
        + Texts.Indent(Inside(table) + 1) + Write.Text("Name = \"") + Write.Bytes(table.Name) + Write.Text("\",\n")
        + Texts.Indent(Inside(table) + 1) + Write.Text("RowSize = ") + Texts.Decimal(table.RowSize) + Write.Text(",\n");

    static Write Access(Ref<Source> table) => table.IsPublic ? Write.Text("public static class ") : Write.Text("internal static class ");

    static bool HasSeveralLeaves(Ref<Source> table) => table.LastLeafOf != table.FirstLeafOf;

    static Ref<Field>? ValueOf(Ref<Source> table) => HasValue(table) ? table.Table.Columns.At(table.Table.Keys) : null;

    /// <summary>The name of a fact's value.</summary>
    static Write Value(Ref<Source> table) => ValueOf(table) is { } value ? Write.Bytes(value.Name.Text) : Write.Nothing;

    /// <summary>The values of two facts with one key as one. Where they are compared, that comes after this.</summary>
    static Write Merged(Ref<Source> table) => table.Table.Combine switch
    {
        Combining.Any when HasValue(table) =>
            Write.Text("held with { ") + Value(table) + Write.Text(" = held.") + Value(table) + Write.Text(" | next.") + Value(table) + Write.Text(" }"),
        Combining.All => Write.Text("held with { ") + Value(table) + Write.Text(" = held.") + Value(table) + Write.Text(" & next.") + Value(table) + Write.Text(" }"),
        Combining.Sum => Write.Text("held with { ") + Value(table) + Write.Text(" = unchecked((") + (ValueOf(table) is { } value ? Texts.Keyword(value.Type.Primitive) : Write.Nothing)
            + Write.Text(")(held.") + Value(table) + Write.Text(" + next.") + Value(table) + Write.Text(")) }"),
        Combining.Min or Combining.Max => table.IsLongValue ? Write.Text("(") : Write.Nothing,
        _ => Write.Text("held"),
    };

    static Write EndOfMerge(Ref<Source> table) =>
        !ComparesValues(table) ? Write.Text(",\n")
        : (table.IsLongValue ? Write.Text(")") : Write.Nothing) + (table.Table.Combine == Combining.Min ? Write.Text(" < 0 ? next : held,\n") : Write.Text(" > 0 ? next : held,\n"));

    /// <summary>The property of a referenced row that gives its fact.</summary>
    static Write FactOfRow(Ref<Source> table) =>
        Write.Text("\n") + Texts.Indent(Outside(table)) + Write.Text("/// <summary>The fact ") + Write.Bytes(table.Name) + Write.Text(" of a referenced row.</summary>\n")
        + Texts.Indent(Outside(table)) + Access(table) + Write.Bytes(table.Local) + Write.Text("_Fact") + Texts.Begin(Outside(table))
        + Texts.Indent(Outside(table) + 1) + Write.Text("extension(global::Canopy.Ref<") + RowOf(table, 0) + Write.Text("> row)") + Texts.Begin(Outside(table) + 1)
        + Texts.Indent(Outside(table) + 2) + Write.Text("/// <summary>") + MeaningOfFact(table) + Write.Text(" <inheritdoc cref=\"") + Write.Bytes(table.Type) + Write.Text("\" path=\"/summary/node()\"/></summary>\n")
        + Texts.Indent(Outside(table) + 2) + Write.Text("public ") + TypeOfFact(table) + Write.Text(" ") + Write.Bytes(table.Name) + Write.Text(" => ") + FactIn(table) + Write.Text(";\n")
        + Texts.End(Outside(table) + 1) + Texts.End(Outside(table));

    static Write RowOf(Ref<Source> table, int column) => table.Columns.At(column) is { } known ? Write.Bytes(known.Row) : Write.Nothing;

    static Write TypeOfValue(Ref<Source> table) => table.Columns.At(table.Table.Keys) is { } value ? Write.Bytes(value.Type) : Write.Nothing;

    static Write TypeOfFact(Ref<Source> table) => table.Table.Combine switch
    {
        Combining.Any or Combining.All => Write.Text("bool"),
        Combining.Sum => TypeOfValue(table),
        Combining.Union => Write.Text("global::Canopy.Set<") + TypeOfValue(table) + Write.Text(">"),
        _ => TypeOfValue(table) + Write.Text("?"),
    };

    /// <summary>What the fact of a row says, for whoever reads a rule in an editor.</summary>
    static Write MeaningOfFact(Ref<Source> table) => table.Table.Combine switch
    {
        Combining.Any when !HasValue(table) => Write.Text("Whether a rule gave the row this fact."),
        Combining.Any => Write.Text("Whether any rule said true for the row."),
        Combining.All => Write.Text("Whether no rule said false for the row."),
        Combining.Sum => Write.Text("The total of what rules gave the row, or 0."),
        Combining.Union => Write.Text("All that rules gave the row."),
        Combining.Min => Write.Text("The smallest that a rule gave the row, or null."),
        Combining.Max => Write.Text("The largest that a rule gave the row, or null."),
        _ => Write.Text("What rules gave the row, or null."),
    };

    static Write FactIn(Ref<Source> table) => table.Table.Combine switch
    {
        Combining.Any when !HasValue(table) => Find(table) + Write.Text("_)"),
        Combining.Any => Find(table) + Write.Text("var fact) && fact.") + Value(table),
        Combining.All => Write.Text("!") + Find(table) + Write.Text("var fact) || fact.") + Value(table),
        Combining.Sum => Find(table) + Write.Text("var fact) ? fact.") + Value(table) + Write.Text(" : default"),
        Combining.Union => Write.Text("global::Canopy.Scalar.Access.FindSet(row, new ") + Write.Bytes(table.Type) + Write.Text("(row, default!), static fact => fact.") + Value(table)
            + (table.Table.Limit > 0 && ValueOf(table) is { } member && member.Type.Form == TypeForm.Ref
                ? Write.Text(", static row => global::Canopy.Scalar.Access.AllRows<") + RowOf(table, 0) + Write.Text(", ") + RowOf(table, 1) + Write.Text(">(row))")
                : Write.Text(", null)")),
        _ => Find(table) + Write.Text("var fact) ? fact.") + Value(table) + Write.Text(" : null"),
    };

    static Write Find(Ref<Source> table) =>
        Write.Text("global::Canopy.Scalar.Access.Find(row, new ") + Write.Bytes(table.Type) + (HasValue(table) ? Write.Text("(row, default!), out ") : Write.Text("(row), out "));

    // What is written for a part.

    static Write CodeOf(Ref<Part> part, Line line, Step step) => line switch
    {
        Line.Property => Texts.Indent(Outside(part.In) + 2) + Write.Text("/// <summary>The column ") + Write.Bytes(part.Field.Name.Text) + Write.Text(" of the row. <inheritdoc cref=\"") + Write.Bytes(part.In.Type)
            + Write.Text("\" path=\"/param[@name='") + Write.Bytes(part.Field.Name.Text) + Write.Text("']/node()\"/></summary>\n")
            + Texts.Indent(Outside(part.In) + 2) + Write.Text("public ") + (part.In.Columns.At(part.Place) is { } column ? Write.Bytes(column.Type) : Write.Nothing) + Write.Text(" ")
            + Write.Bytes(part.Field.Name.Text) + Write.Text(" => global::Canopy.Scalar.Access.Load(row).") + Write.Bytes(part.Field.Name.Text) + Write.Text(";\n"),
        Line.Import => (part.In.FirstMoved == part.Place ? Write.Nothing : Write.Text(", ")) + Write.Bytes(part.Field.Name.Text)
            + (TypeOf(part).Form == TypeForm.Optional ? Write.Text(" = importer.MoveOptional(row.") : Write.Text(" = importer.Move(row.")) + Write.Bytes(part.Field.Name.Text) + Write.Text(")"),
        Line.Columns => TypeOf(part).Form == TypeForm.Range ? Write.Text("nn") : IsWide(part) ? Write.Text("w") : IsSmall(part) ? Write.Text("s") : Write.Text("n"),
        Line.Save => Save(part, step),
        Line.Load => step == Step.Close ? Write.Text(")") : (part.Place > 0 ? Write.Text(", ") : Write.Nothing) + Load(part),
        Line.Order => Compare(part, step, false, part.In.FirstLeafOf ?? 0, part.In.LastLeafOf ?? 0),
        Line.Merge => part.ColumnOfPart is { } value ? Compare(part, step, true, value.FirstLeaf ?? 0, value.LastLeaf ?? 0) : Write.Nothing,
        Line.Keys => step switch
        {
            Step.Each => (part.Place > 0 ? Write.Text(" && a.") : Write.Text("a.")) + Write.Bytes(part.Field.Name.Text) + Write.Text(" == b.") + Write.Bytes(part.Field.Name.Text),
            Step.Open => Write.Text("global::System.HashCode.Combine("),
            _ => Write.Text(", row.") + Write.Bytes(part.Field.Name.Text) + Write.Text(")"),
        },
        _ => step == Step.Open ? Write.Text("global::System.Math.Max(")
            : Write.Text(", global::Canopy.Scalar.Access.Inside(row.") + Write.Bytes(part.Field.Name.Text) + Write.Text("))"),
    };

    static bool IsNumber(Ref<Part> part) => TypeOf(part).Form is TypeForm.Primitive or TypeForm.Named;

    static bool IsEnum(Ref<Part> part) => TypeOf(part).Form == TypeForm.Named;

    /// <summary>Whether it is stored in 64 bits. Totals are too.</summary>
    static bool IsWide(Ref<Part> part) =>
        IsNumber(part) && (TypeOf(part).Primitive is Primitive.I64 or Primitive.U64 or Primitive.F64 || (part.In.Table.Combine == Combining.Sum && IsValue(part)));

    static bool IsSmall(Ref<Part> part) => IsNumber(part) && IsNarrow(!IsFact(part.In), TypeOf(part).FitsByte);

    /// <summary>
    /// Whether a value of a column is stored in a byte: where a byte holds every value that its declaration allows, and only the host writes
    /// it, which threads of a graphics card cannot do for parts of a word. These are the columns of input tables.
    /// </summary>
    internal static bool IsNarrow(bool isInput, bool fitsByte) => isInput && fitsByte;

    static Write StoredAt(Ref<Part> part) => Texts.Decimal((part.StoredBefore ?? 0) - (part.In.FirstStored ?? 0));

    static Write Save(Ref<Part> part, Step step)
    {
        if (step == Step.Each)
            return (TypeOf(part).Form == TypeForm.Optional ? Write.Text("to.SetOptional(") : IsSmall(part) ? Write.Text("to.SetSmall(") : Write.Text("to.Set(")) + StoredAt(part) + Write.Text(", at, ")
                + (!IsNumber(part) ? Write.Text("row") : TypeOf(part).Primitive switch
                {
                    Primitive.Bool => Write.Text("row"),
                    Primitive.F32 => Write.Text("global::System.BitConverter.SingleToInt32Bits(row"),
                    Primitive.F64 => Write.Text("global::System.BitConverter.DoubleToInt64Bits(row"),
                    _ => IsWide(part) ? Write.Text("unchecked((long)row") : Write.Text("unchecked((int)row"),
                });
        return !IsNumber(part) ? Write.Text("); ") : TypeOf(part).Primitive == Primitive.Bool ? Write.Text(" ? 1 : 0); ") : Write.Text(")); ");
    }

    static Write Load(Ref<Part> part) => TypeOf(part).Form switch
    {
        TypeForm.Ref => Write.Text("from.Ref<") + TableOf(TypeOf(part)) + Write.Text(">(") + StoredAt(part) + Write.Text(", at)"),
        TypeForm.Optional => Write.Text("from.OptionalRef<") + (TypeOf(part).Of is { } row ? TableOf(row) : Write.Nothing) + Write.Text(">(") + StoredAt(part) + Write.Text(", at)"),
        TypeForm.Range => Write.Text("from.Range<") + TableOf(TypeOf(part)) + Write.Text(">(") + StoredAt(part) + Write.Text(", at)"),
        _ => IsStruct(part) ? Write.Text("new global::") + NameOf(TypeOf(part)) + Write.Text("(") : TypeOf(part).Primitive switch
        {
            Primitive.Bool => Loaded(part) + Write.Text(" != 0"),
            Primitive.F32 => Write.Text("global::System.BitConverter.Int32BitsToSingle(") + Loaded(part) + Write.Text(")"),
            Primitive.F64 => Write.Text("global::System.BitConverter.Int64BitsToDouble(") + Loaded(part) + Write.Text(")"),
            _ => (IsEnum(part) ? Write.Text("(global::") + NameOf(TypeOf(part)) + Write.Text(")") : Write.Nothing) + Write.Text("unchecked((") + Texts.Keyword(TypeOf(part).Primitive) + Write.Text(")")
                + Loaded(part) + Write.Text(")"),
        },
    };

    static Write Loaded(Ref<Part> part) =>
        (IsWide(part) ? Write.Text("from.Wide(") : IsSmall(part) ? Write.Text("from.Small(") : Write.Text("from.Narrow(")) + StoredAt(part) + Write.Text(", at)");

    static Write NameOf(Ref<Typed> type) => type.Name is { } name ? Write.Bytes(name.Text) : Write.Nothing;

    static Write TableOf(Ref<Typed> type) =>
        type.Declared is { } table ? Texts.RowsOf(table) : Write.Nothing;

    /// <summary>Compares a part of two rows. The first difference decides, so each comparison but the last asks whether there is one.</summary>
    static Write Compare(Ref<Part> part, Step step, bool isMerge, int first, int last)
    {
        var number = (part.LeafNumber ?? 0) - first;
        if (step == Step.Each) return BeforeCompared(part) + (isMerge ? Write.Text("next") : Write.Text("a"));
        if (step == Step.Then)
            return (TypeOf(part).Form == TypeForm.Optional ? Write.Text(", ") : IsBits(part) ? Write.Text(").CompareTo(") + BeforeCompared(part) : IsEnum(part) ? Write.Text(").CompareTo(") + BeforeEnum(part) : Write.Text(".CompareTo("))
                + (isMerge ? Write.Text("held") : Write.Text("b"));
        return (IsBits(part) ? Write.Text("))") : Write.Text(")"))
            + (part.LeafNumber == last ? Write.Nothing
                : Write.Text(" is var c") + Texts.Decimal(number) + Write.Text(" and not 0 ? c") + Texts.Decimal(number) + Write.Text(" : "));
    }

    /// <summary>Whether it is compared by its bits.</summary>
    static bool IsBits(Ref<Part> part) => TypeOf(part).Form == TypeForm.Primitive && TypeOf(part).Primitive is Primitive.F32 or Primitive.F64;

    static Write BeforeEnum(Ref<Part> part) => Write.Text("(") + Texts.Keyword(TypeOf(part).Primitive) + Write.Text(")");

    static Write BeforeCompared(Ref<Part> part) =>
        TypeOf(part).Form == TypeForm.Optional ? Write.Text("global::Canopy.Scalar.Access.Compare(")
        : IsEnum(part) ? Write.Text("(") + BeforeEnum(part)
        : !IsBits(part) ? Write.Nothing
        : TypeOf(part).Primitive == Primitive.F32 ? Write.Text("global::System.BitConverter.SingleToInt32Bits(") : Write.Text("global::System.BitConverter.DoubleToInt64Bits(");
}

[Repeat(BoundedBy = "how deep structs are in each other")]
static class Parting
{
    [Rule]
    static Facts<Part> OfTables(Table<Source> tables) =>
        from table in tables.Rows
        from column in table.Table.Columns.Rows
        select new Part(table, table.Table.Columns.IndexOf(column) ?? 0, column, null);

    [Rule]
    static Facts<Part> OfStructs(Table<Part> parts) =>
        from part in parts.Rows
        from field in part.Field.Type.Fields.Rows
        select new Part(part.In, part.Field.Type.Fields.IndexOf(field) ?? 0, field, part);
}

[Repeat(BoundedBy = "how deep structs are in each other")]
static class Surrounding
{
    [Rule] static Facts<Within> Itself(Table<Part> parts) => from part in parts.Rows select new Within(part, part);

    [Rule] static Facts<Within> Further(Table<Within> withins) => from one in withins from outer in one.Outer.Of select new Within(one.Part, outer);
}

/// <summary>Writes the code of all tables that a project declares.</summary>
[Pipeline(
    Inputs = [typeof(Source), typeof(Container), typeof(SourceColumn), typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(LineStep), typeof(byte)],
    Stages = [typeof(TableCode)],
    Outputs = [typeof(CodeSize)])]
public static partial class TableWriting;
