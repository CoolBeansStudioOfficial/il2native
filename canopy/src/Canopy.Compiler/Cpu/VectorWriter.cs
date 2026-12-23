using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Cpu;

/// <summary>
/// Writes a kernel for several rows at a time, as many as the processor's vectors hold. It has only numbers of up to
/// 32 bits, each held in 32, and reads only the rows being computed. A bool is all ones or zero. Anything else stops it
/// with <see cref="NoVectorForm"/>, and the kernel then handles one row at a time.
/// </summary>
sealed class VectorWriter(Layouts layouts, IReadOnlyList<char> storage) : KernelWriter(layouts)
{
    const string Vector = "global::System.Numerics.Vector";
    const string Ints = Vector + "<int>";

    public sealed class NoVectorForm : Exception;

    public IReadOnlyList<string> Body => Lines;

    protected override bool ComputesBothSides => true;

    protected override Leaf Row => new("rows", Primitive.I32);

    protected override string TypeName(Primitive kind) => Ints;

    static Primitive Held(Primitive kind) => Layouts.IsWide(kind) || kind == Primitive.F32 ? throw new NoVectorForm() : kind;

    protected override Leaf Literal(Primitive kind, string value) => new(Held(kind) switch
    {
        Primitive.Bool => value == "true" ? $"{Ints}.AllBitsSet" : $"{Ints}.Zero",
        Primitive.U32 => $"new {Ints}(unchecked((int){value}u))",
        _ => value == "0" ? $"{Ints}.Zero" : $"new {Ints}({value})",
    }, kind);

    protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
    {
        if (storage[column] is not ('n' or 's') || row != "rows" || mayBeMissing) throw new NoVectorForm();
        var value = storage[column] == 's' ? $"global::Canopy.Cpu.CpuColumns.Widen(c{column}, i)" : $"new {Ints}(c{column}, i)";
        return new(Held(kind) == Primitive.Bool ? $"~{Vector}.Equals({value}, {Ints}.Zero)" : value, kind);
    }

    protected override Leaf LoadRowCount(int rows) => new($"new {Ints}(c.Rows({rows}))", Primitive.I32);

    protected override void StoreColumn(int column, string place, Leaf value)
    {
        if (storage[column] != 'n' || place != "rows") throw new NoVectorForm();
        Line(value.Kind == Primitive.Bool ? $"({value.Text} & {Ints}.One).CopyTo(c{column}, i);" : $"({value.Text}).CopyTo(c{column}, i);");
    }

    protected override Leaf Has(int grown, IReadOnlyList<Leaf> words) => throw new NoVectorForm();

    public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) => throw new NoVectorForm();

    public override Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets) => throw new NoVectorForm();

    protected override Leaf LoadBit(int column, Leaf row) => throw new NoVectorForm();

    public override void SetBit(Leaf condition, int column, Leaf row) => throw new NoVectorForm();

    protected override string LoopText => throw new NoVectorForm();

    public override string NewArray(int count) => throw new NoVectorForm();

    public override Leaf IsSampled(Leaf row) => throw new NoVectorForm();

    public override void CountRow(Leaf condition, int column, int part) => throw new NoVectorForm();

    protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) =>
        new($"{Vector}.ConditionalSelect({condition.Text}, {ifTrue.Text}, {ifFalse.Text})", ifTrue.Kind);

    protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result) => kind switch
    {
        UnaryKind.Not => new($"~{value.Text}", result),
        UnaryKind.Negate => Fitted($"{Ints}.Zero - {value.Text}", result),
        UnaryKind.Complement => Fitted($"~{value.Text}", result),
        _ => throw new NoVectorForm(),
    };

    protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result)
    {
        var (a, b) = (left.Text, right.Text);
        var isUnsigned = left.Kind == Primitive.U32;
        return kind switch
        {
            BinaryKind.Equal => new($"{Vector}.Equals({a}, {b})", result),
            BinaryKind.NotEqual => new($"~{Vector}.Equals({a}, {b})", result),
            BinaryKind.Less => Compared("LessThan"),
            BinaryKind.LessOrEqual => Compared("LessThanOrEqual"),
            BinaryKind.Greater => Compared("GreaterThan"),
            BinaryKind.GreaterOrEqual => Compared("GreaterThanOrEqual"),
            BinaryKind.And => new($"{a} & {b}", result),
            BinaryKind.Or => new($"{a} | {b}", result),
            BinaryKind.Xor => new($"{a} ^ {b}", result),
            BinaryKind.Add => Fitted($"{a} + {b}", result),
            BinaryKind.Subtract => Fitted($"{a} - {b}", result),
            BinaryKind.Multiply => Fitted($"{a} * {b}", result),
            BinaryKind.Min => Compared("Min"),
            BinaryKind.Max => Compared("Max"),
            _ => throw new NoVectorForm(),
        };

        Leaf Compared(string name) => new(
            isUnsigned ? $"{Vector}.AsVectorInt32({Vector}.{name}({Vector}.AsVectorUInt32({a}), {Vector}.AsVectorUInt32({b})))" : $"{Vector}.{name}({a}, {b})", result);
    }

    /// <summary>The low bits of 32, as the number they are in a smaller type.</summary>
    static Leaf Fitted(string text, Primitive kind) => new(Held(kind) switch
    {
        Primitive.I8 => $"{Vector}.ShiftRightArithmetic({Vector}.ShiftLeft({text}, 24), 24)",
        Primitive.I16 => $"{Vector}.ShiftRightArithmetic({Vector}.ShiftLeft({text}, 16), 16)",
        Primitive.U8 => $"({text}) & new {Ints}(255)",
        Primitive.U16 => $"({text}) & new {Ints}(65535)",
        _ => text,
    }, kind);

    protected override Leaf Convert(Leaf value, Primitive to) =>
        value.Kind == Primitive.Bool ? new($"{value.Text} & {Ints}.One", Held(to))
        : to == Primitive.Bool ? new($"~{Vector}.Equals({value.Text}, {Ints}.Zero)", to)
        : Fitted(value.Text, to);

    protected override IReadOnlyList<Leaf> WordsOf(Leaf value) =>
        [new(Let(Held(value.Kind) switch
        {
            Primitive.Bool => $"{value.Text} & {Ints}.One",
            Primitive.U8 or Primitive.U16 or Primitive.U32 => value.Text,
            _ => $"{value.Text} ^ new {Ints}(int.MinValue)",
        }, Primitive.U32), Primitive.U32)];

    protected override string Let(string value, Primitive kind)
    {
        var name = NewName();
        Held(kind);
        Line($"var {name} = {value};");
        return name;
    }

    protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned) => throw new NoVectorForm();

    protected override string Variable(string? value, Primitive kind) => throw new NoVectorForm();

    protected override void While(string condition) => throw new NoVectorForm();

    protected override string For(string counter, int count) => throw new NoVectorForm();

    protected override Value Call(Function function, IReadOnlyList<Value> arguments) => throw new NoVectorForm();

    protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves) => throw new NoVectorForm();
}
