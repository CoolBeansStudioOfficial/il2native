using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

// A step that looks rows up in a table goes over those of each value of its first key, which is the row of another table: where they begin, and
// how many there are. A set that is put in order has these from the start. Others, inputs above all, get them from the first step that looks.

/// <summary>A table that has, from whoever makes it, where the rows of each value of its first key begin.</summary>
[Fact(Combine.Union)] public readonly partial record struct HasRuns(Ref<Declared> Table, Ref<Partition> In);

/// <summary>The step that finds them for a table that does not: the first that looks rows up in it.</summary>
[Fact(Combine.Min)] public readonly partial record struct BegunAt(Ref<Partition> In, Ref<Declared> Table, int Step);

static class FirstSearches
{
    [Rule]
    static Facts<HasRuns> Runs(Table<AlsoCalled> names, Table<Declared> tables) =>
        from one in names.Rows
        where one.Name.As == Parameter.TableFirst
        join table in tables.Rows on one.Name.Of equals table.Number
        select new HasRuns(table, one.In);

    [Rule]
    static Facts<BegunAt> Alone(Table<SideRows> sides, Table<DividedRule> rules) =>
        from side in sides.Rows
        where side.IsSearched
        from table in side.From.Declared
        join one in rules.Rows on side.Rule equals one.Rule
        where !table.HasRuns.Contains(one.In)
        select new BegunAt(one.In, table, one.Step);

    [Rule]
    static Facts<BegunAt> Repeated(Table<SideRows> sides, Table<RepeatStep> repeats) =>
        from side in sides.Rows
        where side.IsSearched
        from table in side.From.Declared
        join repeat in repeats.Rows on side.Rule.In equals repeat.Rules
        where !table.HasRuns.Contains(repeat.In)
        select new BegunAt(repeat.In, table, repeat.Step);
}

[Stage(
    Reads = [typeof(AlsoCalled), typeof(SideRows), typeof(DividedRule), typeof(RepeatStep), typeof(Node), typeof(Owner), typeof(Declared), typeof(Partition)],
    Rules = [typeof(FirstSearches)])]
public static class FindingBegun;
