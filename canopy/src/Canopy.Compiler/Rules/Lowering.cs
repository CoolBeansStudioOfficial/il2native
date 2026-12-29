using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>One operation of a quantity.</summary>
/// <param name="From">What kind the first operand is, or how a column is stored.</param>
/// <param name="X">The first operand, as <see cref="Lower"/> says.</param>
public readonly record struct Op(Act Do, Primitive Kind, Primitive From, int A, int B, int X, int Y, int Z);

/// <summary>An operation that is needed for a quantity. Those that it uses have lower numbers, or belong to the quantity's parts.</summary>
[Fact(Combine.Only)] public readonly partial record struct Deed(Ref<Quantity> Of, int Number, Op Is);

/// <summary>The step that gives a leaf of a quantity.</summary>
[Fact(Combine.Only)] public readonly partial record struct LeafIs(Ref<Quantity> Of, int Number, Ref<Deed> Step);

/// <summary>That a leaf is one that a part of the quantity has.</summary>
[Fact(Combine.Any)] public readonly partial record struct Passed(Ref<Quantity> Of, int Number, Ref<Quantity> Part, int Leaf);

/// <summary>The step that gives an operand of another one.</summary>
[Fact(Combine.Only)] public readonly partial record struct Takes(Ref<Deed> Of, int Place, Ref<Deed> Is);

/// <summary>The step that gives an operand of an effect.</summary>
[Fact(Combine.Only)] public readonly partial record struct Given(Ref<Effect> Of, int Place, Ref<Deed> Is);

/// <summary>What the leaves of quantities are computed by.</summary>
static class Lower
{
    // What an operand is: a step of the same quantity by its number, a leaf of one of its parts, or a small number.

    public const int Nothing = int.MinValue;

    const int Leaves = 1 << 20;

    const int Zero = -1000;
    const int One = Zero + 1;
    const int MinusOne = Zero - 1;
    const int No = Zero;
    const int Yes = One;

    /// <summary>The number of which only the highest of 32 bits is set.</summary>
    const int Sign = -2000;

    /// <summary>The first of the places of the operands that are in a list.</summary>
    public const int Listed = 8;

    static int A(int leaf) => Leaves + leaf;

    static int B(int leaf) => 2 * Leaves + leaf;

    static int C(int leaf) => 3 * Leaves + leaf;

    public static bool IsOwn(int operand) => operand >= 0 && operand < Leaves;

    public static bool IsConstant(int operand) => operand < 0 && operand != Nothing;

    /// <summary>The number that a constant is.</summary>
    public static long ValueOf(int operand) => operand == Sign ? 1L << 31 : operand - Zero;

    public static Ref<Quantity>? PartOf(Ref<Quantity> q, int operand) => (operand / Leaves) switch { 1 => q.A, 2 => q.B, 3 => q.C, _ => null };

    public static int LeafOf(int operand) => operand % Leaves;

    public static int OperandAt(Op op, int place) => place switch { 0 => op.X, 1 => op.Y, 2 => op.Z, _ => Nothing };

    public static Primitive KindOf(Ref<Quantity> q, int leaf) => q.Shape is { } shape && shape.Leaves.At(leaf) is { } known ? known.Kind : q.Kind;

    static Primitive KindOfA(Ref<Quantity> q, int leaf) => q.A is { } part ? KindOf(part, leaf) : q.Kind;

    static bool IsWide(Primitive kind) => kind is Primitive.I64 or Primitive.U64 or Primitive.F64;

    static bool IsFloat(Primitive kind) => kind is Primitive.F32 or Primitive.F64;

    static bool IsShortSigned(Primitive kind) => kind is Primitive.I8 or Primitive.I16 or Primitive.I32;

    // Operations.

    static Op Blank() => new(Act.Blank, Primitive.Bool, Primitive.Bool, 0, 0, Nothing, Nothing, Nothing);

    static Op Do(Act act, Primitive kind, int a) => new(act, kind, kind, a, 0, Nothing, Nothing, Nothing);

    static Op Binary(BinaryKind kind, Primitive of, int x, int y) => new(Act.Binary, of, of, (int)kind, 0, x, y, Nothing);

    static Op Test(BinaryKind kind, Primitive of, int x, int y) => new(Act.Binary, Primitive.Bool, of, (int)kind, 0, x, y, Nothing);

    static Op And(int x, int y) => Binary(BinaryKind.And, Primitive.Bool, x, y);

    static Op Or(int x, int y) => Binary(BinaryKind.Or, Primitive.Bool, x, y);

    static Op Unary(UnaryKind kind, Primitive to, Primitive of, int x) => new(Act.Unary, to, of, (int)kind, 0, x, Nothing, Nothing);

    static Op Not(int x) => Unary(UnaryKind.Not, Primitive.Bool, Primitive.Bool, x);

    static Op Convert(Primitive to, Primitive of, int x) => new(Act.Convert, to, of, 0, 0, x, Nothing, Nothing);

    static Op If(Primitive kind, int condition, int ifTrue, int ifFalse) => new(Act.Choose, kind, kind, 0, 0, condition, ifTrue, ifFalse);

    // Values from words.

    /// <summary>The value that a word orders, in up to three steps from one on.</summary>
    static Op OfWord(Primitive kind, int number, int first, int word) => number switch
    {
        0 => kind == Primitive.Bool ? Test(BinaryKind.NotEqual, Primitive.U32, word, Zero)
            : IsShortSigned(kind) ? Binary(BinaryKind.Xor, Primitive.U32, word, Sign)
            : kind == Primitive.U32 ? Blank() : Convert(kind, Primitive.U32, word),
        1 => IsShortSigned(kind) ? Convert(Primitive.I32, Primitive.U32, first) : Blank(),
        2 => IsShortSigned(kind) && kind != Primitive.I32 ? Convert(kind, Primitive.I32, first + 1) : Blank(),
        _ => Blank(),
    };

    static int LeafOfWord(Primitive kind, int first, int word) =>
        kind == Primitive.U32 ? word : kind == Primitive.I32 ? first + 1 : IsShortSigned(kind) ? first + 2 : first;

    // Values from columns.

    /// <summary>How a column is read: 0 where the row is certainly there, 1 where it may be missing, and 2 in a function.</summary>
    static int HowRead(Ref<Quantity> q, Ref<KeptColumn> column, bool mayBeMissing) => q.Number == 3 ? 3 : q.Body.Target switch
    {
        Target.Cuda => mayBeMissing || column.IsText || (column.Stored == Primitive.U8 && q.Body.IsFunction) ? 1 : 0,
        Target.WebGpu => q.Body.IsFunction ? 2 : mayBeMissing || column.IsText ? 1 : 0,
        _ => q.Body.IsFunction && !q.Body.HasTurns ? 2 : q.Body.IsFunction || mayBeMissing ? 1 : 0,
    };

    /// <summary>Whether WebGPU has to read more than is wanted. It has two words for 64 bits.</summary>
    static bool IsNarrowed(Ref<Quantity> q, Ref<Kept> kept, int column, Primitive kind) =>
        q.Body.Target == Target.WebGpu && !IsWide(kind) && kept.Columns.At(column) is { } from && from.Stored == Primitive.I64;

    /// <summary>How many steps it takes at most to read a value: one for each column, another for each that is narrowed, and three for what is made of them.</summary>
    static int StepsToRead(Ref<Kept> kept) => 2 * kept.Columns.Count + 3;

    static Primitive KindRead(Ref<Quantity> q, Ref<Kept> kept, int column, int leaf) =>
        kept.As switch { Storing.Reference => Primitive.I32, Storing.Word => Primitive.U32, Storing.Total => Primitive.I64, _ => KindOf(q, leaf + column) };

    /// <summary>The step that has what is in a column.</summary>
    static int ReadBy(Ref<Quantity> q, Ref<Kept> kept, int column, int first, int leaf) =>
        IsNarrowed(q, kept, column, KindRead(q, kept, column, leaf)) ? first + kept.Columns.Count + column : first + column;

    /// <summary>A step of reading a value that is kept in columns.</summary>
    /// <param name="number">Which of them. Those that load come first.</param>
    /// <param name="first">The number of the first one.</param>
    /// <param name="leaf">The leaf of the quantity that is the first of the value.</param>
    static Op Reading(Ref<Quantity> q, Ref<Kept> kept, int number, int first, int leaf, int row, bool mayBeMissing)
    {
        var columns = kept.Columns.Count;
        if (number < columns && kept.Columns.At(number) is { } from)
            return new(
                Act.Load, IsNarrowed(q, kept, number, KindRead(q, kept, number, leaf)) ? Primitive.U64 : KindRead(q, kept, number, leaf), from.Stored, from.Column, HowRead(q, from, mayBeMissing), row, Nothing, Nothing);
        if (number < 2 * columns)
            return IsNarrowed(q, kept, number - columns, KindRead(q, kept, number - columns, leaf))
                ? new(Act.Narrow, KindRead(q, kept, number - columns, leaf), Primitive.U64, 0, 0, first + number - columns, Nothing, Nothing) : Blank();
        var last = number - 2 * columns;
        return kept.As switch
        {
            Storing.Reference => last == 0 ? Test(BinaryKind.GreaterOrEqual, Primitive.I32, first, Zero) : Blank(),
            Storing.Inverted => last == 0 ? Not(ReadBy(q, kept, 0, first, leaf)) : Blank(),
            Storing.Word => OfWord(KindOf(q, leaf), last, first + 2, first),
            Storing.Total => last == 0 && KindOf(q, leaf) != Primitive.I64 ? Convert(KindOf(q, leaf), Primitive.I64, first) : Blank(),
            _ => Blank(),
        };
    }

    /// <summary>The step that gives a leaf of such a value.</summary>
    static int LeafRead(Ref<Quantity> q, Ref<Kept> kept, int number, int first, int leaf) => kept.As switch
    {
        Storing.Reference => number == 0 ? first + 2 : first,
        Storing.Inverted => number == 0 ? first + 2 * kept.Columns.Count : ReadBy(q, kept, number, first, leaf),
        Storing.Word => LeafOfWord(KindOf(q, leaf), first + 2, first),
        Storing.Total => KindOf(q, leaf) == Primitive.I64 ? first : first + 2,
        _ => ReadBy(q, kept, number, first, leaf),
    };

    // Conversions.

    /// <summary>Whether the same bits stand for a number of another kind where WebGPU has it.</summary>
    static bool HasSameBits(Primitive to, Primitive of) =>
        of is not (Primitive.F32 or Primitive.F64) && to is not (Primitive.F32 or Primitive.F64) && (IsWide(to) ? IsWide(of) : to == Primitive.U32 && of is Primitive.U8 or Primitive.U16);

    // What a device does another way: whether it converts single precision through double. CUDA has both, and does what WebGPU does.
    static bool ConvertsThroughDouble(Target target) => target switch { Target.Cpu => false, Target.Cuda => true, _ => true };

    /// <summary>A conversion, in up to two steps.</summary>
    static Op Converted(Ref<Quantity> q, Primitive of, int number) =>
        of == q.Kind ? Blank()
        : ConvertsThroughDouble(q.Body.Target) && of == Primitive.F32 && q.Kind != Primitive.F64 ? (number == 0 ? Convert(Primitive.F64, of, A(0)) : Convert(q.Kind, Primitive.F64, 0))
        : number > 0 ? Blank()
        : q.Body.Target == Target.WebGpu && HasSameBits(q.Kind, of) ? new(Act.Copy, q.Kind, of, 0, 0, A(0), Nothing, Nothing)
        : Convert(q.Kind, of, A(0));

    static int LeafConverted(Ref<Quantity> q, Primitive of) => of == q.Kind ? A(0) : ConvertsThroughDouble(q.Body.Target) && of == Primitive.F32 && q.Kind != Primitive.F64 ? 1 : 0;

    // Facts. The first step reads what says where the fact is or whether there is one. Then the value is read, and what is after that says
    // whether there is a fact and what that means.

    const int Value = 1;

    static int AfterValue(Ref<FactPlace> place) => Value + (place.Value is { } value ? StepsToRead(value) : 0);

    static bool IsMissing(Ref<Quantity> q) => q.Number == 1;

    /// <summary>Whether a fact is always read as a value, whatever says that it is there.</summary>
    static bool IsPlain(Ref<FactPlace> place) => place.By == Telling.Bit || place.Combine is Combining.Min or Combining.Max or Combining.Only;

    static Op OfFact(Ref<Quantity> q, Ref<FactPlace> place, int number)
    {
        var after = AfterValue(place);
        if (number == 0)
            return place.By switch
            {
                Telling.Bit => new(Act.HasBit, Primitive.Bool, Primitive.I32, place.Column, q.Body.Target == Target.WebGpu && q.Body.IsFunction ? 2 : 0, A(0), Nothing, Nothing),
                Telling.Place or Telling.Column =>
                    new(Act.Load, Primitive.I32, Primitive.I32, place.Column, q.Body.IsFunction && q.Body.Target != Target.Cuda ? 2 : IsMissing(q) ? 1 : 0, A(0), Nothing, Nothing),
                _ => Blank(),
            };
        if (number < after)
            return place.Value is { } kept ? Reading(q, kept, number - Value, Value, IsPlain(place) ? 1 : 0, place.By == Telling.Place ? 0 : A(0), place.By == Telling.Place || place.By == Telling.Bit || IsMissing(q)) : Blank();
        if (number >= after + 4) return Meant(q, place, number - after - 4);
        return place.By switch
        {
            Telling.Place => number == after ? Test(BinaryKind.GreaterOrEqual, Primitive.I32, 0, Zero) : Blank(),
            Telling.Column => number == after ? Test(BinaryKind.NotEqual, Primitive.I32, 0, Zero) : Blank(),
            Telling.Value => number == after ? Test(BinaryKind.GreaterOrEqual, Primitive.I32, Value, Zero) : Blank(),
            Telling.Always => !IsMissing(q) ? (number == after ? Do(Act.Literal, Primitive.Bool, Yes) : Blank()) : (number - after) switch
            {
                0 => Test(BinaryKind.GreaterOrEqual, Primitive.I32, A(0), Zero),
                1 => Do(Act.RowCount, Primitive.I32, place.Rows),
                2 => Test(BinaryKind.Less, Primitive.I32, A(0), after + 1),
                _ => And(after, after + 2),
            },
            _ => Blank(),
        };
    }

    /// <summary>What a fact is together with whether there is one, in up to two steps.</summary>
    static Op Meant(Ref<Quantity> q, Ref<FactPlace> place, int number)
    {
        if (IsPlain(place) || place.Value is not { } value) return Blank();
        var there = ThereOf(q, place);
        var read = LeafRead(q, value, 0, Value, 0);
        return place.Combine switch
        {
            Combining.Any => number == 0 && !place.IsWhole ? And(there, read) : Blank(),
            Combining.All => place.IsWhole && !IsMissing(q) ? Blank() : number == 0 ? Not(there) : Or(AfterValue(place) + 4, read),
            _ => number == 0 && !place.IsWhole ? If(KindOf(q, 0), there, read, Zero) : Blank(),
        };
    }

    /// <summary>The step that says whether there is a fact.</summary>
    static int ThereOf(Ref<Quantity> q, Ref<FactPlace> place) => place.By == Telling.Bit ? 0 : AfterValue(place) + (place.By == Telling.Always && IsMissing(q) ? 3 : 0);

    static int LeafOfFact(Ref<Quantity> q, Ref<FactPlace> place, int leaf)
    {
        if (place.Value is not { } value) return ThereOf(q, place);
        if (IsPlain(place)) return leaf == 0 ? ThereOf(q, place) : LeafRead(q, value, leaf - 1, Value, 1);
        var isAsItIs = place.IsWhole && !(place.Combine == Combining.All && IsMissing(q));
        return isAsItIs ? LeafRead(q, value, 0, Value, 0) : AfterValue(place) + (place.Combine == Combining.All ? 5 : 4);
    }

    // Whether two values are the same. Each leaf has eight numbers.

    static bool IsOptional(Ref<Quantity> q) => q.Shape is { } shape && shape.IsOptional;

    static bool IsStruct(Ref<Quantity> q) => q.Shape is { } shape && shape.IsStruct;

    /// <summary>Records compare fields with Equals, for which NaN equals NaN.</summary>
    static bool HasNaN(Ref<Quantity> part, int leaf) => IsStruct(part) && IsFloat(KindOf(part, leaf));

    static int SameLeaf(Ref<Quantity> part, int leaf) => 8 * leaf + (HasNaN(part, leaf) ? 4 : 0);

    static int SameUpTo(Ref<Quantity> part, int leaf) => leaf == (IsOptional(part) ? 1 : 0) ? SameLeaf(part, leaf) : 8 * leaf + 5;

    static Op Same(Ref<Quantity> q, Ref<Quantity> part, int number)
    {
        var leaf = number / 8;
        var all = SameUpTo(part, part.Size - 1);
        if (leaf >= part.Size)
            return (number - 8 * part.Size) switch
            {
                0 => IsOptional(part) ? Not(A(0)) : Blank(),
                1 => IsOptional(part) ? Or(8 * part.Size, all) : Blank(),
                2 => IsOptional(part) ? And(0, 8 * part.Size + 1) : Blank(),
                3 => (BinaryKind)q.Number == BinaryKind.NotEqual ? Not(IsOptional(part) ? 8 * part.Size + 2 : all) : Blank(),
                _ => Blank(),
            };
        return (number % 8) switch
        {
            0 => Test(BinaryKind.Equal, KindOf(part, leaf), A(leaf), B(leaf)),
            1 => HasNaN(part, leaf) ? Test(BinaryKind.NotEqual, KindOf(part, leaf), A(leaf), A(leaf)) : Blank(),
            2 => HasNaN(part, leaf) ? Test(BinaryKind.NotEqual, KindOf(part, leaf), B(leaf), B(leaf)) : Blank(),
            3 => HasNaN(part, leaf) ? And(8 * leaf + 1, 8 * leaf + 2) : Blank(),
            4 => HasNaN(part, leaf) ? Or(8 * leaf, 8 * leaf + 3) : Blank(),
            5 => leaf > (IsOptional(part) ? 1 : 0) ? And(SameUpTo(part, leaf - 1), SameLeaf(part, leaf)) : Blank(),
            _ => Blank(),
        };
    }

    static bool ComparesParts(Ref<Quantity> q) => (BinaryKind)q.Number is BinaryKind.Equal or BinaryKind.NotEqual && q.A is { } part && (part.Size > 1 || HasNaN(part, 0));

    // Division.

    static bool CanOverflow(Primitive kind) => kind is Primitive.I32 or Primitive.I64;

    /// <summary>Division with a stated result for zero. For a divisor of -1 the quotient wraps, which not every processor does by itself.</summary>
    static Op Divided(Ref<Quantity> q, int number)
    {
        var kind = q.Number == 1 ? BinaryKind.Remainder : BinaryKind.Divide;
        if (!CanOverflow(q.Kind))
            return number switch
            {
                0 => Test(BinaryKind.Equal, q.Kind, B(0), Zero),
                1 => If(q.Kind, 0, One, B(0)),
                2 => Binary(kind, q.Kind, A(0), 1),
                3 => If(q.Kind, 0, C(0), 2),
                _ => Blank(),
            };
        return number switch
        {
            0 => Test(BinaryKind.Equal, q.Kind, B(0), Zero),
            1 => Test(BinaryKind.Equal, q.Kind, B(0), MinusOne),
            2 => Or(0, 1),
            3 => If(q.Kind, 2, One, B(0)),
            4 => Binary(kind, q.Kind, A(0), 3),
            5 => q.Number == 1 ? Blank() : Unary(UnaryKind.Negate, q.Kind, q.Kind, A(0)),
            6 => If(q.Kind, 1, q.Number == 1 ? Zero : 5, 4),
            7 => If(q.Kind, 0, C(0), 6),
            _ => Blank(),
        };
    }

    // Words. Each leaf has eight numbers.

    /// <summary>The leaf that a word is of, and twice that with one more for the second word of a leaf that has two.</summary>
    static int PlaceOfWord(Ref<Quantity> part, int word)
    {
        var left = word;
        for (var i = 0; i < 1024; i++)
        {
            var words = IsWide(KindOf(part, i)) ? 2 : 1;
            if (left < words) return 2 * i + left;
            left -= words;
        }

        return 0;
    }

    static bool IsReference(Ref<Quantity> part) => part.Shape is { } shape && shape.IsOptional && shape.IsOfReference;

    static Op Worded(Ref<Quantity> q, Ref<Quantity> part, int number)
    {
        if (IsReference(part))
            return number switch
            {
                0 => Binary(BinaryKind.Add, Primitive.I32, A(1), One),
                2 => If(Primitive.I32, A(0), 0, Zero),
                4 => q.Number == 1 ? Unary(UnaryKind.Complement, Primitive.I32, Primitive.I32, 2) : Blank(),
                _ => Blank(),
            };
        var leaf = number / 8;
        var which = number % 2;
        if (leaf >= part.Size || (which == 1 && !IsWide(KindOf(part, leaf)))) return Blank();
        var isGuarded = IsOptional(part) && leaf > 0;
        return (number % 8 / 2) switch
        {
            0 => new(Act.Word, Primitive.U32, KindOf(part, leaf), IsWide(KindOf(part, leaf)) ? which + 1 : 0, 0, A(leaf), Nothing, Nothing),
            1 => isGuarded ? If(Primitive.U32, A(0), number - 2, Zero) : Blank(),
            2 => q.Number == 1 ? Unary(UnaryKind.Complement, Primitive.U32, Primitive.U32, isGuarded ? number - 2 : number - 4) : Blank(),
            _ => Blank(),
        };
    }

    static int LeafOfWords(Ref<Quantity> q, Ref<Quantity> part, int word)
    {
        if (IsReference(part)) return q.Number == 1 ? 4 : 2;
        var place = PlaceOfWord(part, word);
        return 8 * (place / 2) + place % 2 + (q.Number == 1 ? 4 : IsOptional(part) && place > 1 ? 2 : 0);
    }

    // Constants.

    static bool IsTrue(Ref<Quantity>? q) => q is { } part && part.Form == QuantityKind.Const && part.Number == 1;

    static bool IsFalse(Ref<Quantity>? q) => q is { } part && part.Form == QuantityKind.Const && part.Number == 2;

    /// <summary>The part that an operation is the same as, because the other one is a constant, or nothing.</summary>
    static int SameAsPart(Ref<Quantity> q) => q.Kind != Primitive.Bool ? Nothing : (BinaryKind)q.Number switch
    {
        BinaryKind.And => IsTrue(q.A) || IsFalse(q.B) ? B(0) : IsTrue(q.B) || IsFalse(q.A) ? A(0) : Nothing,
        BinaryKind.Or => IsFalse(q.A) || IsTrue(q.B) ? B(0) : IsFalse(q.B) || IsTrue(q.A) ? A(0) : Nothing,
        _ => Nothing,
    };

    // Everything.

    /// <summary>How many numbers the steps of a quantity have at most.</summary>
    public static int StepsOf(Ref<Quantity> q) => q.Form switch
    {
        QuantityKind.Make or QuantityKind.FieldOf or QuantityKind.HasValue or QuantityKind.ValueOf or QuantityKind.RangeCount or QuantityKind.Part or QuantityKind.Both => 0,
        QuantityKind.None or QuantityKind.Choose or QuantityKind.Select => q.Size,
        QuantityKind.Binary => ComparesParts(q) && q.A is { } part ? 8 * part.Size + 4 : 1,
        QuantityKind.SafeDivide => 8,
        QuantityKind.Convert => 2,
        QuantityKind.RangeAt or QuantityKind.RangeContains or QuantityKind.RangeIndex => 4,
        QuantityKind.RangePart => 6,
        QuantityKind.Load => q.Kept is { } kept ? StepsToRead(kept) : 0,
        QuantityKind.FactOf => q.Place is { } place ? AfterValue(place) + 6 : 0,
        QuantityKind.Contains => 5,
        QuantityKind.Words => q.A is { } worded ? 8 * worded.Size : 0,
        QuantityKind.FromWord => 3,
        QuantityKind.Call => q.Size == 1 ? 1 : 1 + q.Size,
        QuantityKind.Leb => 5,
        _ => 1,
    };

    /// <summary>A step of a quantity by its number. Not every number has one.</summary>
    public static Op StepOf(Ref<Quantity> q, int number) => q.Form switch
    {
        QuantityKind.Const => Do(Act.Literal, q.Kind, Nothing),
        QuantityKind.Named => Do(Act.Named, q.Kind, 0),
        QuantityKind.Row => Do(Act.Row, q.Kind, 0),
        QuantityKind.Member => Do(Act.Member, q.Kind, 0),
        QuantityKind.Walked => Do(Act.Walked, q.Kind, 0),
        QuantityKind.Result => Do(Act.Result, q.Kind, 0),
        QuantityKind.None => Do(Act.Literal, KindOf(q, number), Zero),
        QuantityKind.Some => Do(Act.Literal, Primitive.Bool, Yes),
        QuantityKind.RowCount => Do(Act.RowCount, Primitive.I32, q.Number),
        QuantityKind.Unary => Unary((UnaryKind)q.Number, q.Kind, KindOfA(q, 0), A(0)),
        QuantityKind.Binary => ComparesParts(q) && q.A is { } part ? Same(q, part, number) : new(Act.Binary, q.Kind, KindOfA(q, 0), q.Number, 0, A(0), B(0), Nothing),
        QuantityKind.SafeDivide => Divided(q, number),
        QuantityKind.Convert => Converted(q, KindOfA(q, 0), number),
        QuantityKind.Choose or QuantityKind.Select => If(KindOf(q, number), A(0), B(number), C(number)),
        QuantityKind.Load => q.Kept is { } kept ? Reading(q, kept, number, 0, 0, A(0), IsMissing(q)) : Blank(),
        QuantityKind.FactOf => q.Place is { } place ? OfFact(q, place, number) : Blank(),
        QuantityKind.SetIsUnknown => Test(BinaryKind.Less, Primitive.I32, A(1), Zero),
        QuantityKind.HasBit => new(Act.HasBit, Primitive.Bool, Primitive.I32, q.Number, q.Body.Target == Target.WebGpu && q.Body.IsFunction ? 2 : 0, A(0), Nothing, Nothing),
        QuantityKind.IsSampled => new(Act.IsSampled, Primitive.Bool, Primitive.I32, 0, 0, A(0), Nothing, Nothing),
        QuantityKind.FromWord => OfWord(q.Kind, number, 0, A(0)),
        QuantityKind.Words => q.A is { } worded ? Worded(q, worded, number) : Blank(),
        QuantityKind.Bucket => q.Number >= 0 ? new(Act.Place, Primitive.I32, Primitive.U32, q.Number, 0, Nothing, Nothing, Nothing) : new(Act.Bucket, Primitive.I32, Primitive.U32, 0, 0, Nothing, B(0), Nothing),
        QuantityKind.HasKey => new(Act.HasKey, Primitive.Bool, Primitive.U32, q.Number, ColumnOf(q), Nothing, Nothing, Nothing),
        QuantityKind.HasAny => new(Act.HasAny, Primitive.Bool, Primitive.U32, q.Number, ColumnOf(q), Nothing, Nothing, Nothing),
        QuantityKind.FirstKey => new(Act.FirstKey, Primitive.I32, Primitive.U32, q.Number, ColumnOf(q), Nothing, Nothing, Nothing),
        QuantityKind.AfterKey => new(Act.AfterKey, Primitive.I32, Primitive.U32, q.Number, ColumnOf(q), Nothing, Nothing, Nothing),
        QuantityKind.RowOf => new(Act.RowOf, Primitive.I32, Primitive.I32, q.Number, ColumnOf(q), A(0), Nothing, Nothing),
        QuantityKind.Leb => number == 0 ? new(Act.Leb, Primitive.I32, KindOfA(q, 0), q.Number, 0, A(0), Nothing, Nothing) : new(Act.Item, number == 1 ? Primitive.I32 : Primitive.U32, Primitive.I32, number - 1, 1, 0, Nothing, Nothing),
        QuantityKind.Call => number == 0 ? new(Act.Call, KindOf(q, 0), Primitive.I32, q.Number, q.Size == 1 ? 0 : 1, Nothing, Nothing, Nothing) : new(Act.Item, KindOf(q, number - 1), Primitive.I32, number - 1, 0, 0, Nothing, Nothing),
        QuantityKind.Contains => number switch
        {
            0 => new(Act.Has, Primitive.Bool, Primitive.U32, q.Number, 0, Nothing, Nothing, Nothing),
            1 => Test(BinaryKind.Less, Primitive.I32, B(1), Zero),
            2 => Test(BinaryKind.Greater, Primitive.I32, B(1), Zero),
            3 => And(2, 0),
            _ => Or(1, 3),
        },
        QuantityKind.RangeAt => number switch
        {
            0 => Test(BinaryKind.GreaterOrEqual, Primitive.I32, B(0), Zero),
            1 => Test(BinaryKind.Less, Primitive.I32, B(0), A(1)),
            2 => And(0, 1),
            _ => Binary(BinaryKind.Add, Primitive.I32, A(0), B(0)),
        },
        QuantityKind.RangeContains or QuantityKind.RangeIndex => number switch
        {
            0 => Binary(BinaryKind.Subtract, Primitive.I32, B(0), A(0)),
            1 => Test(BinaryKind.GreaterOrEqual, Primitive.I32, 0, Zero),
            2 => Test(BinaryKind.Less, Primitive.I32, 0, A(1)),
            _ => And(1, 2),
        },
        QuantityKind.RangePart => number switch
        {
            0 => Binary(BinaryKind.Max, Primitive.I32, B(0), Zero),
            1 => Binary(BinaryKind.Min, Primitive.I32, 0, A(1)),
            2 => Binary(BinaryKind.Subtract, Primitive.I32, A(1), 1),
            3 => Binary(BinaryKind.Add, Primitive.I32, A(0), 1),
            4 => Binary(BinaryKind.Max, Primitive.I32, C(0), Zero),
            _ => Binary(BinaryKind.Min, Primitive.I32, 4, 2),
        },
        _ => Blank(),
    };

    /// <summary>What gives a leaf of a quantity: one of its steps, or a leaf of one of its parts.</summary>
    public static int SourceOf(Ref<Quantity> q, int leaf) => q.Form switch
    {
        QuantityKind.Make or QuantityKind.HasValue => A(leaf),
        QuantityKind.FieldOf or QuantityKind.Part => A(q.Number + leaf),
        QuantityKind.ValueOf => A(leaf + 1),
        QuantityKind.RangeCount => A(1),
        QuantityKind.Some => leaf == 0 ? 0 : A(leaf - 1),
        QuantityKind.Both => q.A is { } first && leaf >= first.Size ? B(leaf - first.Size) : A(leaf),
        QuantityKind.None => leaf,
        QuantityKind.Choose or QuantityKind.Select => IsTrue(q.A) ? B(leaf) : IsFalse(q.A) ? C(leaf) : leaf,
        QuantityKind.Binary => SameAsPart(q) != Nothing ? SameAsPart(q) : !ComparesParts(q) || q.A is not { } part ? 0
            : (BinaryKind)q.Number == BinaryKind.NotEqual ? 8 * part.Size + 3 : IsOptional(part) ? 8 * part.Size + 2 : SameUpTo(part, part.Size - 1),
        QuantityKind.SafeDivide => CanOverflow(q.Kind) ? 7 : 3,
        QuantityKind.Convert => LeafConverted(q, KindOfA(q, 0)),
        QuantityKind.Load => q.Kept is { } kept ? LeafRead(q, kept, leaf, 0, 0) : 0,
        QuantityKind.FactOf => q.Place is { } place ? LeafOfFact(q, place, leaf) : 0,
        QuantityKind.FromWord => LeafOfWord(q.Kind, 0, A(0)),
        QuantityKind.Words => q.A is { } worded ? LeafOfWords(q, worded, leaf) : 0,
        QuantityKind.Call => q.Size == 1 ? 0 : 1 + leaf,
        QuantityKind.Leb => 1 + leaf,
        QuantityKind.Contains => 4,
        QuantityKind.RangeAt => 2 + leaf,
        QuantityKind.RangeContains => 3,
        QuantityKind.RangeIndex => leaf == 0 ? 3 : 0,
        QuantityKind.RangePart => leaf == 0 ? 3 : 5,
        _ => 0,
    };

    /// <summary>The only column that a quantity needs.</summary>
    static int ColumnOf(Ref<Quantity> q) => q.Kept is { } kept && kept.Columns.At(0) is { } only ? only.Column : 0;

    /// <summary>Whether an operation takes a list of any length. That is the quantity's or the effect's first part then.</summary>
    public static bool TakesList(Act act) => act is Act.Bucket or Act.Place or Act.Has or Act.HasKey or Act.HasAny or Act.FirstKey or Act.AfterKey or Act.Call or Act.OverChain or Act.HashedKey or Act.WriteCall or Act.ReturnAll;

    /// <summary>Whether a step is something that needs no line of its own, wherever it is used.</summary>
    public static bool IsInline(Act act) => act is Act.Literal or Act.Named or Act.Row or Act.Member or Act.Walked;

}

/// <summary>Finds the operations that quantities are computed by.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(Body), typeof(Block), typeof(Effect), typeof(Holds), typeof(Listing), typeof(HasTurns), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded), typeof(Quantity), typeof(Stands), typeof(FirstSaid),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(SaidSetting), typeof(Setting)],
    Rules = [typeof(HandingOn)])]
public static class Operating
{
    [Rule]
    static Facts<Deed> Steps(Table<Quantity> all) =>
        from q in all.Rows
        from slot in q.Body.All.Slots.Part(0, Lower.StepsOf(q)).Rows
        let step = Lower.StepOf(q, slot.Number)
        where step.Do != Act.Blank
        select new Deed(q, slot.Number, step);

    [Rule]
    static Facts<Passed> OfParts(Table<Quantity> all) =>
        from q in all.Rows
        from slot in q.Body.All.Slots.Part(0, q.Size).Rows
        let at = Lower.SourceOf(q, slot.Number)
        where !Lower.IsOwn(at)
        from part in Lower.PartOf(q, at)
        select new Passed(q, slot.Number, part, Lower.LeafOf(at));

    [Rule]
    static Facts<Takes> Own(Table<Deed> steps, Table<Deed> others) =>
        from step in steps.Rows
        from slot in step.Of.Body.All.Slots.Part(0, 3).Rows
        let at = Lower.OperandAt(step.Is, slot.Number)
        where Lower.IsOwn(at)
        join other in others.Rows on new { step.Of, Number = at } equals new { other.Of, other.Number }
        select new Takes(step, slot.Number, other);

    [Rule]
    static Facts<Takes> OfOthers(Table<Deed> steps, Table<LeafIs> leaves) =>
        from step in steps.Rows
        from slot in step.Of.Body.All.Slots.Part(0, 3).Rows
        let at = Lower.OperandAt(step.Is, slot.Number)
        from part in Lower.PartOf(step.Of, at)
        join leaf in leaves on new { Of = part, Number = Lower.LeafOf(at) } equals new { leaf.Of, leaf.Number }
        select new Takes(step, slot.Number, leaf.Step);

    [Rule]
    static Facts<Takes> InLists(Table<Deed> steps, Table<LeafIs> leaves) =>
        from step in steps.Rows
        where Lower.TakesList(step.Is.Do)
        from list in step.Of.A
        join leaf in leaves on list equals leaf.Of
        select new Takes(step, Lower.Listed + leaf.Number, leaf.Step);

    [Rule]
    static Facts<Given> ToEffects(Table<Holds> all, Table<LeafIs> leaves) =>
        from one in all
        where !Lower.TakesList(one.Of.Do)
        join leaf in leaves on new { Of = one.Is, Number = 0 } equals new { leaf.Of, leaf.Number }
        select new Given(one.Of, one.Place, leaf.Step);

    [Rule]
    static Facts<Given> ListsToEffects(Table<Holds> all, Table<LeafIs> leaves) =>
        from one in all
        where one.Place == 0 && Lower.TakesList(one.Of.Do)
        join leaf in leaves on one.Is equals leaf.Of
        select new Given(one.Of, Lower.Listed + leaf.Number, leaf.Step);
}

[Repeat(BoundedBy = "how deep values are inside of others")]
static class HandingOn
{
    [Rule]
    static Facts<LeafIs> Own(Table<Quantity> all, Table<Deed> steps) =>
        from q in all.Rows
        from slot in q.Body.All.Slots.Part(0, q.Size).Rows
        let at = Lower.SourceOf(q, slot.Number)
        where Lower.IsOwn(at)
        join step in steps.Rows on new { Of = q, Number = at } equals new { step.Of, step.Number }
        select new LeafIs(q, slot.Number, step);

    [Rule]
    static Facts<LeafIs> OfPart(Table<Passed> all, Table<LeafIs> leaves) =>
        from one in all
        join leaf in leaves on new { Of = one.Part, Number = one.Leaf } equals new { leaf.Of, leaf.Number }
        select new LeafIs(one.Of, one.Number, leaf.Step);
}
