using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The statements of a row function, as far as they say what is done in the kernel: which variables are only names for their values, which
// ones change, and which statements nothing comes after.

/// <summary>A variable of the function.</summary>
[Table] public readonly partial record struct SaidVariable(bool IsParameter);

/// <summary>A statement where it is.</summary>
/// <param name="In">The statement it is directly inside of, and in which of its lists: 1 for what is done if it holds, 2 if it does not.</param>
/// <param name="Sets">What it assigns.</param>
/// <param name="Reads">The variable that its value or condition is, if it is one.</param>
/// <param name="Constant">1 if its value or condition is the constant true, 2 if it is false.</param>
[Table] public readonly partial record struct SaidStatement(NodeKind Kind, Ref<SaidStatement>? In, int Role, Ref<SaidVariable>? Sets, Ref<SaidVariable>? Reads, int Constant);

[Fact(Combine.Sum)] public readonly partial record struct TimesSet(Ref<SaidVariable> Variable, long Number);

/// <summary>What is done for a variable that is assigned.</summary>
public enum Treatment
{
    /// <summary>It is set once: its name stands for the value.</summary>
    Name,

    /// <summary>It is set several times. It begins as zero and changes.</summary>
    Zeroed,

    /// <summary>A parameter that is set. It begins as what is given, and changes.</summary>
    Copied,
}

[Fact(Combine.Only)] public readonly partial record struct Treated(Ref<SaidVariable> Variable, Treatment As);

/// <summary>A variable that stands for true or false whatever is given.</summary>
[Fact(Combine.Only)] public readonly partial record struct AlwaysIs(Ref<SaidVariable> Variable, int Constant);

/// <summary>Which of the two the condition of a statement always is.</summary>
[Fact(Combine.Only)] public readonly partial record struct Certainly(Ref<SaidStatement> Statement, int Constant);

[Fact(Combine.Any)] public readonly partial record struct HasCertainty(Ref<SaidStatement> Statement);

/// <summary>Nothing after the statement is reached.</summary>
[Fact(Combine.Any)] public readonly partial record struct EndsBody(Ref<SaidStatement> Statement);

[Fact(Combine.Any)] public readonly partial record struct ListEnds(Ref<SaidStatement> Statement, int Role);

[Stage(Reads = [typeof(SaidVariable), typeof(SaidStatement), typeof(byte)], Rules = [typeof(FindingNames), typeof(FindingConstants), typeof(FindingEnds)])]
public static class StatementWorking
{
    [Rule]
    static Facts<TimesSet> Sets(Table<SaidStatement> all) => from one in all.Rows where one.Kind == NodeKind.Assign from variable in one.Sets select new TimesSet(variable, 1);
}

static class FindingNames
{
    [Rule]
    static Facts<Treated> Treatments(Table<SaidVariable> all) =>
        from one in all.Rows
        where one.TimesSet > 0
        select new Treated(one, one.IsParameter ? Treatment.Copied : one.TimesSet == 1 ? Treatment.Name : Treatment.Zeroed);
}

[Repeat(BoundedBy = "how long chains of names for names are")]
static class FindingConstants
{
    [Rule]
    static Facts<AlwaysIs> Constants(Table<SaidStatement> all, Table<Treated> treated) =>
        from one in all.Rows
        where one.Kind == NodeKind.Assign && one.Constant > 0
        from variable in one.Sets
        join how in treated.Rows on variable equals how.Variable
        where how.As == Treatment.Name
        select new AlwaysIs(variable, one.Constant);

    [Rule]
    static Facts<AlwaysIs> Names(Table<SaidStatement> all, Table<Treated> treated, Table<AlwaysIs> known) =>
        from one in all.Rows
        where one.Kind == NodeKind.Assign
        from variable in one.Sets
        join how in treated.Rows on variable equals how.Variable
        where how.As == Treatment.Name
        from read in one.Reads
        join always in known.Rows on read equals always.Variable
        select new AlwaysIs(variable, always.Constant);

    [Rule] static Facts<Certainly> Written(Table<SaidStatement> all) => from one in all.Rows where one.Kind == NodeKind.If && one.Constant > 0 select new Certainly(one, one.Constant);

    [Rule]
    static Facts<Certainly> Known(Table<SaidStatement> all, Table<AlwaysIs> known) =>
        from one in all.Rows
        where one.Kind == NodeKind.If
        from read in one.Reads
        join always in known.Rows on read equals always.Variable
        select new Certainly(one, always.Constant);

    [Rule] static Facts<HasCertainty> Which(Table<Certainly> all) => from one in all select new HasCertainty(one.Statement);
}

[Repeat(BoundedBy = "how deep statements are inside each other")]
static class FindingEnds
{
    [Rule]
    static Facts<EndsBody> Jumps(Table<SaidStatement> all) =>
        from one in all.Rows where one.Kind is NodeKind.Return or NodeKind.Break or NodeKind.Continue select new EndsBody(one);

    [Rule]
    static Facts<ListEnds> Lists(Table<SaidStatement> all, Table<EndsBody> ends) =>
        from one in all.Rows join end in ends.Rows on one equals end.Statement from outer in one.In select new ListEnds(outer, one.Role);

    [Rule]
    static Facts<EndsBody> Taken(Table<Certainly> decided, Table<ListEnds> lists) =>
        from one in decided join list in lists.Rows on one.Statement equals list.Statement where list.Role == one.Constant select new EndsBody(one.Statement);

    [Rule]
    static Facts<EndsBody> Both(Table<ListEnds> lists, Table<ListEnds> others) =>
        from one in lists
        where one.Role == 1 && one.Statement.Kind == NodeKind.If && !one.Statement.HasCertainty
        join other in others.Rows on one.Statement equals other.Statement
        where other.Role == 2
        select new EndsBody(one.Statement);
}

/// <summary>Says what to do for the statements of a row function.</summary>
[Pipeline(Inputs = [typeof(SaidVariable), typeof(SaidStatement), typeof(byte)], Stages = [typeof(StatementWorking)], Outputs = [typeof(Treated), typeof(EndsBody)])]
public static partial class StatementLowering;
