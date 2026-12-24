using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Cpu;

/// <summary>
/// Writes a kernel for several rows at a time, as many as the processor's vectors hold. It has only numbers of up to
/// 32 bits, each held in 32, and reads only the rows being computed. A bool is all ones or zero. Anything else stops it
/// with <see cref="NoVectorForm"/>, and the kernel then handles one row at a time.
/// </summary>
sealed class VectorWriter(Layouts layouts, IReadOnlyList<char> storage) : KernelWriter(layouts)
{
    const string Ints = "global::System.Numerics.Vector<int>";

    /// <summary>What the numbers of the rows themselves are called.</summary>
    public const string Rows = "rows";

    public sealed class NoVectorForm : Exception;

    protected override bool ComputesBothSides => true;

    /// <summary>Which of the rows are kept, or null if all are.</summary>
    public Leaf? Kept { get; private set; }

    public override void Require(Leaf condition) => Kept = Kept is { } before ? Op(BinaryKind.And, before, condition) : condition;

    protected override void BeginLoop() => throw new NoVectorForm();

    /// <summary>Adds the rows that are kept to those that the kernel makes.</summary>
    public void Make(IReadOnlyList<Leaf> values)
    {
        var kept = Kept?.Text ?? $"{Ints}.AllBitsSet";
        foreach (var value in values) Held(value.Kind);
        Do(Act.VectorGrow);
        for (var i = 0; i < values.Count; i++) Do(Act.GrowColumn, [], from: Primitive.I32, a: -1, b: i);
        Do(Act.EndOfGrow);
        for (var i = 0; i < values.Count; i++) Do(Act.VectorPut, [values[i].Text, kept], values[i].Kind, a: i);
        Do(Act.VectorMade, kept);
    }

    protected override Leaf Row => new(Rows, Primitive.I32);

    static Primitive Held(Primitive kind) => Layouts.IsWide(kind) || kind == Primitive.F32 ? throw new NoVectorForm() : kind;

    protected override Leaf Literal(Primitive kind, string value) => new(Held(kind) switch
    {
        Primitive.Bool => value == "true" ? $"{Ints}.AllBitsSet" : $"{Ints}.Zero",
        Primitive.U32 => $"new {Ints}(unchecked((int){value}u))",
        _ => value == "0" ? $"{Ints}.Zero" : $"new {Ints}({value})",
    }, kind);

    protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
    {
        if (storage[column] is not ('n' or 's') || row != Rows || mayBeMissing) throw new NoVectorForm();
        return Compute(Act.VectorLoad, Held(kind), [], storage[column] == 's' ? Primitive.U8 : Primitive.I32, column);
    }

    protected override Leaf LoadRowCount(int rows) => Compute(Act.VectorRowCount, Primitive.I32, [], a: rows);

    protected override void StoreColumn(int column, string place, Leaf value)
    {
        if (storage[column] != 'n' || place != Rows) throw new NoVectorForm();
        Do(Act.VectorStore, [value.Text], value.Kind, a: column);
    }

    protected override Leaf Has(int grown, IReadOnlyList<Leaf> words) => throw new NoVectorForm();

    public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) => throw new NoVectorForm();

    public override Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets) => throw new NoVectorForm();

    protected override Leaf LoadBit(int column, Leaf row) => throw new NoVectorForm();

    public override void SetBit(Leaf condition, int column, Leaf row) => throw new NoVectorForm();

    public override string NewArray(int count) => throw new NoVectorForm();

    public override Leaf IsSampled(Leaf row) => throw new NoVectorForm();

    public override void CountRow(Leaf condition, int column, int part) => throw new NoVectorForm();

    protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) => Compute(Act.VectorChoose, ifTrue.Kind, [condition.Text, ifTrue.Text, ifFalse.Text]);

    protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result) =>
        kind is UnaryKind.Not or UnaryKind.Negate or UnaryKind.Complement ? Compute(Act.VectorUnary, Held(result), [value.Text], value.Kind, (int)kind) : throw new NoVectorForm();

    protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result) => kind switch
    {
        BinaryKind.Divide or BinaryKind.Remainder or BinaryKind.ShiftLeft or BinaryKind.ShiftRight or BinaryKind.ShiftRightUnsigned
            or BinaryKind.RotateLeft or BinaryKind.RotateRight or BinaryKind.AddSaturating or BinaryKind.SubtractSaturating => throw new NoVectorForm(),
        _ => Compute(Act.VectorBinary, Held(result), [left.Text, right.Text], left.Kind, (int)kind),
    };

    protected override Leaf Convert(Leaf value, Primitive to) => Compute(Act.VectorConvert, Held(to), [value.Text], value.Kind);

    protected override IReadOnlyList<Leaf> WordsOf(Leaf value) => [Compute(Act.VectorWord, Primitive.U32, [value.Text], Held(value.Kind))];

    protected override string Let(string value, Primitive kind) => Compute(Act.VectorCopy, Held(kind), [value]).Text;

    protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned) => throw new NoVectorForm();

    protected override string Variable(string? value, Primitive kind) => throw new NoVectorForm();

    protected override Value Call(Function function, IReadOnlyList<Value> arguments) => throw new NoVectorForm();

    protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves) => throw new NoVectorForm();
}
