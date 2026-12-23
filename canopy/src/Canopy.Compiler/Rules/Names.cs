namespace Canopy.Compiler.Rules;

// What rules need of names: their last part, and themselves as part of an identifier.

/// <summary>Where the last dot of a name is.</summary>
[Fact(Combine.Max)] public readonly partial record struct LastDot(Ref<Name> Name, int At);

/// <summary>Where a name has a dot or an underscore, and one before its beginning. An identifier has something else there.</summary>
[Fact(Combine.Any)] public readonly partial record struct Break(Ref<Name> Name, int At);

[Fact(Combine.Only)] public readonly partial record struct BreakNumber(Ref<Break> Break, int Number);

/// <summary>Where the part of a name after a break ends, if there is another.</summary>
[Fact(Combine.Only)] public readonly partial record struct NextBreak(Ref<Break> Break, int At);

[Stage(Reads = [typeof(Name), typeof(byte)])]
public static class Naming
{
    const byte Dot = 46, Underscore = 95;

    [Rule]
    static Facts<LastDot> Dots(Table<Name> names) =>
        from name in names.Rows from letter in name.Text.Rows where letter.Value == Dot select new LastDot(name, name.Text.IndexOf(letter) ?? 0);

    [Rule]
    static Facts<Break> Breaks(Table<Name> names) =>
        from name in names.Rows
        from letter in name.Text.Rows
        where letter.Value is Dot or Underscore
        select new Break(name, name.Text.IndexOf(letter) ?? 0);

    [Rule] static Facts<Break> Beginnings(Table<Name> names) => from name in names.Rows select new Break(name, -1);

    [Rule]
    static Facts<BreakNumber> Number(Table<Break> breaks) =>
        from one in (from at in breaks.Rows orderby at select at).Number() select new BreakNumber(one.Row, one.Position);

    [Rule]
    static Facts<NextBreak> Follow(Table<Break> breaks) =>
        from one in breaks.Rows
        join next in breaks.Rows on new { one.Name, Number = (one.BreakNumber ?? 0) + 1 } equals new { next.Name, Number = next.BreakNumber ?? 0 }
        select new NextBreak(one, next.At);

    /// <summary>A name without its namespace and what else it is in.</summary>
    public static Write LastOf(Ref<Name> name) => Write.Bytes(name.Text.Part((name.LastDot ?? -1) + 1, name.Text.Count));

    /// <summary>What a break and the part after it are in an identifier. Different names give different identifiers.</summary>
    public static Write InIdentifier(Ref<Break> at) =>
        (at.At < 0 ? Write.Nothing : at.Name.Text.At(at.At) is { } letter && letter.Value == Underscore ? Write.Text("__") : Write.Text("_"))
        + Write.Bytes(at.Name.Text.Part(at.At + 1, (at.NextBreak ?? at.Name.Text.Count) - at.At - 1));
}
