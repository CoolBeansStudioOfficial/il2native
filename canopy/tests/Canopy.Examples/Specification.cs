namespace Canopy.Examples;

// The examples of CANOPY.md section 2, as they stand there, with the declarations they assume.

public readonly record struct Identity(int Assembly, int Member);

public enum OpKind { Other, EnterTry, LeaveTry }

public enum TypeKind { Int32, Int64, Double, Pointer }

public enum Width { Four, Eight, Pointer }

public enum Inside { No, Yes }

[Table] public readonly partial record struct Op(OpKind Kind);

[Table] public readonly partial record struct Method(Identity Identity, Range<Op> Body);

[Table] public readonly partial record struct Call(Ref<Method> Caller, Ref<Method> Target);

[Table] public readonly partial record struct Root(Ref<Method> Method);

[Table] public readonly partial record struct Local(TypeKind Kind);

[Fact(Combine.Any)] public readonly partial record struct Live(Ref<Method> Method);

[Fact(Combine.Any)] public readonly partial record struct Protected(Ref<Op> Op);

[Fact(Combine.Only)] public readonly partial record struct LocalWidth(Ref<Local> Local, Width Width);

[Repeat(BoundedBy = "call depth")]
static class Reachability
{
    [Rule] static Facts<Live> RootsAreLive(Table<Root> roots) =>
        from root in roots select new Live(root.Method);

    // A call in a live method makes its target live.
    [Rule] static Facts<Live> CallsReach(Table<Call> calls) =>
        from call in calls where call.Caller.Live select new Live(call.Target);
}

static class Bodies
{
    // Is each operation inside a protected region? The state carries from one operation to the next.
    [Rule]
    static Facts<Protected> InsideTry(Table<Op> ops) =>
        from step in ops.SolveSequence(Inside.No, (Op op, Inside state) => op.Kind switch
        {
            OpKind.EnterTry => Inside.Yes,
            OpKind.LeaveTry => Inside.No,
            _               => state,
        })
        where step.Before == Inside.Yes
        select new Protected(step.Row);

    [Rule]
    static Facts<LocalWidth> Widths(Table<Local> locals) =>
        from local in locals.Rows select new LocalWidth(local, WidthOf(local.Kind));

    static Width WidthOf(TypeKind kind) => kind switch
    {
        TypeKind.Int64 or TypeKind.Double => Width.Eight,
        TypeKind.Pointer                  => Width.Pointer,
        _                                 => Width.Four,
    };
}

[Stage(Reads = [typeof(Method), typeof(Op), typeof(Call), typeof(Root), typeof(Local)], Rules = [typeof(Reachability), typeof(Bodies)])]
public static class SpecificationStage;

[Pipeline(
    Inputs = [typeof(Method), typeof(Op), typeof(Call), typeof(Root), typeof(Local)],
    Stages = [typeof(SpecificationStage)],
    Outputs = [typeof(Live), typeof(Protected), typeof(LocalWidth)])]
public static partial class Specification;

// The example of section 3.2: whether each operation is inside a try, its size, which depends on that, and where it goes.

[Fact(Combine.Only)] public readonly partial record struct EncodedSize(Ref<Op> Op, int Bytes);

[Fact(Combine.Only)] public readonly partial record struct EncodedAt(Ref<Op> Op, long Offset);

[Stage(Reads = [typeof(Method), typeof(Op)])]
public static class Encoding
{
    [Rule] static Facts<Protected> InsideTry(Table<Op> ops) =>
        from step in ops.SolveSequence(Inside.No, (Op op, Inside state) => op.Kind switch
        {
            OpKind.EnterTry => Inside.Yes,
            OpKind.LeaveTry => Inside.No,
            _               => state,
        })
        where step.Before == Inside.Yes
        select new Protected(step.Row);

    [Rule] static Facts<EncodedSize> Sizes(Table<Op> ops) =>
        from op in ops.Rows select new EncodedSize(op, op.Protected ? 3 : 1);

    [Rule] static Facts<EncodedAt> Places(Table<Op> ops) =>
        from placed in (from op in ops.Rows orderby op select op).RunningTotal(op => op.EncodedSize ?? 0)
        select new EncodedAt(placed.Row, placed.Before);
}

[Pipeline(Inputs = [typeof(Method), typeof(Op)], Stages = [typeof(Encoding)], Outputs = [typeof(EncodedAt)])]
public static partial class Encoded;
