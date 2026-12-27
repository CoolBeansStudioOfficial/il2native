using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Bodies that have loops and variables are written line by line. A line computes something from what others give, or something happens in it.
// It is named by its number, and has the next one if that is what its mark is asked for. Lines that compute are done where they are needed,
// and those in which something happens in their order. So a variable that changes is looked at by a line of its own.

/// <summary>A line of a body.</summary>
/// <param name="Word">What it computes, or -1 if something happens in it.</param>
/// <param name="Do">What happens.</param>
/// <param name="A">What it does that with: the numbers of other lines, or one of those in <see cref="Say"/>.</param>
/// <param name="Part">Which expression of the plan it is about, as the roles of parts are, or -1.</param>
public readonly record struct SaidLine(int Word, Happening Do, int Number, Label At, int A, int B, int C, int Part);

/// <summary>The lines there are.</summary>
static class Say
{
    /// <summary>The row that the kernel is at, and the line itself.</summary>
    public const int Here = -1, Itself = -2;

    /// <summary>From here on lines are numbers: this one is 0, and those before it are the numbers below it, down to this many.</summary>
    const int Numbers = 1 << 20, Negative = 1 << 10;

    public const int None = Numbers - 1, Zero = Numbers, One = Numbers + 1;

    /// <summary>What a kernel that goes along rows is given.</summary>
    public const int Given = 1 << 18;

    /// <summary>What marks have before the number of their line, so that they are none of those that steps have.</summary>
    const int Lines = 1 << 12;

    public static int Number(int value) => Numbers + value;

    public static Mark MarkOf(int of, int line, int own) =>
        line == Here ? Marks.Kernel() : line == Itself ? new Mark(of, Lines + own) : line >= Numbers - Negative ? new Mark(Marks.Literal, line - Numbers) : new Mark(of, Lines + line);

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    static SaidLine Is(Reckoned word, int number, Label at, int a, int b, int c, int part) => new((int)word, Happening.Require, number, at, a, b, c, part);

    static SaidLine Do(Happening what, int number, Label at, int a, int b, int c) => new(-1, what, number, at, a, b, c, -1);

    /// <summary>There is no such line.</summary>
    public static SaidLine Nothing() => new(-2, Happening.Require, 0, Nowhere(), Here, Here, Here, -1);

    public static bool IsThere(SaidLine line) => line.Word > -2;

    // What is computed.

    public static SaidLine Op(BinaryKind kind, int a, int b) => Is(Reckoned.Operation, (int)kind, Nowhere(), a, b, Here, -1);

    public static SaidLine And(int a, int b) => Op(BinaryKind.And, a, b);

    public static SaidLine Add(int a, int b) => Op(BinaryKind.Add, a, b);

    public static SaidLine Less(int a, int b) => Op(BinaryKind.Less, a, b);

    public static SaidLine Subtract(int a, int b) => Op(BinaryKind.Subtract, a, b);

    public static SaidLine AreSame(int a, int b) => Op(BinaryKind.Equal, a, b);

    public static SaidLine Differ(int a, int b) => Op(BinaryKind.NotEqual, a, b);

    public static SaidLine Not(int a) => Is(Reckoned.Not, 0, Nowhere(), a, Here, Here, -1);

    public static SaidLine If(int condition, int then, int otherwise) => Is(Reckoned.Choice, 0, Nowhere(), condition, then, otherwise, -1);

    /// <summary>Whether a reference refers to a row.</summary>
    public static SaidLine IsRow(int a) => Is(Reckoned.IsRow, 0, Nowhere(), a, Here, Here, -1);

    public static SaidLine IsSampled(int a) => Is(Reckoned.IsSampled, 0, Nowhere(), a, Here, Here, -1);

    public static SaidLine Rows(Label count) => Is(Reckoned.Rows, 0, count, Here, Here, Here, -1);

    /// <summary>What a column that the kernel does not change has at a row, and the same if there may be no such row.</summary>
    public static SaidLine Get(Label column, int row) => Is(Reckoned.Column, 0, column, row, Here, Here, -1);

    public static SaidLine GetOrNothing(Label column, int row) => Is(Reckoned.ColumnOrNothing, 0, column, row, Here, Here, -1);

    public static SaidLine GetFlag(Label column, int row) => Is(Reckoned.Flag, 0, column, row, Here, Here, -1);

    /// <summary>The place of an entry, where each row has so many.</summary>
    public static SaidLine Entry(int row, int scale, int entry) => Is(Reckoned.Entry, scale, Nowhere(), row, entry, Here, -1);

    /// <summary>The value of an expression of the plan. For those that depend on a row, on states or on children, these have the values of other lines.</summary>
    public static SaidLine Value(int part) => Is(Reckoned.Under, 0, Nowhere(), Here, Here, Here, part);

    public static SaidLine ValueUnder(int part, int first, int second) => Is(Reckoned.Under, 1, Nowhere(), first, second, Here, part);

    /// <summary>The number of a state, and the state that has a number.</summary>
    public static SaidLine NumberOf(int state) => Is(Reckoned.NumberOfState, 0, Nowhere(), state, Here, Here, -1);

    public static SaidLine StateOf(int number, int start) => Is(Reckoned.State, 0, Nowhere(), number, Here, Here, start);

    // What happens.

    public static SaidLine Require(int condition) => Do(Happening.Require, 0, Nowhere(), condition, Here, Here);

    public static SaidLine Give(int value) => Do(Happening.Give, 0, Nowhere(), value, Here, Here);

    /// <summary>Gives all leaves of a value.</summary>
    public static SaidLine GiveAll(int value) => Do(Happening.GiveAll, 0, Nowhere(), value, Here, Here);

    /// <summary>Stores a number, or all parts of a value, in a column and those after it.</summary>
    public static SaidLine Put(Label column, int value, int row) => Do(Happening.Put, 0, column, value, row, Here);

    public static SaidLine PutAll(Label first, int value, int row) => Do(Happening.PutAll, 0, first, value, row, Here);

    /// <summary>Looks at a column that the kernel changes, at a row that is there, at one that may not be, or for whether something is so.</summary>
    public static SaidLine See(Label column, int row) => Do(Happening.See, 0, column, row, Here, Itself);

    public static SaidLine SeeOrNothing(Label column, int row) => Do(Happening.See, 1, column, row, Here, Itself);

    public static SaidLine SeeFlag(Label column, int row) => Do(Happening.See, 2, column, row, Here, Itself);

    /// <summary>Looks until there is something, or for long enough.</summary>
    public static SaidLine Await(Label column, int row) => Do(Happening.Await, 0, column, row, Here, Itself);

    /// <summary>Takes one from what a row has, and gives what it had.</summary>
    public static SaidLine TakeOne(Label column, int row) => Do(Happening.TakeOne, 0, column, row, Here, Itself);

    /// <summary>Adds bits to those that a row has in a column that others change too.</summary>
    public static SaidLine Unite(Label column, int row, int bits) => Do(Happening.Unite, 0, column, row, bits, Here);

    /// <summary>Adds to what a row has, and gives what it had. If it is ordered, what each thread that did so wrote before is seen by those that do it after.</summary>
    public static SaidLine Gain(Label column, int row, int amount, bool isOrdered) => Do(Happening.Gain, isOrdered ? 1 : 0, column, row, amount, Itself);

    /// <summary>A variable that changes, what it is from now on, and what it is now.</summary>
    public static SaidLine Vary(int value) => Do(Happening.Vary, 0, Nowhere(), value, Here, Itself);

    public static SaidLine Set(int variable, int value) => Do(Happening.Set, 0, Nowhere(), variable, value, Here);

    public static SaidLine Look(int variable) => Do(Happening.Look, 0, Nowhere(), variable, Here, Itself);

    /// <summary>Room for so many numbers, one of them, and what it is from now on.</summary>
    public static SaidLine Room(int count) => Do(Happening.Room, count, Nowhere(), Here, Here, Itself);

    public static SaidLine From(int room, int place) => Do(Happening.From, 0, Nowhere(), room, place, Itself);

    public static SaidLine Into(int room, int place, int value) => Do(Happening.Into, 0, Nowhere(), room, place, value);

    /// <summary>Begins what is done again and again, for as long as what <see cref="While"/> says holds.</summary>
    public static SaidLine Loop() => Do(Happening.Loop, 0, Nowhere(), Here, Here, Here);

    public static SaidLine While(int condition) => Do(Happening.While, 0, Nowhere(), condition, Here, Here);

    /// <summary>Begins what is only done if something holds.</summary>
    public static SaidLine When(int condition) => Do(Happening.When, 0, Nowhere(), condition, Here, Here);

    /// <summary>Ends the innermost of both.</summary>
    public static SaidLine End() => Do(Happening.End, 0, Nowhere(), Here, Here, Here);

    /// <summary>Is done with the row.</summary>
    public static SaidLine Stop() => Do(Happening.Stop, 0, Nowhere(), Here, Here, Here);
}
