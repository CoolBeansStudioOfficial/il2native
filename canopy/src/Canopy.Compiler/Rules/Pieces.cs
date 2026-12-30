namespace Canopy.Compiler.Rules;

// The places for the pieces that a row writes. Pieces that exclude each other share places, so there are as many as the longest row needs.
//
// An output's pieces are a list, and so are a description's. A call of a description is one piece that names its list, so there is one row
// for each piece that a program says, however often it is written. How many places a list needs depends on nothing that a call gives it.

/// <summary>A list of pieces: those of an output, or those of a description.</summary>
/// <param name="Output">The output, or null for a description.</param>
[Table] public readonly partial record struct PieceList(Ref<Node>? Output);

/// <summary>A piece of a list.</summary>
/// <param name="Number">Which of the list's pieces it is.</param>
/// <param name="Choice">The piece that it is a part of, which writes one of two lists of pieces, or -1.</param>
/// <param name="Branch">Which of the two lists.</param>
/// <param name="Place">Its place in the list.</param>
/// <param name="IsChoice">Whether it is such a choice itself.</param>
/// <param name="Calls">The list of the description that it calls, if it is a call.</param>
/// <param name="Input">The bytes that it is copied from, if it is.</param>
/// <param name="Bytes">How many it writes at most, or more than <see cref="PieceFilling.MostBytes"/> if it is none that can be joined with others.</param>
/// <param name="IsBeside">Whether the row before this one is the piece before it. The pieces of a choice are between it and the next one.</param>
[Table]
public readonly partial record struct PieceRow(
    Ref<PieceList> In, int Number, int Choice, int Branch, int Place, bool IsChoice, Ref<PieceList>? Calls, Ref<Declared>? Input, int Bytes, bool IsBeside);

/// <summary>An output that writes bytes.</summary>
[Table] public readonly partial record struct WritesBytes(Ref<Node> Output);

/// <summary>
/// That a piece goes to the place of the one before it. Each place takes four words of memory however little is written there, so short pieces next to each other are joined.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct SharesPlace(Ref<PieceRow> Of);

/// <summary>That a piece is not alone at its place, whether others come before or after it. What it writes is known without looking anywhere then, even if it is a text.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsWithOthers(Ref<PieceRow> Of);

/// <summary>How many bytes the place has that the last piece went to, or that nothing more fits.</summary>
public enum PlaceFill { None, One, Two, Three, Four, Five, Six, Seven, Eight, Nine, Ten, Eleven, Full }

/// <summary>How many places a piece takes: one, the most that a list of its choice needs, or all that the list it calls needs.</summary>
[Fact(Combine.Max)] public readonly partial record struct PieceWidth(Ref<PieceRow> Of, int Width);

/// <summary>Its first place among those of its list.</summary>
[Fact(Combine.Max)] public readonly partial record struct PieceAt(Ref<PieceRow> Of, int At);

/// <summary>How many places a list needs.</summary>
[Fact(Combine.Max)] public readonly partial record struct ListEnd(Ref<PieceList> In, int Width);

/// <summary>Bytes that pieces of a list, or of a list that they call, are copied from.</summary>
[Fact(Combine.Any)] public readonly partial record struct ListReads(Ref<PieceList> In, Ref<Declared> Input);

/// <summary>How many places the pieces of an output take.</summary>
[Fact(Combine.Max)] public readonly partial record struct PiecesEnd(Ref<Node> Output, int Width);

[Fact(Combine.Only)] public readonly partial record struct PiecesRead(Ref<Node> Output, Ref<Declared> Input);

/// <summary>The places for the pieces that a row writes.</summary>
/// <param name="Number">How many: as many as the longest row needs, and at least one.</param>
/// <param name="Input">The bytes that some of them are copied from, if any are.</param>
[Fact(Combine.Any)] public readonly partial record struct PiecesIn(Ref<Node> Output, int Number, Ref<Declared>? Input);

static class PieceFilling
{
    /// <summary>The bytes that the three words of a place hold, but for one: a last word full of ones says that they are among the input's.</summary>
    public const int MostBytes = 11;

    static bool Fits(bool isBeside, PlaceFill was, int bytes) => isBeside && was != PlaceFill.None && was != PlaceFill.Full && (int)was + bytes <= MostBytes;

    static PlaceFill Of(int bytes) => bytes switch
    {
        0 => PlaceFill.None,
        1 => PlaceFill.One,
        2 => PlaceFill.Two,
        3 => PlaceFill.Three,
        4 => PlaceFill.Four,
        5 => PlaceFill.Five,
        6 => PlaceFill.Six,
        7 => PlaceFill.Seven,
        8 => PlaceFill.Eight,
        9 => PlaceFill.Nine,
        10 => PlaceFill.Ten,
        MostBytes => PlaceFill.Eleven,
        _ => PlaceFill.Full,
    };

    static PlaceFill After(bool isBeside, PlaceFill was, int bytes) => Of(Fits(isBeside, was, bytes) ? (int)was + bytes : bytes);

    [Rule]
    static Facts<SharesPlace> Joins(Table<PieceRow> all) =>
        from step in all.SolveSequence(PlaceFill.None, (PieceRow piece, PlaceFill was) => After(piece.IsBeside, was, piece.Bytes))
        where Fits(step.Row.IsBeside, step.Before, step.Row.Bytes)
        select new SharesPlace(step.Row);

    [Rule] static Facts<IsWithOthers> Later(Table<SharesPlace> all) => from one in all select new IsWithOthers(one.Of);

    [Rule]
    static Facts<IsWithOthers> Earlier(Table<SharesPlace> all, Table<PieceRow> pieces) =>
        from one in all
        join before in pieces.Rows on new { one.Of.In, one.Of.Choice, one.Of.Branch, Place = one.Of.Place - 1 } equals new { before.In, before.Choice, before.Branch, before.Place }
        select new IsWithOthers(before);
}

// A call takes what the list that it names needs, which is found with the rest: a caller's places grow as those of what it calls do, and
// all has stopped growing when the repeat has ended. No description calls itself, so it does end.
[Repeat(BoundedBy = "how deep pieces are nested, how deep calls go and how many a list has")]
static class Widening
{
    [Rule] static Facts<PieceWidth> Plain(Table<PieceRow> all) => from one in all.Rows where one.Calls == null select new PieceWidth(one, one.IsChoice ? 0 : 1);

    [Rule] static Facts<ListEnd> Empty(Table<PieceList> lists) => from list in lists.Rows select new ListEnd(list, 0);

    [Rule]
    static Facts<PieceWidth> Calling(Table<ListEnd> all, Table<PieceRow> pieces) =>
        from end in all.Rows
        join one in pieces.Rows on (Ref<PieceList>?)end.In equals one.Calls
        select new PieceWidth(one, end.Width);

    [Rule] static Facts<PieceAt> First(Table<PieceRow> all) => from one in all.Rows where one.Place == 0 select new PieceAt(one, 0);

    [Rule]
    static Facts<PieceAt> Next(Table<PieceAt> all, Table<PieceWidth> widths, Table<PieceRow> pieces) =>
        from before in all.Rows
        join width in widths.Rows on before.Of equals width.Of
        join next in pieces.Rows on new { before.Of.In, before.Of.Choice, before.Of.Branch, Place = before.Of.Place + 1 } equals new { next.In, next.Choice, next.Branch, next.Place }
        select new PieceAt(next, next.SharesPlace ? before.At : Arithmetic.AddSaturating(before.At, width.Width));

    [Rule]
    static Facts<PieceWidth> Holding(Table<PieceAt> all, Table<PieceWidth> widths, Table<PieceRow> pieces) =>
        from part in all.Rows
        join width in widths.Rows on part.Of equals width.Of
        join choice in pieces.Rows on new { part.Of.In, Number = part.Of.Choice } equals new { choice.In, choice.Number }
        select new PieceWidth(choice, Arithmetic.AddSaturating(part.At, width.Width));

    [Rule]
    static Facts<ListEnd> Ending(Table<PieceAt> all, Table<PieceWidth> widths) =>
        from one in all.Rows where one.Of.Choice < 0 join width in widths.Rows on one.Of equals width.Of select new ListEnd(one.Of.In, Arithmetic.AddSaturating(one.At, width.Width));
}

[Repeat(BoundedBy = "how deep calls go")]
static class ReadingLists
{
    [Rule] static Facts<ListReads> Own(Table<PieceRow> all) => from one in all.Rows where !one.IsWithOthers from input in one.Input select new ListReads(one.In, input);

    [Rule]
    static Facts<ListReads> Called(Table<ListReads> all, Table<PieceRow> pieces) =>
        from read in all.Rows
        join one in pieces.Rows on (Ref<PieceList>?)read.In equals one.Calls
        select new ListReads(one.In, read.Input);
}

[Stage(Reads = [typeof(PieceRow), typeof(PieceList), typeof(Node), typeof(Declared)], Rules = [typeof(PieceFilling)])]
public static class Fills;

[Stage(Reads = [typeof(PieceRow), typeof(PieceList), typeof(Node), typeof(Declared), typeof(SharesPlace), typeof(IsWithOthers)], Rules = [typeof(Widening), typeof(ReadingLists)])]
public static class Widths;

[Stage(Reads = [typeof(PieceList), typeof(WritesBytes), typeof(Node), typeof(Declared), typeof(ListEnd), typeof(ListReads)])]
public static class PiecesPlaced
{
    [Rule]
    static Facts<PiecesEnd> Ends(Table<ListEnd> all) => from one in all from output in one.In.Output select new PiecesEnd(output, one.Width);

    [Rule] static Facts<PiecesRead> Reads(Table<ListReads> all) => from one in all.Rows from output in one.In.Output select new PiecesRead(output, one.Input);
}

[Stage(Reads = [typeof(WritesBytes), typeof(Node), typeof(Declared), typeof(PiecesEnd), typeof(PiecesRead)])]
public static class PiecesCounted
{
    [Rule]
    static Facts<PiecesIn> Outputs(Table<WritesBytes> all) => from one in all.Rows select new PiecesIn(one.Output, Math.Max(1, one.Output.PiecesEnd ?? 1), one.Output.PiecesRead);
}
