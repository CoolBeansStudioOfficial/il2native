namespace Canopy.Compiler.Rules;

// Which methods of a program are written once more for a browser, which converts some numbers otherwise than .NET does: see
// <c>Canopy.Cpu.Casts</c>. A method that does, in itself or in one that it calls, has a copy, and so does all that a copy calls, so that no
// copy has to reach into the class that it was written in. What a copy names that only its class sees goes with it.

/// <summary>A method, or a type that only its class sees.</summary>
[Table] public readonly partial record struct CopyMember(int Number);

/// <summary>A conversion that a method makes, which the C# compiler does not make itself.</summary>
/// <param name="IsCast">Whether it is written as a cast.</param>
[Table] public readonly partial record struct CopyConversion(Ref<CopyMember> Method, bool IsCast, bool IsFromLong, bool IsFromFraction, bool IsToSingle, bool IsToWhole);

[Table] public readonly partial record struct CopyCall(Ref<CopyMember> From, Ref<CopyMember> To);

/// <summary>That a method calls one of a library that has a copy of it.</summary>
[Table] public readonly partial record struct CallsLibraryCopy(Ref<CopyMember> Method);

/// <summary>That a method or a type names a type that only its class sees.</summary>
[Table] public readonly partial record struct CopyMention(Ref<CopyMember> From, Ref<CopyMember> Type);

/// <summary>A method that gives another result in a browser, so that scalar calls its copy there.</summary>
[Fact(Combine.Any)] public readonly partial record struct ConvertsOtherwise(Ref<CopyMember> Method);

/// <summary>A method that is written once more.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsWrittenAgain(Ref<CopyMember> Method);

/// <summary>A type that goes with the copies.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTakenAlong(Ref<CopyMember> Type);

[Repeat(BoundedBy = "how long a chain of calls is")]
static class Differences
{
    // A long becomes a float, written or not; or a cast takes a number with a fraction to a whole one.
    [Rule]
    static Facts<ConvertsOtherwise> Itself(Table<CopyConversion> all) =>
        from one in all.Rows where (one.IsFromLong && one.IsToSingle) || (one.IsCast && one.IsFromFraction && one.IsToWhole) select new ConvertsOtherwise(one.Method);

    [Rule] static Facts<ConvertsOtherwise> OfLibraries(Table<CallsLibraryCopy> all) => from one in all.Rows select new ConvertsOtherwise(one.Method);

    [Rule] static Facts<ConvertsOtherwise> Callers(Table<ConvertsOtherwise> all, Table<CopyCall> calls) => from one in all join call in calls.Rows on one.Method equals call.To select new ConvertsOtherwise(call.From);
}

[Repeat(BoundedBy = "how long a chain of calls is")]
static class Recopying
{
    [Rule] static Facts<IsWrittenAgain> First(Table<ConvertsOtherwise> all) => from one in all select new IsWrittenAgain(one.Method);

    [Rule] static Facts<IsWrittenAgain> Called(Table<IsWrittenAgain> all, Table<CopyCall> calls) => from one in all join call in calls.Rows on one.Method equals call.From select new IsWrittenAgain(call.To);
}

[Repeat(BoundedBy = "how deep types are inside each other")]
static class TakenAlong
{
    [Rule]
    static Facts<IsTakenAlong> OfCopies(Table<IsWrittenAgain> all, Table<CopyMention> mentions) => from one in all join said in mentions.Rows on one.Method equals said.From select new IsTakenAlong(said.Type);

    [Rule]
    static Facts<IsTakenAlong> OfTypes(Table<IsTakenAlong> all, Table<CopyMention> mentions) => from one in all join said in mentions.Rows on one.Type equals said.From select new IsTakenAlong(said.Type);
}

[Pipeline(
    Inputs = [typeof(CopyMember), typeof(CopyConversion), typeof(CopyCall), typeof(CallsLibraryCopy), typeof(CopyMention)],
    Stages = [typeof(FindingDifferences), typeof(FindingCopies)],
    Outputs = [typeof(ConvertsOtherwise), typeof(IsWrittenAgain), typeof(IsTakenAlong)])]
public static partial class CopyFinding;

[Stage(Reads = [typeof(CopyConversion), typeof(CopyCall), typeof(CallsLibraryCopy)], Rules = [typeof(Differences)])]
public static class FindingDifferences;

[Stage(Reads = [typeof(ConvertsOtherwise), typeof(CopyCall), typeof(CopyMention)], Rules = [typeof(Recopying), typeof(TakenAlong)])]
public static class FindingCopies;
