namespace Canopy.Compiler.Rules;

// Every rule of a program is reported. One that was solved away is part of what reads its fact, itself or through other rules that were.

/// <summary>A rule of the program as it was written, the fact it makes, or -1, and whether the program that runs still has it.</summary>
[Table] public readonly partial record struct Told(int Made, bool IsKept);

/// <summary>That a rule reads a fact.</summary>
[Table] public readonly partial record struct ToldReads(Ref<Told> Rule, int Fact);

/// <summary>That what a rule that is gone made is read by another, itself or through rules that are gone.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReachesReader(Ref<Told> Gone, Ref<Told> Reader);

/// <summary>A rule that is gone, and one that is still there which took in what it did.</summary>
[Fact(Combine.Any)] public readonly partial record struct TakenInBy(Ref<Told> Gone, Ref<Told> Kept);

[Pipeline(Inputs = [typeof(Told), typeof(ToldReads)], Stages = [typeof(Absorbing)], Outputs = [typeof(TakenInBy)])]
public static partial class Absorptions;

[Stage(Reads = [typeof(Told), typeof(ToldReads)], Rules = [typeof(ReachingReaders)])]
public static class Absorbing
{
    [Rule]
    static Facts<TakenInBy> Kept(Table<ReachesReader> all) => from one in all where !one.Gone.IsKept && one.Reader.IsKept select new TakenInBy(one.Gone, one.Reader);
}

[Repeat(BoundedBy = "how many rules read each other in a row")]
static class ReachingReaders
{
    [Rule]
    static Facts<ReachesReader> Direct(Table<Told> rules, Table<ToldReads> reads) =>
        from read in reads.Rows join gone in rules.Rows on read.Fact equals gone.Made where !gone.IsKept select new ReachesReader(gone, read.Rule);

    [Rule]
    static Facts<ReachesReader> Through(Table<ReachesReader> all, Table<ToldReads> reads) =>
        from one in all where !one.Reader.IsKept && one.Reader.Made >= 0 join read in reads on one.Reader.Made equals read.Fact select new ReachesReader(one.Gone, read.Rule);
}
