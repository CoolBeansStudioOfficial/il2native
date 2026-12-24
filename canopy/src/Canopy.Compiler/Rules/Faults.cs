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
}

/// <summary>Everything that the build rejects by rules. Of several that are wrong with one thing, the first is said.</summary>
public enum FaultKind
{
    // Rules, and the repeats that hold them.
    TwoRules, Tie, NoBound, InsideRepeat, RowWithoutPlace, ConditionMayStop, KeyMayChange, UnknownSet, NeedsAll, WritesBytes, IsTotal, ComparesPlaces, ColumnMayChange,

    // Stages.
    NotGiven, MadeTwice, Loops,

    // Pipelines.
    Misshapen, InputIsFact, InputRefersToOther, NotAStage, StageTwice, ReadsUnknown, MadeLater, MadeInSeveral, NoStageMakes, TwoOutputs, TwoInputs,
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
        FaultKind.Tie => 5,
        FaultKind.NotGiven => 10,
        FaultKind.Loops => 11,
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

    static Write Message(Ref<Fault> fault) => fault.Kind < FaultKind.NotGiven ? OfRepeat(fault) : fault.Kind < FaultKind.Misshapen ? OfStage(fault) : OfPipeline(fault);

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
}
