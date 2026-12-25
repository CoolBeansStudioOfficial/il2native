namespace Canopy.Compiler.Rules;

// The numbers of the values that a state can have. A state is its leaves, and each leaf has some values: its number says for each leaf which of
// them it is, as the digits of a number do. The first leaf is the most significant one, and the values of a leaf have the order in which its
// type states them, each once.

/// <summary>A leaf of the type of a state, by its place among them.</summary>
/// <param name="IsLast">Whether it is the last one.</param>
[Table] public readonly partial record struct StateLeaf(int Place, bool IsLast);

/// <summary>A value that a leaf's type states.</summary>
/// <param name="SameAs">The first place at which the type states the same number.</param>
[Table] public readonly partial record struct LeafValue(Ref<StateLeaf> Leaf, int Position, int SameAs);

[Fact(Combine.Sum)] public readonly partial record struct DigitsUpTo(Ref<LeafValue> Value, long Number);

[Fact(Combine.Sum)] public readonly partial record struct LeafSize(Ref<StateLeaf> Leaf, long Number);

[Fact(Combine.Only)] public readonly partial record struct StrideOf(Ref<StateLeaf> Leaf, long Number);

/// <summary>How many values a leaf has, and by how much the next of them raises the number of a state.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeafDigit(Ref<StateLeaf> Leaf, int Place, int Size, int Stride);

/// <summary>Which of the values that a leaf's type states a digit stands for.</summary>
[Fact(Combine.Any)] public readonly partial record struct DigitValue(Ref<StateLeaf> Leaf, int Place, int Digit, int Position);

[Repeat(BoundedBy = "the number of leaves of a state")]
static class Striding
{
    [Rule] static Facts<StrideOf> Last(Table<StateLeaf> leaves) => from leaf in leaves.Rows where leaf.IsLast select new StrideOf(leaf, 1);

    [Rule]
    static Facts<StrideOf> Before(Table<StateLeaf> leaves, Table<StateLeaf> next) =>
        from leaf in leaves.Rows
        join after in next.Rows on leaf.Place + 1 equals after.Place
        from stride in after.StrideOf
        select new StrideOf(leaf, stride * after.LeafSize);
}

[Stage(Reads = [typeof(StateLeaf), typeof(LeafValue)], Rules = [typeof(Striding)])]
public static class StateDigits
{
    static bool IsFirstOfItsNumber(Ref<LeafValue> value) => value.Position == value.SameAs;

    [Rule]
    static Facts<DigitsUpTo> UpTo(Table<LeafValue> values, Table<LeafValue> others) =>
        from value in values.Rows
        where IsFirstOfItsNumber(value)
        join other in others.Rows on value.Leaf equals other.Leaf
        where IsFirstOfItsNumber(other) && other.Position <= value.Position
        select new DigitsUpTo(value, 1);

    [Rule] static Facts<LeafSize> Sizes(Table<LeafValue> values) => from value in values.Rows where IsFirstOfItsNumber(value) select new LeafSize(value.Leaf, 1);

    [Rule]
    static Facts<LeafDigit> Digits(Table<StateLeaf> leaves) =>
        from leaf in leaves.Rows from stride in leaf.StrideOf select new LeafDigit(leaf, leaf.Place, (int)leaf.LeafSize, (int)stride);

    [Rule]
    static Facts<DigitValue> Values(Table<LeafValue> values) =>
        from value in values.Rows where value.Position == value.SameAs select new DigitValue(value.Leaf, value.Leaf.Place, (int)value.DigitsUpTo - 1, value.Position);
}

/// <summary>Numbers the values of a state.</summary>
[Pipeline(Inputs = [typeof(StateLeaf), typeof(LeafValue)], Stages = [typeof(StateDigits)], Outputs = [typeof(LeafDigit), typeof(DigitValue)])]
public static partial class StateNumbering;
