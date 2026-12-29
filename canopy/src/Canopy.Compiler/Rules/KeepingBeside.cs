using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Most joins need one column of the rows that they find, and not the rows. Then what is looked in has the value of that column beside each key in place of the number of the row, and finding a key
// reads the value as well, where it was two reads far from each other before. All kernels that look in it have to want the same.

/// <summary>A command that puts rows where their keys find them, in no order of its own.</summary>
/// <param name="Start">The column by which kernels know it.</param>
/// <param name="At">Its place among all commands. Those in a loop have that of the loop.</param>
[Table] public readonly partial record struct SaidLookup(int Start, int At);

/// <summary>A column that nothing changes any more once a command has made it.</summary>
/// <param name="From">The place of that command, or -1 for a column of the input.</param>
[Table] public readonly partial record struct SteadyColumn(int Column, int From);

/// <summary>That a step says which row was found.</summary>
[Fact(Combine.Only)] public readonly partial record struct FindsIn(Ref<Deed> Step, Ref<SaidLookup> In);

/// <summary>That a step only reads a column of a row that was found.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReadsFound(Ref<SaidLookup> In, int Column, Ref<Deed> Step);

/// <summary>That something else is done with a row that was found.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsesFound(Ref<SaidLookup> In);

[Fact(Combine.Min)] public readonly partial record struct LeastRead(Ref<SaidLookup> In, int Column);

[Fact(Combine.Max)] public readonly partial record struct MostRead(Ref<SaidLookup> In, int Column);

/// <summary>The column whose values are beside the keys.</summary>
[Fact(Combine.Only)] public readonly partial record struct KeepsBeside(Ref<SaidLookup> In, int Column);

/// <summary>That what a step reads is there already, in place of the row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBeside(Ref<Deed> Step);

[Stage(
    Reads = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(Body), typeof(Block), typeof(Effect), typeof(Holds), typeof(Listing), typeof(HasTurns), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded), typeof(Quantity), typeof(Stands), typeof(FirstSaid),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(SaidSetting), typeof(Setting),
        typeof(Deed), typeof(Takes), typeof(Given), typeof(SaidLookup), typeof(SteadyColumn)])]
public static class KeepingBeside
{
    [Rule]
    static Facts<FindsIn> Finds(Table<Deed> steps, Table<SaidLookup> lookups) =>
        from step in steps.Rows where step.Is.Do == Act.RowOf && step.Of.Body.Target == Target.Cpu join lookup in lookups.Rows on step.Is.A equals lookup.Start select new FindsIn(step, lookup);

    /// <summary>Whether a step reads a number of 32 bits at the row that is its first operand, which is what a slot has room for.</summary>
    static bool OnlyReads(Ref<Takes> operand) => operand.Place == 0 && operand.Of.Is.Do == Act.Load && operand.Of.Is.B == 0 && operand.Of.Is.Kind == Primitive.I32 && operand.Of.Is.From == Primitive.I32;

    [Rule]
    static Facts<ReadsFound> Reads(Table<Takes> operands) =>
        from operand in operands.Rows from lookup in operand.Is.FindsIn where OnlyReads(operand) select new ReadsFound(lookup, operand.Of.Is.A, operand.Of);

    [Rule] static Facts<UsesFound> Steps(Table<Takes> operands) => from operand in operands.Rows from lookup in operand.Is.FindsIn where !OnlyReads(operand) select new UsesFound(lookup);

    [Rule] static Facts<UsesFound> Effects(Table<Given> operands) => from operand in operands.Rows from lookup in operand.Is.FindsIn select new UsesFound(lookup);

    [Rule] static Facts<LeastRead> Least(Table<ReadsFound> all) => from one in all select new LeastRead(one.In, one.Column);

    [Rule] static Facts<MostRead> Most(Table<ReadsFound> all) => from one in all select new MostRead(one.In, one.Column);

    [Rule]
    static Facts<KeepsBeside> Keeps(Table<SaidLookup> lookups, Table<SteadyColumn> columns) =>
        from lookup in lookups.Rows
        where !lookup.UsesFound
        from least in lookup.LeastRead
        from most in lookup.MostRead
        where least == most
        join column in columns.Rows on least equals column.Column
        where column.From < lookup.At
        select new KeepsBeside(lookup, least);

    [Rule] static Facts<IsBeside> Beside(Table<ReadsFound> all) => from one in all where one.In.KeepsBeside is not null select new IsBeside(one.Step);
}
