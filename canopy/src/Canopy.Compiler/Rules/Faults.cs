using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>What a fault is said of. The number beside it is that of a row in the table for it.</summary>
public enum FaultSite
{
    /// <summary>A rule: <see cref="HeldRule"/>.</summary>
    Rule,

    /// <summary>The attribute of a class that holds rules: <see cref="RuleHolder"/>.</summary>
    Repeat,

    /// <summary>What puts rows in an order: <see cref="HeldOrder"/>.</summary>
    Order,

    /// <summary>The attribute of a pipeline: <see cref="PipelineClass"/>.</summary>
    Pipeline,

    /// <summary>Where a type is used: <see cref="Rules.Symbol"/>.</summary>
    Type,

    /// <summary>A property: <see cref="SymbolColumn"/>.</summary>
    Column,

    /// <summary>Where a type is declared: <see cref="Rules.Symbol"/>.</summary>
    Symbol,

    /// <summary>What marks a type as a fact.</summary>
    Mark,
}

/// <summary>Everything that the build rejects by rules. Of several that are wrong with one thing, the first is said.</summary>
public enum FaultKind
{
    // Rules, and the repeats that hold them.
    TwoRules, Tie, NoBound, InsideRepeat, RowWithoutPlace, ConditionMayStop, KeyMayChange, UnknownSet, NeedsAll, WritesBytes, IsTotal, ComparesPlaces, ColumnMayChange, KeyWithoutCeiling, KeyWithoutFloor, KeyWithoutEither,

    // Stages.
    NotGiven, MadeTwice, Loops,

    // Pipelines.
    Misshapen, InputIsFact, InputRefersToOther, NotAStage, StageTwice, ReadsUnknown, MadeLater, MadeInSeveral, NoStageMakes, TwoOutputs, TwoInputs,

    // Types and tables. From WrongLimit on they are about what [Fact] says.
    NoSuchType, NotATable, StructShape, TableShape, OuterShape, HiddenTable, NoColumns, ColumnType, TableAndFact, NameOfColumn,
    WrongLimit, WrongNesting, NestingColumn, AllOfOther, OptionalValue, SumOfOther, MinOfOther, MaxOfOther, FloatKey,
}

/// <summary>Something that is wrong, and the names that a message about it has.</summary>
[Fact(Combine.Any)] public readonly partial record struct Fault(FaultSite Site, int At, FaultKind Kind, Ref<Name>? One, Ref<Name>? Other, Ref<Name>? Third);

/// <summary>What is said of a site. Faults are in the order of their kinds.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstFault(FaultSite Site, int At, Ref<Fault> Fault);

/// <summary>The number of the kind of problem that a fault is, and how many bytes its message has.</summary>
[Fact(Combine.Only)] public readonly partial record struct FaultNumber(Ref<Fault> Fault, int Number);

[Fact(Combine.Only)] public readonly partial record struct FaultSize(Ref<Fault> Fault, int Bytes);

/// <summary>Says what is wrong and what to do instead.</summary>
[Stage(Reads = [typeof(Fault), typeof(Name), typeof(byte)])]
public static class Faults
{
    static int NumberOf(FaultKind kind) => kind switch
    {
        FaultKind.NoSuchType or FaultKind.NotATable or FaultKind.StructShape or FaultKind.ColumnType => 2,
        FaultKind.Tie => 5,
        FaultKind.NotGiven => 10,
        FaultKind.Loops => 11,
        FaultKind.KeyWithoutCeiling or FaultKind.KeyWithoutFloor or FaultKind.KeyWithoutEither => 7,
        FaultKind.MadeTwice or FaultKind.RowWithoutPlace or FaultKind.ConditionMayStop or FaultKind.KeyMayChange or FaultKind.UnknownSet or FaultKind.NeedsAll or FaultKind.WritesBytes or FaultKind.IsTotal
            or FaultKind.ComparesPlaces or FaultKind.ColumnMayChange => 8,
        _ => 1,
    };

    [Rule] static Facts<FirstFault> First(Table<Fault> all) => from fault in all.Rows select new FirstFault(fault.Site, fault.At, fault);

    [Rule] static Facts<FaultNumber> Numbers(Table<FirstFault> all) => from one in all select new FaultNumber(one.Fault, NumberOf(one.Fault.Kind));

    [Rule] static Facts<FaultSize> Sizes(Table<FirstFault> all) => from one in all select new FaultSize(one.Fault, Message(one.Fault).Size);

    [Rule] static Bytes Messages(Table<FirstFault> all) => (from one in all orderby one.Site, one.At select one).WriteBytes(one => Message(one.Fault));

    static Write Text(Ref<Name>? name) => name is { } known ? Write.Bytes(known.Text) : Write.Nothing;

    /// <summary>A name without its namespace and containing types.</summary>
    static Write Last(Ref<Name>? name) => name is { } known ? Write.Bytes(known.Text.Part(AfterDots(known.Text), known.Text.Count)) : Write.Nothing;

    static int AfterDots(Range<byte> text)
    {
        var after = 0;
        for (var i = 0; i < 1024; i++)
        {
            if (text.At(i) is not { } letter) break;
            if (letter.Value == (byte)'.') after = i + 1;
        }

        return after;
    }

    static Write Message(Ref<Fault> fault) => fault.Kind < FaultKind.NotGiven ? OfRepeat(fault) : fault.Kind < FaultKind.Misshapen ? OfStage(fault) : fault.Kind < FaultKind.NoSuchType ? OfPipeline(fault) : fault.Kind < FaultKind.WrongLimit ? OfType(fault) : OfFact(fault);

    static Write OfRepeat(Ref<Fault> fault) => fault.Kind switch
    {
        FaultKind.TwoRules => Text(fault.One) + Write.Text(" has two rules named ") + Text(fault.Other) + Write.Text("."),
        FaultKind.Tie => Write.Text("Two rows could tie in this order. End the orderby with something that identifies a row, such as a reference to it (from row in table.Rows ... orderby ..., row)."),
        FaultKind.NoBound => Write.Text("A repeat names what bounds its rounds, such as \"call depth\"."),
        FaultKind.InsideRepeat => Write.Text("A repeat inside another would run after it, not in each of its rounds. Put its rules into ") + Text(fault.One) + Write.Text(", or declare it beside ") + Text(fault.One) + Write.Text("."),
        FaultKind.RowWithoutPlace => Write.Text(
            "A row of an unfinished fact has no fixed place yet. Use its columns instead of the row, or let the fact state how deep its rows may refer to each other, as in [Fact(Combine.Any, Nesting = 8)]."),
        FaultKind.ConditionMayStop => Write.Text("A condition may stop holding as the repeat goes on. Only a fact that was finished before the repeat can be tested for absence."),
        FaultKind.KeyMayChange => Write.Text("A key depends on an unfinished value, which may still change."),
        FaultKind.UnknownSet => Write.Text("A set that may become unknown contains every row, and the repeat has not finished making these."),
        FaultKind.NeedsAll => Write.Text("A total, an order or a tree needs every ") + Last(fault.One) + Write.Text(", and the repeat has not finished producing them."),
        FaultKind.WritesBytes => Write.Text("A rule in a repeat cannot write bytes, which would be written again each round."),
        FaultKind.IsTotal => Write.Text("A total changes with every round, so a fact combined by Sum cannot be produced inside a repeat."),
        FaultKind.ComparesPlaces => Last(fault.One) + Write.Text(" keeps the smallest or largest row of a table, and rows of an unfinished fact have no final place yet."),
        FaultKind.KeyWithoutCeiling => Write.Text("A key of ") + Last(fault.One)
            + Write.Text(" is computed from an unfinished fact and nothing keeps it from going up without end, so the repeat could make rows without end. Compare what it is computed from with a value that no round changes, as in where here.At < 100, or nest the fact with a limit."),
        FaultKind.KeyWithoutFloor => Write.Text("A key of ") + Last(fault.One)
            + Write.Text(" is computed from an unfinished fact and nothing keeps it from going below without end, so the repeat could make rows without end. Compare what it is computed from with a value that no round changes, as in where here.At > 0, or nest the fact with a limit."),
        FaultKind.KeyWithoutEither => Write.Text("A key of ") + Last(fault.One)
            + Write.Text(" is computed from an unfinished fact and nothing keeps it from going either way without end, as a product or a call may, so the repeat could make rows without end. Compare what it is computed from with a value that no round changes, as in where here.At >= 0 && here.At < 100, or nest the fact with a limit."),
        _ => Write.Text("The column ") + Text(fault.One) + Write.Text(" depends on an unfinished fact in a way that could change a ") + Last(fault.Other)
            + Write.Text(" already produced. Pass values on unchanged, or with Math.Min, Math.Max or Arithmetic.AddSaturating."),
    };

    static Write OfStage(Ref<Fault> fault) => fault.Kind switch
    {
        FaultKind.NotGiven => Write.Text("This reads ") + Text(fault.One) + Write.Text(", which the stage ") + Text(fault.Other) + Write.Text(" is not given. Add it to the stage's Reads if it should be."),
        FaultKind.MadeTwice => Write.Text("Rows refer to the rows of ") + Last(fault.One) + Write.Text(", so one repeat makes all of them. Move this rule into it."),
        _ => Text(fault.One) + Write.Text(" needs facts that depend on its own. Rules that depend on each other belong in one [Repeat] class."),
    };

    static Write OfPipeline(Ref<Fault> fault) => fault.Kind switch
    {
        FaultKind.Misshapen => Text(fault.One) + Write.Text(" must be a static partial class that is not inside another."),
        FaultKind.InputIsFact => Text(fault.One) + Write.Text(" is a fact, which only rules produce. An input is a [Table]."),
        FaultKind.InputRefersToOther => Text(fault.One) + Write.Text(".") + Text(fault.Other) + Write.Text(" refers to ") + Text(fault.Third) + Write.Text(", which is not among the inputs."),
        FaultKind.NotAStage => Text(fault.One) + Write.Text(" is not a stage. Mark it with [Stage], or use a stage of a Canopy library."),
        FaultKind.StageTwice => Write.Text("The stage ") + Text(fault.One) + Write.Text(" is listed twice."),
        FaultKind.ReadsUnknown => Write.Text("The stage ") + Text(fault.One) + Write.Text(" reads ") + Text(fault.Other) + Write.Text(", which is neither an input nor produced by an earlier stage."),
        FaultKind.MadeLater => Write.Text("The stage ") + Text(fault.One) + Write.Text(" reads ") + Text(fault.Other) + Write.Text(", and the later stage ") + Text(fault.Third) + Write.Text(" still produces it."),
        FaultKind.MadeInSeveral => Write.Text("Several stages produce ") + Last(fault.One) + Write.Text(". Rows refer to its rows, so one repeat makes all of them."),
        FaultKind.NoStageMakes => Write.Text("No stage produces the output ") + Text(fault.One) + Write.Text("."),
        FaultKind.TwoOutputs => Write.Text("Two outputs are named ") + Text(fault.One) + Write.Text("."),
        _ => Write.Text("Two inputs are named ") + Text(fault.One) + Write.Text("."),
    };

    static Write OfType(Ref<Fault> fault) => fault.Kind switch
    {
        FaultKind.NoSuchType => Write.Text("Rules have no ") + Text(fault.One) + Write.Text(". Use bool, integers of 8 to 64 bits, float, double, enums, positional record structs of these, Ref and Range."),
        FaultKind.NotATable => Text(fault.One) + Write.Text(" is not a table. Mark it with [Table] or [Fact]."),
        FaultKind.StructShape => Text(fault.One) + Write.Text(" must be a positional record struct of numbers, bools, enums and such structs."),
        FaultKind.TableShape => Text(fault.One) + Write.Text(" must be a readonly partial record struct without type parameters."),
        FaultKind.OuterShape => Text(fault.One) + Write.Text(" must be partial and have no type parameters, because it contains the table ") + Text(fault.Other) + Write.Text("."),
        FaultKind.HiddenTable => Text(fault.One) + Write.Text(" must be public or internal, so that Canopy can use it."),
        FaultKind.NoColumns => Text(fault.One) + Write.Text(" must list its columns after its name, as in ") + Text(fault.One) + Write.Text("(int Size), and have no other properties."),
        FaultKind.ColumnType => Write.Text("The column ") + Text(fault.One) + Write.Text(" cannot have this type. Only a Ref may be optional, and a set is a fact combined by Union."),
        FaultKind.TableAndFact => Text(fault.One) + Write.Text(" is either a table or a fact, not both."),
        _ => Text(fault.One) + Write.Text(" has a column with the name of the fact ") + Text(fault.Other) + Write.Text(", so ") + Text(fault.One) + Write.Text(".") + Text(fault.Other) + Write.Text(" would mean both."),
    };

    static Write OfFact(Ref<Fault> fault) => fault.Kind switch
    {
        FaultKind.WrongLimit => Write.Text("Only a fact combined by Union has a limit, and it is positive."),
        FaultKind.WrongNesting => Write.Text("A nesting is positive, and a fact combined by Union or Sum has none."),
        FaultKind.NestingColumn => Text(fault.One) + Write.Text(" states a nesting, so none of its columns can have that name."),
        FaultKind.AllOfOther => Write.Text("A fact combined by All needs a bool as its last column."),
        FaultKind.OptionalValue => Write.Text("The value ") + Text(fault.One) + Write.Text(" cannot be optional. Leave the fact out instead."),
        FaultKind.SumOfOther => Write.Text("A fact combined by Sum needs an integer as its last column. The total of floating-point values depends on their order."),
        FaultKind.MinOfOther => Write.Text("A fact combined by Min needs an integer, enum or Ref as its last column."),
        FaultKind.MaxOfOther => Write.Text("A fact combined by Max needs an integer, enum or Ref as its last column."),
        _ => Text(fault.One) + Write.Text(" cannot identify a fact, because floating-point equality is not identity."),
    };
}
