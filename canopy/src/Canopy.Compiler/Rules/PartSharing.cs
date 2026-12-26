using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The kernel for repeats without rounds has a part for every step of every rule. Parts are often the same but for a column or two, because the
// rows that they are for were found in different ways. Those are there once, and are told the columns. Here it is found which these are, what
// the columns are called in the one that is left, and in which steps one of many parts is chosen by its number.

/// <summary>Two parts that could be the same, of which the other one comes later.</summary>
[Fact(Combine.Any)] public readonly partial record struct Resembles(Ref<Filler> One, Ref<Filler> Other);

[Fact(Combine.Any)] public readonly partial record struct AreDifferent(Ref<Resembles> Pair);

/// <summary>The part that stands for one, which may be itself: the first that is the same but for columns.</summary>
[Fact(Combine.Min)] public readonly partial record struct StoodForBy(Ref<Filler> Part, Ref<Filler> By);

/// <summary>What is so of a part that stands for others: that it does, and that they go on in another list than it does.</summary>
[Fact(Combine.Any)] public readonly partial record struct StandsForOthers(Ref<Filler> Part);

[Fact(Combine.Any)] public readonly partial record struct IsToldList(Ref<Filler> Part);

/// <summary>A line whose column is not the same in all parts that one stands for.</summary>
[Fact(Combine.Any)] public readonly partial record struct ToldLine(Ref<Filler> Part, int Line);

/// <summary>Two such lines, and that they have different columns in some part, though they may have the same in another.</summary>
[Fact(Combine.Any)] public readonly partial record struct ToldPair(Ref<ToldLine> Line, Ref<ToldLine> Earlier);

[Fact(Combine.Any)] public readonly partial record struct AreToldApart(Ref<ToldPair> Pair);

/// <summary>The first line that has the same column in every part. Both are told one column.</summary>
[Fact(Combine.Min)] public readonly partial record struct ToldWith(Ref<ToldLine> Line, int First);

/// <summary>A column that a part is told. Those of one kind have names of their own, because a register has a type.</summary>
[Fact(Combine.Any)] public readonly partial record struct ToldColumn(Ref<Filler> Part, int Kind, int Line);

[Fact(Combine.Only)] public readonly partial record struct ToldNumber(Ref<ToldColumn> Column, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstToldNumber(Ref<Filler> Part, int Kind, int Number);

/// <summary>That it is told how many values the column has too.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsToldSize(Ref<ToldColumn> Column);

/// <summary>What the column of a line is called instead.</summary>
[Fact(Combine.Only)] public readonly partial record struct CalledInstead(Ref<Instruction> Line, int Name);

/// <summary>The names that parts of a kernel have for columns that they are told, and a column that is like it.</summary>
[Fact(Combine.Min)] public readonly partial record struct ToldName(Ref<Filler> Kernel, int Name, int Like);

/// <summary>How many of a role a kernel chooses from.</summary>
[Fact(Combine.Sum)] public readonly partial record struct ChoiceCount(Ref<Filler> Kernel, Role Role, int Count);

/// <summary>Some of them, one after another, between which there are half as many choices for each side until there is one.</summary>
[Fact(Combine.Any)] public readonly partial record struct ChoiceOf(Ref<Filler> Kernel, Role Role, int From, int Count, int Depth);

/// <summary>The columns that others change while a kernel runs. A thread must not remember what it has read of them.</summary>
[Fact(Combine.Union)] public readonly partial record struct LiveIn(Ref<Filler> Kernel, int Column);

[Stage(Reads = [typeof(Filler), typeof(StoredColumn), typeof(Divided), typeof(Instruction), typeof(Operand), typeof(Chosen)], Rules = [typeof(Choosing)])]
public static class PartSharing
{
    [Rule] static Facts<LiveIn> Changing(Table<Filler> fillers) => from one in fillers.Rows where one.Role == Role.Live from kernel in one.Whole select new LiveIn(kernel, one.A);

    /// <summary>What is so of a part but for whether it is the first.</summary>
    static int FormOf(Ref<Filler> part) => (int)part.Traits & ~(int)Traits.First;

    [Rule]
    static Facts<Resembles> Pairs(Table<Filler> parts, Table<Filler> others, Table<Chosen> measured) =>
        from one in parts.Rows
        where one.Role == Role.Step
        join chosen in measured.Rows on one.In.Target equals chosen.Target
        where one.Lines.Count >= chosen.SharedPartLines
        join other in others.Rows on new { one.Whole, one.Role, one.Lines.Count, one.D, Form = FormOf(one) } equals new { other.Whole, other.Role, other.Lines.Count, other.D, Form = FormOf(other) }
        where other.Place > one.Place
        select new Resembles(one, other);

    static Primitive StoredAs(Ref<Filler> part, int column) => part.In.Columns.At(column) is { } stored ? stored.Kind : Primitive.I32;

    static bool IsLive(Ref<Filler> part, int column) => part.Whole is { } kernel && kernel.LiveIn.Contains(column);

    static bool IsSameOperand(Ref<Instruction> a, Ref<Instruction> b, int number) =>
        a.Operands.At(number) is not { } one || (b.Operands.At(number) is { } other && one.Text == other.Text && one.Kind == other.Kind);

    static bool AreAlike(Ref<Filler> part, Ref<Instruction> a, Ref<Instruction> b) =>
        a.Do == b.Do && a.Depth == b.Depth && a.Result == b.Result && a.Kind == b.Kind && a.From == b.From && a.B == b.B && a.Operands.Count == b.Operands.Count
        && IsSameOperand(a, b, 0) && IsSameOperand(a, b, 1) && IsSameOperand(a, b, 2) && IsSameOperand(a, b, 3)
        && (a.A == b.A || (a.Do == Act.Load && StoredAs(part, a.A) == StoredAs(part, b.A) && IsLive(part, a.A) == IsLive(part, b.A)));

    [Rule]
    static Facts<AreDifferent> Differences(Table<Resembles> pairs) =>
        from pair in pairs.Rows
        from line in pair.One.Lines.Rows
        from twin in pair.Other.Lines.At(pair.One.Lines.IndexOf(line) ?? 0)
        where !AreAlike(pair.One, line, twin)
        select new AreDifferent(pair);

    [Rule] static Facts<StoodForBy> Itself(Table<Filler> parts) => from part in parts.Rows where part.Role == Role.Step select new StoodForBy(part, part);

    [Rule] static Facts<StoodForBy> ByOther(Table<Resembles> pairs) => from pair in pairs.Rows where !pair.AreDifferent select new StoodForBy(pair.Other, pair.One);

    [Rule] static Facts<StandsForOthers> Several(Table<StoodForBy> all) => from one in all where one.By != one.Part select new StandsForOthers(one.By);

    [Rule] static Facts<IsToldList> Lists(Table<StoodForBy> all) => from one in all where one.By.C != one.Part.C select new IsToldList(one.By);

    // Columns.

    [Rule]
    static Facts<ToldLine> Lines(Table<StoodForBy> all) =>
        from one in all
        where one.By != one.Part
        from line in one.By.Lines.Rows
        let at = one.By.Lines.IndexOf(line) ?? 0
        from twin in one.Part.Lines.At(at)
        where line.A != twin.A
        select new ToldLine(one.By, at);

    internal static int ColumnAt(Ref<Filler> part, int line) => part.Lines.At(line) is { } at ? at.A : -1;

    [Rule]
    static Facts<ToldPair> Two(Table<ToldLine> lines, Table<ToldLine> others) =>
        from line in lines.Rows join other in others.Rows on line.Part equals other.Part where other.Line < line.Line select new ToldPair(line, other);

    [Rule]
    static Facts<AreToldApart> Apart(Table<ToldPair> pairs, Table<StoodForBy> all) =>
        from pair in pairs.Rows
        join one in all on pair.Line.Part equals one.By
        where ColumnAt(one.Part, pair.Line.Line) != ColumnAt(one.Part, pair.Earlier.Line)
        select new AreToldApart(pair);

    [Rule] static Facts<ToldWith> OfItself(Table<ToldLine> lines) => from line in lines.Rows select new ToldWith(line, line.Line);

    [Rule] static Facts<ToldWith> WithEarlier(Table<ToldPair> pairs) => from pair in pairs.Rows where !pair.AreToldApart select new ToldWith(pair.Line, pair.Earlier.Line);

    static int KindOf(Ref<Filler> part, int column) => (IsLive(part, column) ? 1 : 0) + StoredAs(part, column) switch { Primitive.I64 => 2, Primitive.U8 => 4, _ => 0 };

    [Rule]
    static Facts<ToldColumn> Columns(Table<ToldLine> lines) =>
        from line in lines.Rows where line.ToldWith == line.Line select new ToldColumn(line.Part, KindOf(line.Part, ColumnAt(line.Part, line.Line)), line.Line);

    [Rule] static Facts<ToldNumber> Numbers(Table<ToldColumn> columns) => from one in (from column in columns.Rows orderby column select column).Number() select new ToldNumber(one.Row, one.Position);

    [Rule] static Facts<FirstToldNumber> FirstNumbers(Table<ToldColumn> columns) => from column in columns.Rows from number in column.ToldNumber select new FirstToldNumber(column.Part, column.Kind, number);

    /// <summary>The first name for a column that parts are told. No column has such a number.</summary>
    const int FirstTold = 1_000_000;

    [Rule]
    static Facts<ToldAs> Naming(Table<ToldColumn> columns, Table<FirstToldNumber> firsts) =>
        from column in columns.Rows
        join first in firsts on new { column.Part, column.Kind } equals new { first.Part, first.Kind }
        select new ToldAs(column, FirstTold + 1000 * column.Kind + (column.ToldNumber ?? 0) - first.Number);

    [Rule]
    static Facts<CalledInstead> Calling(Table<ToldLine> lines, Table<ToldColumn> columns) =>
        from line in lines.Rows
        from first in line.ToldWith
        join column in columns.Rows on new { line.Part, Line = first } equals new { column.Part, column.Line }
        from name in column.ToldAs
        from code in line.Part.Lines.At(line.Line)
        select new CalledInstead(code, name);

    [Rule]
    static Facts<IsToldSize> Sizes(Table<ToldLine> lines, Table<ToldColumn> columns) =>
        from line in lines.Rows
        from first in line.ToldWith
        from code in line.Part.Lines.At(line.Line)
        where code.B != 0
        join column in columns.Rows on new { line.Part, Line = first } equals new { column.Part, column.Line }
        select new IsToldSize(column);

    [Rule]
    static Facts<ToldName> Alike(Table<ToldColumn> columns) =>
        from column in columns.Rows from name in column.ToldAs from kernel in column.Part.Whole select new ToldName(kernel, name, ColumnAt(column.Part, column.Line));

    // Choices.

    [Rule]
    static Facts<ChoiceCount> Choices(Table<Filler> fillers) => from one in fillers.Rows where one.Role is Role.Step or Role.Table from kernel in one.Whole select new ChoiceCount(kernel, one.Role, 1);
}

/// <summary>What a column that a part is told is called there.</summary>
[Fact(Combine.Only)] public readonly partial record struct ToldAs(Ref<ToldColumn> Column, int Name);

[Repeat(BoundedBy = "how often what there is to choose from can be halved")]
static class Choosing
{
    [Rule] static Facts<ChoiceOf> All(Table<ChoiceCount> counts) => from one in counts select new ChoiceOf(one.Kernel, one.Role, 0, one.Count, 0);

    /// <summary>More than there is to choose from, and more halvings than that takes.</summary>
    const int MostChoices = 1 << 30, MostHalvings = 32;

    [Rule]
    static Facts<ChoiceOf> First(Table<ChoiceOf> choices) =>
        from one in choices where one.Count > 1 && one.Depth < MostHalvings select new ChoiceOf(one.Kernel, one.Role, one.From, one.Count / 2, one.Depth + 1);

    [Rule]
    static Facts<ChoiceOf> Second(Table<ChoiceOf> choices) =>
        from one in choices
        where one.Count > 1 && one.Count <= MostChoices && one.From >= 0 && one.From <= MostChoices && one.Depth < MostHalvings
        select new ChoiceOf(one.Kernel, one.Role, one.From + one.Count / 2, one.Count - one.Count / 2, one.Depth + 1);
}
