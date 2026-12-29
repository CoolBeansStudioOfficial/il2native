using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What kernels and row functions do, as tables. A body has blocks, in which effects happen one after another, and quantities, which are
// computed for them. A quantity says only what it is. Where, when and by which operations it is computed is found by rules.

/// <summary>A number. There is one for each, so that as many of something can be made as are needed.</summary>
[Table] public readonly partial record struct Slot(int Number);

/// <summary>What one kernel or one row function does, or a part of a kernel that is written by itself.</summary>
/// <param name="Number">What calls name it by.</param>
/// <param name="MayBeVectors">Whether it may do several rows at a time, if all that it does has a form for that.</param>
/// <param name="Jumps">Whether it chooses between values by jumping, see <see cref="KernelMaking.Jumps"/>. Rows done several at a time cannot.</param>
/// <param name="All">All numbers there are.</param>
[Fact(Combine.Any)] public readonly partial record struct Body(int Number, Target Target, bool IsFunction, bool MayBeVectors, bool Jumps, Ref<Digits> All);

/// <summary>A part of a body that is run together: all of it, what is inside a loop, or one side of a choice.</summary>
/// <param name="Place">Its number among those of its body.</param>
/// <param name="From">The number of the effect that begins what it is inside of. What is computed for the block and is there before it comes before that.</param>
/// <param name="Loops">In how many loops it is.</param>
/// <param name="Depth">In how many blocks it is.</param>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct Block(Ref<Body> Body, int Place, Ref<Block>? Outer, int From, int Loops, int Depth);

/// <summary>
/// Something that happens, and has to in its order. If there is something that it gives, that is a quantity which has it as its
/// <see cref="Quantity.Pin"/>. What it is given are facts of their own, <see cref="Holds"/>, because these are only known after that.
/// </summary>
/// <param name="Number">Its place among all of its body. What is in a block that an effect opens comes after it, and before what follows the effect.</param>
/// <param name="Head">The number of the effect whose line this one goes on with, or its own.</param>
/// <param name="Do">What is written for it. What <paramref name="X"/>, <paramref name="Y"/> and <paramref name="Z"/> are depends on that.</param>
/// <param name="Opens">The block that follows it.</param>
[Fact(Combine.Any)] public readonly partial record struct Effect(Ref<Block> Block, int Number, int Head, Act Do, Primitive Kind, Primitive From, int X, int Y, int Z, Ref<Block>? Opens);

/// <summary>
/// That a body goes over something. A function that does calls its columns by names, so that they are found once. Others find each where they read it.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct HasTurns(Ref<Body> Body);

/// <summary>What an effect is given. For those that take any number of operands it is one list.</summary>
[Fact(Combine.Only)] public readonly partial record struct Holds(Ref<Effect> Of, int Place, Ref<Quantity> Is);

// The same as C# says it, for as long as it does.

[Table] public readonly partial record struct SaidBody(int Number, Target Target, bool IsFunction, BodyKind As, bool IsPlain);

/// <summary>What kind of kernel a body is for, as far as going over several rows at a time goes: an apply, a stream, a pass along rows, or
/// another.</summary>
public enum BodyKind { Other, Apply, Stream, ChangingStream, Along }

[Table] public readonly partial record struct SaidBlock(Ref<SaidBody> Body, int Place, Ref<SaidBlock>? Outer, int From, int Loops, int Depth);

/// <param name="A">The first of its operands.</param>
[Table] public readonly partial record struct SaidEffect(
    Ref<SaidBlock> Block, int Number, int Head, Act Do, Primitive Kind, Primitive From, int X, int Y, int Z, Ref<SaidBlock>? Opens,
    Ref<Recorded>? A, Ref<Recorded>? B, Ref<Recorded>? C, Ref<Recorded>? D);

/// <summary>What a quantity is. Those that are expressions are called what they are in <see cref="Plan"/>.</summary>
public enum QuantityKind
{
    // Expressions.

    /// <summary>Number is 1 for true, 2 for false and 3 for a zero.</summary>
    Const,

    FieldOf, Make, Unary, Binary, SafeDivide, Convert, Choose, Call, None, Some, HasValue, ValueOf, RangeCount, RangeAt, RangeContains,
    RangeIndex, RangePart, SetIsUnknown,

    /// <summary>What a row has in some columns. Number is 1 if the row may not exist, and then it means nothing.</summary>
    Load,

    /// <summary>What a fact says of a row.</summary>
    FactOf,

    /// <summary>Whether a growing set has something. A is the words of what is asked for, B the set, Number the growing table, and Kept what finds it there.</summary>
    Contains,

    /// <summary>Something that has a name already.</summary>
    Named,

    /// <summary>The row being computed, and where a row is among all that wait for the same.</summary>
    Row, Member,

    /// <summary>The row whose list the kernel around this goes through.</summary>
    Walked,

    /// <summary>What an effect gives.</summary>
    Result,

    /// <summary>Some of the leaves of something, from Number on.</summary>
    Part,

    /// <summary>The leaves of A and then those of B.</summary>
    Both,

    /// <summary>One of two that are both computed.</summary>
    Select,

    /// <summary>How many rows there are. Number is the count.</summary>
    RowCount,

    /// <summary>The words that order something. Number is 1 if the largest comes first.</summary>
    Words,

    /// <summary>What a word orders.</summary>
    FromWord,

    /// <summary>Whether a row has its bit in the column that is Number.</summary>
    HasBit,

    IsSampled,

    /// <summary>The bucket of a list of words among so many. Number is the column of starts if there may be a better place, or -1.</summary>
    Bucket,

    /// <summary>
    /// Whether a row in the bucket of a key has that key, where buckets have the words of keys too. A is the place of the row and then the
    /// words, Number the column of starts, and the only column that is kept is that of the rows.
    /// </summary>
    HasKey,

    /// <summary>
    /// Where the rows of a key begin among some rows that are in the order of their keys, and where they end. A is where those rows begin and end
    /// and then the words; Number and what is kept are as in HasKey.
    /// </summary>
    FirstKey, AfterKey,

    /// <summary>The row at the place that is A among those of all buckets. Number and what is kept are the same.</summary>
    RowOf,

    /// <summary>The bytes of a number, as how many there are and three words. Number is 1 if it has a sign.</summary>
    Leb,

    /// <summary>Whether any row in the bucket of a key has that key. A is the bucket and then the words, and all else is as in HasKey.</summary>
    HasAny,
}

[Table] public readonly partial record struct LeafKind(Primitive Kind);

/// <summary>Leaves that are something together, which each language has its own name and ways for.</summary>
/// <param name="IsOptional">Whether they are a value that may be missing: the first says whether it is there.</param>
/// <param name="IsOfReference">Whether that value is a reference to a row.</param>
/// <param name="IsStruct">Whether the value is a struct.</param>
[Table] public readonly partial record struct Shape(bool IsOptional, bool IsOfReference, bool IsStruct, Range<LeafKind> Leaves);

/// <summary>How a value is kept in columns.</summary>
public enum Storing
{
    /// <summary>Each leaf has a column.</summary>
    Leaves,

    /// <summary>One column has the reference, or -1.</summary>
    Reference,

    /// <summary>The first column counts what makes a bool false.</summary>
    Inverted,

    /// <summary>One column has the word that orders the value.</summary>
    Word,

    /// <summary>One column has a total of 64 bits.</summary>
    Total,
}

/// <param name="Stored">What kind of number it has.</param>
/// <param name="IsText">Whether it is the bytes that text is in.</param>
[Table] public readonly partial record struct KeptColumn(int Column, Primitive Stored, bool IsText);

[Table] public readonly partial record struct Kept(Storing As, Range<KeptColumn> Columns);

/// <summary>What says whether a row has a fact.</summary>
public enum Telling
{
    /// <summary>A bit of its own.</summary>
    Bit,

    /// <summary>A column with the place of the fact, or -1. The value is there.</summary>
    Place,

    /// <summary>A column that is not zero. The value is at the row itself, as for the rest.</summary>
    Column,

    /// <summary>The value is not below zero.</summary>
    Value,

    /// <summary>Every row has one.</summary>
    Always,
}

/// <summary>Where the facts of rows are.</summary>
/// <param name="Column">The column that says which rows have one, if there is one.</param>
/// <param name="Rows">The count of rows that could have one.</param>
/// <param name="IsWhole">Whether the value of a row without a fact is what that means.</param>
[Table] public readonly partial record struct FactPlace(Telling By, Combining Combine, int Column, Primitive Stored, int Rows, bool IsWhole, Ref<Kept>? Value);

/// <summary>Something that is computed, as C# said it. Those that one is made of come before it.</summary>
/// <param name="Order">Its place among all.</param>
/// <param name="Shape">What its leaves are. Something without one has a single leaf, or is a list.</param>
/// <param name="Size">How many leaves it has.</param>
/// <param name="Kind">The kind of its only leaf, or of every one of a list.</param>
/// <param name="Said">A constant, or a name.</param>
/// <param name="Pin">The effect that gives it.</param>
/// <param name="Node">Instead of all that: the expression whose value it is, where it is evaluated.</param>
[Table] public readonly partial record struct Recorded(
    Ref<SaidBody> Body, int Order, QuantityKind Form, Ref<Shape>? Shape, int Size, Primitive Kind, int Number, Ref<Kept>? Kept, Ref<FactPlace>? Place, Ref<Name>? Said, Ref<SaidEffect>? Pin,
    Ref<Recorded>? A, Ref<Recorded>? B, Ref<Recorded>? C, Ref<SaidSetting>? In, Ref<Node>? Node);

/// <summary>The same. Equal ones in a body are one row, wherever they come from.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct Quantity(
    Ref<Body> Body, QuantityKind Form, Ref<Shape>? Shape, int Size, Primitive Kind, int Number, Ref<Kept>? Kept, Ref<FactPlace>? Place, Ref<Name>? Said, Ref<Effect>? Pin,
    Ref<Quantity>? A, Ref<Quantity>? B, Ref<Quantity>? C);
