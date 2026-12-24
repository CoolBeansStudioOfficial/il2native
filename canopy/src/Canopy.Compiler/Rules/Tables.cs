using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// A plan as tables. Canopy's own rules read these, and Flat.cs fills them.

/// <summary>What a part of a plan is: the name of its record in <see cref="Plan"/>.</summary>
public enum NodeKind
{
    // Expressions.
    Const, Local, ColumnOf, FactOf, NestingOf, FieldOf, Make, Unary, Binary, SafeDivide, Convert, Choose, Call, None, Some, HasValue, ValueOf,
    RangeCount, RangeAt, RangeContains, RangeIndex, RangePart, SetContains, SetIsUnknown,

    // Statements.
    Assign, If, Loop, Break, Continue, Return,

    // Relations.
    Unit, Scan, Expand, Members, Present, Filter, Let, Join, Exists, Fewer, Group, Number, RunningTotal,
    SolveSequence, SolveDown, SolveUp, Follow, Collapse, Visit,

    // What relations hold.
    Total, SortKey, Transition,

    // Outputs, and whole rules and functions.
    Emit, WriteBytes, FixedPiece, LebPiece, RangePiece, ChoosePiece, TextPiece, CallPiece, Rule, Function, Description,

    // What solving makes of them. A list is its first item and the rest of it, and what is not there is Absent.
    Absent, Items, Append,

    // What is carried to a row: a state before and after it, and a total. Climbed is what a tree or a graph gives it.
    StateBefore, StateAfter, CarriedTotal, Climbed,

    // The general form of several rules, and what is computed for each row there.
    Solved, Named, CarriedState, Result,

    // What reading makes of an operation that is no value of a plan: a table, several values with names, the rows of a group, and how many bytes
    // something describes.
    Whole, Parts, Grouped, SizeOf,
}

public enum TypeForm { Primitive, Named, Ref, Range, Optional, Set }

/// <summary>A name in the program. They are in the order of their text.</summary>
[Table] public readonly partial record struct Name(Range<byte> Text);

/// <summary>A type, once for each that is different.</summary>
/// <param name="Declared">For a reference or a range: the table.</param>
/// <param name="Of">For an optional or a set: what is in it.</param>
/// <param name="Fields">For a struct: its fields.</param>
/// <param name="Primitive">For an enum: that of its numbers.</param>
/// <param name="Name">For an enum or a struct.</param>
/// <param name="FitsByte">Whether a byte without a sign holds every value that it has.</param>
[Table] public readonly partial record struct Typed(
    TypeForm Form, Primitive Primitive, Ref<Declared>? Declared, Ref<Typed>? Of, Range<Field> Fields, Ref<Name>? Name, bool FitsByte);

[Table] public readonly partial record struct Field(Ref<Name> Name, Ref<Typed> Type);

/// <summary>A table of the program. They are in the order of their names.</summary>
/// <param name="IsBytes">Whether it is the bytes that text is in.</param>
/// <param name="Number">Its place among all.</param>
[Table] public readonly partial record struct Declared(Ref<Name> Name, Range<Field> Columns, bool IsFact, Combining Combine, int Keys, int Limit, int Nesting, bool IsBytes, int Number);

/// <summary>
/// An expression, a relation or anything else that a rule or a row function is made of. Equal ones in the same rule are one row, so a
/// variable is one too.
/// </summary>
/// <param name="First">The first of the parts that it has exactly one of, such as the input of a relation.</param>
/// <param name="Declared">The table it names.</param>
/// <param name="Name">The column, field or function it names.</param>
/// <param name="Operator">What it does, for an operation. For a constant 1 if it is true, 2 if it is false, and 3 if it is a zero.</param>
/// <param name="Number">Its place among all. Its parts have lower ones.</param>
[Table] public readonly partial record struct Node(
    NodeKind Kind, Ref<Owner> Owner, Ref<Typed>? Type, Ref<Node>? First, Ref<Node>? Second, Ref<Node>? Third, Ref<Declared>? Declared, Ref<Name>? Name, int Operator, int Number);

/// <summary>That one node is directly inside another.</summary>
/// <param name="Role">Which of its parts, or which list of them.</param>
/// <param name="Place">The place in that list.</param>
[Table] public readonly partial record struct Inside(Ref<Node> Of, int Role, int Place, Ref<Node> Part);

/// <summary>Rules that belong together: those of one repeat, or all that are in none.</summary>
[Table] public readonly partial record struct Together(bool IsRepeat);

/// <summary>
/// What a tree of nodes is. An order is a <see cref="NodeKind.Number"/> over the rows that something puts in an order, and a solution is the
/// general form of several rules.
/// </summary>
public enum OwnerKind { Rule, Function, Order, Solution }

/// <summary>A rule, a row function, an order or a solution, and the node that is all of it.</summary>
/// <param name="In">The rules it belongs to. A function is there once for each that call it.</param>
[Table] public readonly partial record struct Owner(OwnerKind Kind, Ref<Name>? Name, Ref<Together> In, Range<Node> Nodes, Ref<Node> Root);
