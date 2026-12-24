using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Classes that hold rules, stages and pipelines, as they are declared.

/// <summary>A class that holds rules, or has one inside it that does. They are in the order in which they are declared.</summary>
/// <param name="Number">Its number among all.</param>
/// <param name="Short">Its own name alone.</param>
/// <param name="In">The class that it is inside of.</param>
/// <param name="HasBound">Whether it says what bounds its rounds.</param>
[Table] public readonly partial record struct RuleHolder(int Number, Ref<Name> Short, Ref<RuleHolder>? In, bool IsRepeat, bool HasBound);

/// <summary>A rule in the class that holds it, in their order.</summary>
/// <param name="Rule">What was read of it, or null if that is no rule.</param>
[Table] public readonly partial record struct HeldRule(int Number, Ref<RuleHolder> In, Ref<Name> Short, Ref<Owner>? Rule);

/// <summary>Something that a rule puts in an order.</summary>
/// <param name="Number">Its number among all.</param>
[Table] public readonly partial record struct HeldOrder(int Number, Ref<HeldRule> Rule, Ref<Owner> Order);

/// <summary>A class that a pipeline names as a stage, or that is one.</summary>
/// <param name="IsStage">Whether it is one, of this project or a library.</param>
/// <param name="IsOwn">Whether it is one of this project. Of others is only known what they read and make.</param>
/// <param name="IsRead">Whether every table that it is given could be read.</param>
[Table] public readonly partial record struct StageClass(Ref<Name> Name, Ref<Name> Short, bool IsStage, bool IsOwn, bool IsRead);

/// <summary>A table that a stage is given.</summary>
[Table] public readonly partial record struct StageGiven(Ref<StageClass> Stage, Ref<Declared> Table);

/// <summary>A class that a stage names for its rules, and itself as the last one.</summary>
[Table] public readonly partial record struct StageHolder(Ref<StageClass> Stage, Ref<RuleHolder> Holder, int Place);

/// <summary>A table that rules of a library's stage read, or a fact that they make.</summary>
[Table] public readonly partial record struct LibraryUse(Ref<StageClass> Stage, Ref<Declared> Table, bool IsMade);

/// <summary>A rule of a library's stage that writes bytes.</summary>
[Table] public readonly partial record struct LibraryBytes(Ref<StageClass> Stage, Ref<Name> Short);

/// <param name="IsFit">Whether it is a static class of its own without type parameters.</param>
/// <param name="IsRead">Whether every table that it names could be read.</param>
[Table] public readonly partial record struct PipelineClass(int Number, Ref<Name> Short, bool IsFit, bool IsRead);

[Table] public readonly partial record struct PipelineInput(Ref<PipelineClass> Pipeline, Ref<Declared> Table, Ref<Name> Short, int Place);

[Table] public readonly partial record struct PipelineStage(Ref<PipelineClass> Pipeline, Ref<StageClass> Stage, int Place);

[Table] public readonly partial record struct PipelineOutput(Ref<PipelineClass> Pipeline, Ref<Declared> Table, Ref<Name> Short, int Place);

// What becomes of them.

[Fact(Combine.Min)] public readonly partial record struct FirstHeld(Ref<RuleHolder> Holder, Ref<HeldRule> Rule);

/// <summary>That a class has a rule that is none, so that nothing else is said of the class.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasUnread(Ref<RuleHolder> Holder);

/// <summary>What is wrong with a class that holds rules. See <see cref="Fault"/>.</summary>
[Fact(Combine.Any)] public readonly partial record struct HolderFault(Ref<RuleHolder> Holder, FaultSite Site, int At, FaultKind Kind, Ref<Name>? One, Ref<Name>? Other);

/// <summary>That a class has a rule that cannot be used, so that none of them is.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBrokenHolder(Ref<RuleHolder> Holder);

/// <summary>What a class is inside of, itself too.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsWithin(Ref<RuleHolder> Holder, Ref<RuleHolder> Outer);

/// <summary>The classes whose rules a stage has, and where it named them first.</summary>
[Fact(Combine.Min)] public readonly partial record struct HoldsAt(Ref<StageClass> Stage, Ref<RuleHolder> Holder, int Place);

/// <summary>A rule of a stage, and the step that it is part of. A repeat is one step, called by its first rule.</summary>
[Fact(Combine.Any)] public readonly partial record struct RuleInStage(Ref<StageClass> Stage, Ref<HeldRule> Step, Ref<HeldRule> Rule);

[Fact(Combine.Any)] public readonly partial record struct StepReads(Ref<StageClass> Stage, Ref<HeldRule> Step, Ref<Declared> Table);

[Fact(Combine.Any)] public readonly partial record struct StepMakes(Ref<StageClass> Stage, Ref<HeldRule> Step, Ref<Declared> Fact);

/// <summary>That a step of a stage must wait for another one, itself or through others.</summary>
[Fact(Combine.Any)] public readonly partial record struct WaitsFor(Ref<StageClass> Stage, Ref<HeldRule> Step, Ref<HeldRule> Other);

/// <summary>For how many steps one must wait. In this order everything that a step reads is finished.</summary>
[Fact(Combine.Sum)] public readonly partial record struct StepAfter(Ref<StageClass> Stage, Ref<HeldRule> Step, int Steps);

/// <summary>The same, and none where it waits for none.</summary>
[Fact(Combine.Max)] public readonly partial record struct StepWaits(Ref<StageClass> Stage, Ref<HeldRule> Step, int Steps);

/// <summary>The place of a step among those of its stage: after those that it waits for fewer steps than, and else where its class was named.</summary>
[Fact(Combine.Only)] public readonly partial record struct StagePlace(Ref<StageClass> Stage, Ref<HeldRule> Step, int Place);

[Fact(Combine.Any)] public readonly partial record struct IsLooping(Ref<StageClass> Stage, Ref<HeldRule> Step);

[Fact(Combine.Min)] public readonly partial record struct FirstLoop(Ref<StageClass> Stage, Ref<HeldRule> Step);

[Fact(Combine.Min)] public readonly partial record struct FirstStepMaking(Ref<StageClass> Stage, Ref<Declared> Fact, Ref<HeldRule> Step);

/// <summary>What is wrong with a stage, said of one of its rules.</summary>
[Fact(Combine.Any)] public readonly partial record struct StageFault(Ref<StageClass> Stage, Ref<HeldRule> At, FaultKind Kind, Ref<Name> One, Ref<Name>? Other);

/// <summary>That a stage cannot be used.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBrokenStage(Ref<StageClass> Stage);

/// <summary>What a stage is given and does not make itself, and what it makes.</summary>
[Fact(Combine.Union)] public readonly partial record struct GivenTo(Ref<StageClass> Stage, Ref<Declared> Table);

[Fact(Combine.Union)] public readonly partial record struct MadeIn(Ref<StageClass> Stage, Ref<Declared> Fact);

/// <summary>A table that some rule of a stage reads.</summary>
[Fact(Combine.Union)] public readonly partial record struct ReadIn(Ref<StageClass> Stage, Ref<Declared> Table);

[Fact(Combine.Union)] public readonly partial record struct IsInputOf(Ref<PipelineClass> Pipeline, Ref<Declared> Table);

/// <summary>What the stages of a pipeline up to one make.</summary>
[Fact(Combine.Union)] public readonly partial record struct MadeBefore(Ref<PipelineStage> Stage, Ref<Declared> Fact);

[Fact(Combine.Union)] public readonly partial record struct MadeByAny(Ref<PipelineClass> Pipeline, Ref<Declared> Fact);

[Fact(Combine.Any)] public readonly partial record struct IsBrokenPipeline(Ref<PipelineClass> Pipeline);

/// <summary>
/// Why a pipeline is not generated. The causes are in the order in which one of them leads to others, and the first is kept: how early it comes, the
/// site and the number there, in one number.
/// </summary>
[Fact(Combine.Min)] public readonly partial record struct FirstCause(Ref<PipelineClass> Pipeline, long Cause);

/// <summary>Something that a pipeline gives out by a name.</summary>
[Fact(Combine.Any)] public readonly partial record struct GivesOut(Ref<PipelineClass> Pipeline, Ref<Name> Short, Ref<PipelineOutput>? Fact, Ref<HeldRule>? Rule, Ref<LibraryBytes>? Other);

/// <summary>
/// Puts rules into the stages that name them, in an order in which everything is finished before it is read, and looks at what stages and
/// pipelines are given. What cannot be used makes everything that uses it silent, so that a fault is said once.
/// </summary>
[Stage(
    Reads = [
        typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Owner), typeof(Together), typeof(Reading), typeof(GrowthFault), typeof(NeededAll), typeof(ChangingColumn), typeof(CanTie), typeof(HeldOrder), typeof(RuleHolder),
        typeof(HeldRule), typeof(StageClass), typeof(StageGiven), typeof(StageHolder), typeof(LibraryUse), typeof(LibraryBytes), typeof(PipelineClass), typeof(PipelineInput), typeof(PipelineStage), typeof(PipelineOutput)],
    Rules = [typeof(Outward), typeof(WaitingFor)])]
public static class Assembling
{
    // Classes with rules.

    [Rule] static Facts<StepWaits> Waiting(Table<RuleInStage> all) => from one in all select new StepWaits(one.Stage, one.Step, 0);

    [Rule] static Facts<StepWaits> Waited(Table<StepAfter> all) => from one in all select new StepWaits(one.Stage, one.Step, one.Steps);

    [Rule]
    static Facts<StagePlace> Placing(Table<StepWaits> all, Table<HoldsAt> holds) =>
        from one in (
            from step in all
            join at in holds on new { step.Stage, Holder = step.Step.In } equals new { at.Stage, at.Holder }
            orderby step.Stage, step.Steps, at.Place, step.Step
            select step).Number()
        select new StagePlace(one.Row.Stage, one.Row.Step, one.Position);

    [Rule] static Facts<FirstHeld> FirstRules(Table<HeldRule> rules) => from rule in rules.Rows select new FirstHeld(rule.In, rule);

    [Rule] static Facts<HasUnread> Unread(Table<HeldRule> rules) => from rule in rules.Rows where rule.Rule is null select new HasUnread(rule.In);

    [Rule]
    static Facts<HasUnread> NamedTwice(Table<HeldRule> rules, Table<HeldRule> others) =>
        from rule in rules.Rows join other in others.Rows on new { rule.In, rule.Short } equals new { other.In, other.Short } where other != rule select new HasUnread(rule.In);

    [Rule] static Facts<HasUnread> WithTie(Table<HeldOrder> orders) => from order in orders where order.Order.CanTie select new HasUnread(order.Rule.In);

    [Rule] static Facts<HolderFault> Ties(Table<HeldOrder> orders) => from order in orders where order.Order.CanTie select new HolderFault(order.Rule.In, FaultSite.Order, order.Number, FaultKind.Tie, null, null);

    [Rule]
    static Facts<HolderFault> TwoRules(Table<HeldRule> rules, Table<HeldRule> others) =>
        from rule in rules.Rows
        join other in others.Rows on new { rule.In, rule.Short } equals new { other.In, other.Short }
        where other.Number < rule.Number
        select new HolderFault(rule.In, FaultSite.Rule, rule.Number, FaultKind.TwoRules, rule.In.Short, rule.Short);

    static bool IsRead(Ref<RuleHolder> holder) => holder.IsRepeat && !holder.HasUnread;

    [Rule] static Facts<HolderFault> WithoutBound(Table<RuleHolder> holders) => from holder in holders.Rows where IsRead(holder) && !holder.HasBound select new HolderFault(holder, FaultSite.Repeat, holder.Number, FaultKind.NoBound, null, null);

    [Rule]
    static Facts<HolderFault> InsideOther(Table<IsWithin> all) =>
        from one in all where one.Holder != one.Outer && one.Outer.IsRepeat && IsRead(one.Holder) select new HolderFault(one.Holder, FaultSite.Repeat, one.Holder.Number, FaultKind.InsideRepeat, one.Outer.Short, null);

    static FaultKind KindOf(GrowthProblem problem) => problem switch
    {
        GrowthProblem.RowWithoutPlace => FaultKind.RowWithoutPlace,
        GrowthProblem.ConditionMayStop => FaultKind.ConditionMayStop,
        GrowthProblem.KeyMayChange => FaultKind.KeyMayChange,
        GrowthProblem.UnknownSetOfUnfinished => FaultKind.UnknownSet,
        GrowthProblem.NeedsAll => FaultKind.NeedsAll,
        GrowthProblem.WritesBytes => FaultKind.WritesBytes,
        GrowthProblem.IsTotal => FaultKind.IsTotal,
        GrowthProblem.ComparesPlaces => FaultKind.ComparesPlaces,
        GrowthProblem.KeyWithoutCeiling => FaultKind.KeyWithoutCeiling,
        GrowthProblem.KeyWithoutFloor => FaultKind.KeyWithoutFloor,
        GrowthProblem.KeyWithoutEither => FaultKind.KeyWithoutEither,
        _ => FaultKind.ColumnMayChange,
    };

    static Ref<Declared>? MadeBy(Ref<Owner> rule) => rule.Root.Second is { } output && output.Kind == NodeKind.Emit ? output.Declared : null;

    static Ref<Name>? ColumnOf(Ref<Owner> rule) => MadeBy(rule) is { } fact && rule.ChangingColumn is { } column && fact.Columns.At(column) is { } field ? field.Name : null;

    [Rule]
    static Facts<HolderFault> Grown(Table<GrowthFault> faults, Table<HeldRule> rules) =>
        from fault in faults
        join rule in rules.Rows on (Ref<Owner>?)fault.Rule equals rule.Rule
        where IsRead(rule.In) && fault.Problem != GrowthProblem.NeedsAll
        select new HolderFault(
            rule.In, FaultSite.Rule, rule.Number, KindOf(fault.Problem), fault.Problem == GrowthProblem.ColumnMayChange ? ColumnOf(fault.Rule) : MadeBy(fault.Rule) is { } made ? made.Name : null,
            MadeBy(fault.Rule) is { } fact ? fact.Name : null);

    [Rule]
    static Facts<HolderFault> GrownForAll(Table<GrowthFault> faults, Table<NeededAll> needed, Table<HeldRule> rules) =>
        from fault in faults
        where fault.Problem == GrowthProblem.NeedsAll
        join one in needed on fault.Rule equals one.Rule
        join rule in rules.Rows on (Ref<Owner>?)fault.Rule equals rule.Rule
        where IsRead(rule.In)
        select new HolderFault(rule.In, FaultSite.Rule, rule.Number, FaultKind.NeedsAll, one.Declared.Name, null);

    [Rule] static Facts<Fault> OfHolders(Table<HolderFault> all) => from one in all select new Fault(one.Site, one.At, one.Kind, one.One, one.Other, null);

    [Rule] static Facts<IsBrokenHolder> WithUnread(Table<HasUnread> all) => from one in all select new IsBrokenHolder(one.Holder);

    [Rule] static Facts<IsBrokenHolder> WithFault(Table<HolderFault> all) => from one in all select new IsBrokenHolder(one.Holder);

    // Stages.

    [Rule]
    static Facts<HoldsAt> Named(Table<StageHolder> named, Table<IsWithin> within) => from one in named join inner in within on one.Holder equals inner.Outer select new HoldsAt(one.Stage, inner.Holder, one.Place);

    [Rule]
    static Facts<RuleInStage> InStages(Table<HoldsAt> all, Table<HeldRule> rules) =>
        from one in all
        where !one.Holder.IsBrokenHolder
        join rule in rules.Rows on one.Holder equals rule.In
        from step in one.Holder.IsRepeat ? one.Holder.FirstHeld : rule
        select new RuleInStage(one.Stage, step, rule);

    [Rule]
    static Facts<StepReads> Reads(Table<RuleInStage> all, Table<Reading> readings) =>
        from one in all from rule in one.Rule.Rule join reading in readings on rule equals reading.Owner select new StepReads(one.Stage, one.Step, reading.Declared);

    [Rule] static Facts<StepMakes> Makes(Table<RuleInStage> all) => from one in all from rule in one.Rule.Rule from fact in MadeBy(rule) select new StepMakes(one.Stage, one.Step, fact);

    [Rule] static Facts<GivenTo> Given(Table<StageGiven> all) => from one in all select new GivenTo(one.Stage, one.Table);

    [Rule] static Facts<MadeIn> MadeHere(Table<StepMakes> all) => from one in all select new MadeIn(one.Stage, one.Fact);

    [Rule] static Facts<MadeIn> MadeInLibrary(Table<LibraryUse> all) => from one in all where one.IsMade select new MadeIn(one.Stage, one.Table);

    [Rule] static Facts<ReadIn> ReadHere(Table<StepReads> all) => from one in all select new ReadIn(one.Stage, one.Table);

    [Rule] static Facts<ReadIn> ReadInLibrary(Table<LibraryUse> all) => from one in all where !one.IsMade select new ReadIn(one.Stage, one.Table);

    [Rule] static Facts<StepAfter> After(Table<WaitsFor> all) => from one in all group one by new { one.Stage, one.Step } into others select new StepAfter(others.Key.Stage, others.Key.Step, others.Count());

    [Rule] static Facts<FirstLoop> Loops(Table<WaitsFor> all) => from one in all where one.Step == one.Other select new FirstLoop(one.Stage, one.Step);

    [Rule] static Facts<FirstStepMaking> Makers(Table<StepMakes> all) => from one in all where one.Fact.Nesting > 0 select new FirstStepMaking(one.Stage, one.Fact, one.Step);

    [Rule]
    static Facts<StageFault> NotGiven(Table<RuleInStage> all, Table<Reading> readings) =>
        from one in all
        from rule in one.Rule.Rule
        join reading in readings on rule equals reading.Owner
        where !one.Stage.GivenTo.Contains(reading.Declared) && !one.Stage.MadeIn.Contains(reading.Declared)
        select new StageFault(one.Stage, one.Rule, FaultKind.NotGiven, reading.Declared.Name, one.Stage.Short);

    // A stage that makes a fact which an earlier one of its pipeline makes too would read the rows of both, so it says that it reads them.
    [Rule]
    static Facts<StageFault> ReadFromEarlier(Table<PipelineStage> all, Table<PipelineStage> others, Table<MadeIn> made, Table<RuleInStage> inStages, Table<Reading> readings) =>
        from one in all.Rows
        join other in others on one.Pipeline equals other.Pipeline
        where other.Place < one.Place
        join fact in made on other.Stage equals fact.Stage
        where !one.Stage.GivenTo.Contains(fact.Fact) && one.Stage.MadeIn.Contains(fact.Fact)
        join held in inStages on one.Stage equals held.Stage
        from rule in held.Rule.Rule
        join reading in readings on new { Owner = rule, Declared = fact.Fact } equals new { reading.Owner, reading.Declared }
        select new StageFault(one.Stage, held.Rule, FaultKind.NotGiven, fact.Fact.Name, one.Stage.Short);

    [Rule]
    static Facts<StageFault> MadeTwice(Table<RuleInStage> all, Table<FirstStepMaking> firsts) =>
        from one in all
        from rule in one.Rule.Rule
        from fact in MadeBy(rule)
        join first in firsts on new { one.Stage, Fact = fact } equals new { first.Stage, first.Fact }
        where first.Step != one.Step
        select new StageFault(one.Stage, one.Rule, FaultKind.MadeTwice, fact.Name, null);

    [Rule] static Facts<StageFault> InLoops(Table<FirstLoop> all) => from one in all select new StageFault(one.Stage, one.Step, FaultKind.Loops, one.Step.Short, null);

    [Rule] static Facts<Fault> OfStages(Table<StageFault> all) => from one in all select new Fault(FaultSite.Rule, one.At.Number, one.Kind, one.One, one.Other, null);

    [Rule] static Facts<IsBrokenStage> FaultyStages(Table<StageFault> all) => from one in all select new IsBrokenStage(one.Stage);

    [Rule] static Facts<IsBrokenStage> WithBroken(Table<HoldsAt> all) => from one in all where one.Holder.IsBrokenHolder select new IsBrokenStage(one.Stage);

    [Rule] static Facts<IsBrokenStage> GivenUnread(Table<StageClass> all) => from one in all.Rows where !one.IsRead select new IsBrokenStage(one);

    // Pipelines.

    [Rule] static Facts<IsBrokenPipeline> Misshapen(Table<PipelineClass> all) => from one in all.Rows where !one.IsFit || !one.IsRead select new IsBrokenPipeline(one);

    [Rule] static Facts<IsBrokenPipeline> WithBrokenStage(Table<PipelineStage> all) => from one in all where one.Stage.IsBrokenStage select new IsBrokenPipeline(one.Pipeline);

    [Rule] static Facts<Fault> NoClass(Table<PipelineClass> all) => from one in all.Rows where !one.IsFit select new Fault(FaultSite.Pipeline, one.Number, FaultKind.Misshapen, one.Short, null, null);

    static long CauseAt(int rank, FaultSite site, int at) => ((long)rank << 40) | ((long)site << 32) | (long)at;

    [Rule]
    static Facts<FirstCause> ByUnreadRule(Table<PipelineStage> all, Table<HoldsAt> holds, Table<HeldRule> rules) =>
        from one in all
        join held in holds on one.Stage equals held.Stage
        join rule in rules.Rows on held.Holder equals rule.In
        where rule.Rule is null
        select new FirstCause(one.Pipeline, CauseAt(0, FaultSite.Rule, rule.Number));

    [Rule]
    static Facts<FirstCause> ByUnreadStage(Table<PipelineStage> all) => from one in all where !one.Stage.IsRead select new FirstCause(one.Pipeline, CauseAt(1, FaultSite.Pipeline, one.Pipeline.Number));

    [Rule] static Facts<FirstCause> ByUnreadTable(Table<PipelineClass> all) => from one in all.Rows where !one.IsRead select new FirstCause(one, CauseAt(1, FaultSite.Pipeline, one.Number));

    [Rule]
    static Facts<FirstCause> ByHolder(Table<PipelineStage> all, Table<HoldsAt> holds, Table<HolderFault> faults) =>
        from one in all
        join held in holds on one.Stage equals held.Stage
        join fault in faults on held.Holder equals fault.Holder
        select new FirstCause(one.Pipeline, CauseAt(2, fault.Site, fault.At));

    [Rule]
    static Facts<FirstCause> ByStage(Table<PipelineStage> all, Table<StageFault> faults) =>
        from one in all join fault in faults on one.Stage equals fault.Stage select new FirstCause(one.Pipeline, CauseAt(3, FaultSite.Rule, fault.At.Number));

    [Rule]
    static Facts<FirstCause> ByItself(Table<Fault> faults, Table<PipelineClass> all) =>
        from fault in faults
        where fault.Site == FaultSite.Pipeline
        join one in all.Rows on fault.At equals one.Number
        select new FirstCause(one, CauseAt(4, FaultSite.Pipeline, fault.At));

    [Rule] static Facts<IsInputOf> InputsOf(Table<PipelineInput> all) => from one in all select new IsInputOf(one.Pipeline, one.Table);

    [Rule]
    static Facts<Fault> InputsAreFacts(Table<PipelineInput> all) =>
        from one in all where !one.Pipeline.IsBrokenPipeline && one.Table.IsFact select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.InputIsFact, one.Short, null, null);

    /// <summary>The table whose rows a value of a type refers to.</summary>
    static Ref<Declared>? TableOf(Ref<Typed> type) => type.Declared is { } table ? table : type.Of is { } inside ? inside.Declared : null;

    [Rule]
    static Facts<Fault> InputsReferToOthers(Table<PipelineInput> all) =>
        from one in all
        where !one.Pipeline.IsBrokenPipeline
        from column in one.Table.Columns.Rows
        from table in TableOf(column.Type)
        where !one.Pipeline.IsInputOf.Contains(table)
        select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.InputRefersToOther, one.Table.Name, column.Name, table.Name);

    [Rule] static Facts<Fault> NoStages(Table<PipelineStage> all) => from one in all where !one.Pipeline.IsBrokenPipeline && !one.Stage.IsStage select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.NotAStage, one.Stage.Short, null, null);

    [Rule]
    static Facts<Fault> StagesTwice(Table<PipelineStage> all, Table<PipelineStage> others) =>
        from one in all
        where !one.Pipeline.IsBrokenPipeline
        join other in others on new { one.Pipeline, one.Stage } equals new { other.Pipeline, other.Stage }
        where other.Place < one.Place
        select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.StageTwice, one.Stage.Name, null, null);

    [Rule]
    static Facts<MadeBefore> Before(Table<PipelineStage> all, Table<PipelineStage> others, Table<MadeIn> made) =>
        from one in all.Rows
        join other in others on one.Pipeline equals other.Pipeline
        where other.Place <= one.Place
        join fact in made on other.Stage equals fact.Stage
        select new MadeBefore(one, fact.Fact);

    [Rule] static Facts<MadeByAny> ByAny(Table<PipelineStage> all, Table<MadeIn> made) => from one in all join fact in made on one.Stage equals fact.Stage select new MadeByAny(one.Pipeline, fact.Fact);

    [Rule]
    static Facts<Fault> ReadUnknown(Table<PipelineStage> all, Table<GivenTo> given) =>
        from one in all.Rows
        where !one.Pipeline.IsBrokenPipeline
        join read in given on one.Stage equals read.Stage
        where !one.Pipeline.IsInputOf.Contains(read.Table) && !one.MadeBefore.Contains(read.Table)
        select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.ReadsUnknown, one.Stage.Name, read.Table.Name, null);

    [Rule]
    static Facts<Fault> StillMade(Table<PipelineStage> all, Table<PipelineStage> others, Table<ReadIn> reads) =>
        from one in all.Rows
        where !one.Pipeline.IsBrokenPipeline
        join later in others on one.Pipeline equals later.Pipeline
        where later.Place > one.Place
        join read in reads on one.Stage equals read.Stage
        where later.Stage.MadeIn.Contains(read.Table)
        select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.MadeLater, one.Stage.Name, read.Table.Name, later.Stage.Name);

    [Rule]
    static Facts<Fault> InSeveral(Table<PipelineStage> all, Table<PipelineStage> others, Table<MadeIn> made) =>
        from one in all
        where !one.Pipeline.IsBrokenPipeline
        join later in others on one.Pipeline equals later.Pipeline
        where later.Place > one.Place
        join fact in made on one.Stage equals fact.Stage
        where fact.Fact.Nesting > 0 && later.Stage.MadeIn.Contains(fact.Fact)
        select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.MadeInSeveral, fact.Fact.Name, null, null);

    [Rule]
    static Facts<Fault> NoneMakes(Table<PipelineOutput> all) =>
        from one in all where !one.Pipeline.IsBrokenPipeline && !one.Pipeline.MadeByAny.Contains(one.Table) select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.NoStageMakes, one.Table.Name, null, null);

    [Rule] static Facts<GivesOut> GivesFacts(Table<PipelineOutput> all) => from one in all.Rows select new GivesOut(one.Pipeline, one.Short, one, null, null);

    static bool WritesBytes(Ref<HeldRule> rule) => rule.Rule is { } read && read.Root.Second is { } output && output.Kind == NodeKind.WriteBytes;

    [Rule]
    static Facts<GivesOut> GivesBytes(Table<PipelineStage> all, Table<RuleInStage> rules) =>
        from one in all join rule in rules on one.Stage equals rule.Stage where WritesBytes(rule.Rule) select new GivesOut(one.Pipeline, rule.Rule.Short, null, rule.Rule, null);

    [Rule] static Facts<GivesOut> GivesOthers(Table<PipelineStage> all, Table<LibraryBytes> bytes) => from one in all join rule in bytes.Rows on one.Stage equals rule.Stage select new GivesOut(one.Pipeline, rule.Short, null, null, rule);

    [Rule]
    static Facts<Fault> OutputsTwice(Table<GivesOut> all, Table<GivesOut> others) =>
        from one in all
        where !one.Pipeline.IsBrokenPipeline
        join other in others on new { one.Pipeline, one.Short } equals new { other.Pipeline, other.Short }
        where one.Fact != other.Fact || one.Rule != other.Rule || one.Other != other.Other
        select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.TwoOutputs, one.Short, null, null);

    [Rule]
    static Facts<Fault> InputsTwice(Table<PipelineInput> all, Table<PipelineInput> others) =>
        from one in all
        where !one.Pipeline.IsBrokenPipeline
        join other in others on new { one.Pipeline, one.Short } equals new { other.Pipeline, other.Short }
        where other.Place < one.Place
        select new Fault(FaultSite.Pipeline, one.Pipeline.Number, FaultKind.TwoInputs, one.Short, null, null);
}

[Repeat(BoundedBy = "how deep classes are inside each other")]
static class Outward
{
    [Rule] static Facts<IsWithin> Itself(Table<RuleHolder> holders) => from holder in holders.Rows select new IsWithin(holder, holder);

    [Rule] static Facts<IsWithin> Further(Table<IsWithin> all) => from one in all from outer in one.Outer.In select new IsWithin(one.Holder, outer);
}

[Repeat(BoundedBy = "how many steps wait for each other in a row")]
static class WaitingFor
{
    [Rule]
    static Facts<WaitsFor> Directly(Table<StepReads> reads, Table<StepMakes> made) =>
        from read in reads join one in made on new { read.Stage, read.Table } equals new { one.Stage, Table = one.Fact } where one.Step != read.Step || !read.Step.In.IsRepeat select new WaitsFor(read.Stage, read.Step, one.Step);

    [Rule]
    static Facts<WaitsFor> Further(Table<WaitsFor> all, Table<WaitsFor> others) =>
        from one in all join other in others on new { one.Stage, Step = one.Other } equals new { other.Stage, other.Step } select new WaitsFor(one.Stage, one.Step, other.Other);
}
