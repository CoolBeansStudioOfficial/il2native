using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// How a repeat is divided. If its rules hand one fact on along the same links both ways, rows that are linked are put in groups. Facts that only
// say that something is so spread as bits, and those with one word as that, if it is known beforehand what waits for each. All others are
// tables that get longer in each round.

/// <summary>A repeat of the plan.</summary>
/// <param name="Step">Its number among the steps of the plan, as <see cref="Time.Step"/> has it.</param>
[Table] public readonly partial record struct RepeatStep(Ref<Partition> In, int Step, Ref<Together> Rules, Range<GrownFact> Grows);

/// <summary>That a value depends on what still grows, itself or through the names of others. What is asked by it is not known beforehand.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsLate(Ref<Node> Value);

/// <summary>That a fact has a value that spreads as one word for each row, of which the best is kept.</summary>
[Fact(Combine.Any)] public readonly partial record struct SpreadsAsWord(Ref<GrownFact> Fact);

/// <summary>That some fact of a repeat needs more than a bit or a word for each row.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsTables(Ref<Together> In);

/// <summary>That it is not known beforehand what waits for the facts of a repeat.</summary>
[Fact(Combine.Any)] public readonly partial record struct CannotSpread(Ref<Together> In);

// A join of a growing fact with rows that are known, on the fact's key. It gives the same as the other side if each of its rows asks for the fact
// of the row that it looks for, so those rows wait for it, and nothing needs the join itself. That is done on a processor.

/// <summary>A join of a repeat one side of which goes over a growing fact and the other over rows that are known, and that other side.</summary>
[Fact(Combine.Only)] public readonly partial record struct KnownSide(Ref<Node> Join, Ref<Node> Is);

/// <summary>The row of a growing fact that something of a rule reads or waits for: what says which, for a fact of a row and for such a join.</summary>
[Fact(Combine.Only)] public readonly partial record struct KeyAt(Ref<Node> Read, Ref<Node> Row);

/// <summary>The scan that such a join of a rule waits with.</summary>
[Fact(Combine.Only)] public readonly partial record struct JoinWait(Ref<Owner> Rule, Ref<Node> Scan);

/// <summary>How many times a rule reads what grows.</summary>
[Fact(Combine.Sum)] public readonly partial record struct GrownReads(Ref<Owner> Rule, long Number);

[Fact(Combine.Any)] public readonly partial record struct HasSecondOn(Ref<Node> Join);

/// <summary>That some rule of a repeat waits with a join.</summary>
[Fact(Combine.Any)] public readonly partial record struct JoinsInRounds(Ref<Together> In);

// A fact of two numbers whose first one every rule that goes on hands on as it is, and that nothing else of such a rule looks at: the first
// number is a parameter. What is found for one value of it has nothing to do with what is found for another, so the repeat is one search for each
// value, over the second number. That is done on a processor, and only when rules are solved.

/// <summary>That a rule gives what it finds the first column of the fact that it goes over.</summary>
[Fact(Combine.Any)] public readonly partial record struct HandsParameter(Ref<Owner> Rule);

/// <summary>That it looks at that column in another way.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsesParameter(Ref<Owner> Rule);

[Fact(Combine.Any)] public readonly partial record struct HasNoParameter(Ref<Together> In);

[Fact(Combine.Any)] public readonly partial record struct HasParameter(Ref<GrownFact> Fact);

[Fact(Combine.Any)] public readonly partial record struct HasParameters(Ref<Together> In);

// Links both ways. A rule that hands a fact on goes over a table, asks whether the row at one end of each link has the fact, and gives it to
// the row at the other end. It may ask more, but only about the link.

/// <summary>How many rules of a repeat read what grows, and how many facts it makes.</summary>
[Fact(Combine.Sum)] public readonly partial record struct ReadersIn(Ref<Together> In, long Number);

[Fact(Combine.Sum)] public readonly partial record struct FactsIn(Ref<Together> In, long Number);

/// <summary>That a repeat makes one fact, and that two of its rules could hand it on.</summary>
[Fact(Combine.Any)] public readonly partial record struct MayUnite(Ref<Together> In);

/// <summary>What an expression says of the fact that is handed on: whether it is there, what is there if anything is, or its value.</summary>
public enum Said { IsThere, IfAny, Value }

[Fact(Combine.Only)] public readonly partial record struct SaysOfFact(Ref<Node> Node, Said What);

/// <summary>That an expression must be true of a link: all of a condition, or one of several parts that all must be.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsRequired(Ref<Node> Node);

/// <summary>Something else that a rule asks of a link: that an expression is true, or that an optional is there.</summary>
[Fact(Combine.Any)] public readonly partial record struct AlsoAsked(Ref<Owner> Rule, Ref<Node> Node, bool IsOptional);

/// <summary>That a rule does not only hand the fact on.</summary>
[Fact(Combine.Any)] public readonly partial record struct DoesMore(Ref<Owner> Rule);

/// <summary>That it asks for the fact at all, and at which row.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksForGrown(Ref<Owner> Rule);

[Fact(Combine.Max)] public readonly partial record struct AskedAt(Ref<Owner> Rule, Ref<Node> Row);

/// <summary>How many expressions ask for it.</summary>
[Fact(Combine.Sum)] public readonly partial record struct TimesAsked(Ref<Owner> Rule, long Number);

/// <summary>The row that it is given to.</summary>
[Fact(Combine.Only)] public readonly partial record struct HandsToRow(Ref<Owner> Rule, Ref<Node> Row);

/// <summary>The table whose rows are the links.</summary>
[Fact(Combine.Max)] public readonly partial record struct GoesAlong(Ref<Owner> Rule, Ref<Node> Scan);

/// <summary>Two rules of a repeat that read what grows, the first one first.</summary>
[Fact(Combine.Any)] public readonly partial record struct TwoRules(Ref<Owner> One, Ref<Owner> Other);

/// <summary>A part of an expression in one of two such rules, with its place among all parts.</summary>
[Fact(Combine.Sum)] public readonly partial record struct PlaceOfPart(Ref<Inside> Part, long Number);

[Fact(Combine.Sum)] public readonly partial record struct PartsIn(Ref<Node> Node, long Number);

/// <summary>Two expressions that are the same but for their parts, one in each of the rules.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsLike(Ref<Node> One, Ref<Node> Other);

/// <summary>That so many of the first parts of two such expressions say the same.</summary>
[Fact(Combine.Any)] public readonly partial record struct AgreesUpTo(Ref<IsLike> Two, int Parts);

/// <summary>Expressions of the other rule that say the same of a link.</summary>
[Fact(Combine.Union)] public readonly partial record struct SaysSame(Ref<Node> One, Ref<Node> Other);

/// <summary>That something asked by one of the rules is asked by the other one too.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAskedByBoth(Ref<AlsoAsked> One);

/// <summary>That two rules differ in what they ask of a link.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksOther(Ref<TwoRules> Two);

/// <summary>The one of the rules that a repeat is united by. The other one goes back.</summary>
[Fact(Combine.Only)] public readonly partial record struct UnitedBy(Ref<Together> In, Ref<Owner> Rule);

[Stage(
    Reads = [
        typeof(RepeatStep), typeof(Partition), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot),
        typeof(OneWordType), typeof(GrownOf), typeof(StillGrows), typeof(GivenBy)],
    Rules = [typeof(BeingLate), typeof(AskingAll), typeof(PairingUp)])]
public static class WayFinding
{
    static bool IsOnePerRow(Ref<Declared> fact) => fact.Combine != Combining.Union && fact.Keys == 1 && fact.Columns.At(0) is { } key && key.Type.Form == TypeForm.Ref;

    static bool IsFlag(Ref<Declared> fact) => IsOnePerRow(fact) && fact.Combine == Combining.Any && fact.Columns.Count == fact.Keys;

    [Rule]
    static Facts<SpreadsAsWord> Words(Table<GrownFact> facts, Table<OneWordType> types) =>
        from fact in facts.Rows
        where IsOnePerRow(fact.Fact) && fact.Fact.Nesting == 0 && fact.Fact.Combine is Combining.Min or Combining.Max
        from value in fact.Fact.Columns.At(fact.Fact.Keys)
        join type in types.Rows on value.Type equals type.Type
        select new SpreadsAsWord(fact);

    [Rule] static Facts<KeyAt> OfFacts(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.FactOf && node.GrownOf is not null from row in node.First select new KeyAt(node, row);

    [Rule] static Facts<GrownReads> Reads(Table<Node> nodes) => from node in nodes.Rows where node.Owner.In.IsRepeat && node.Kind is NodeKind.Scan or NodeKind.FactOf && node.GrownOf is not null select new GrownReads(node.Owner, 1);

    [Rule] static Facts<HasSecondOn> Second(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Join && part.Role == 2 && part.Place == 1 select new HasSecondOn(part.Of);

    /// <summary>Whether something is a column of the row that a scan goes over.</summary>
    static bool IsColumnOfRow(Ref<Node> node, Ref<Node> scan, Ref<Declared> fact, int number) =>
        node.Kind == NodeKind.ColumnOf && node.First is { } row && scan.First is { } own && row == own && fact.Columns.At(number) is { } column && node.Name == column.Name;

    // The last key of a fact says which row it is about.
    static bool IsKeyOf(Ref<Node> node, Ref<Node> scan, Ref<Declared> fact) => IsColumnOfRow(node, scan, fact, fact.Keys - 1);

    /// <summary>Whether a value is the number of a row of the table that a column refers to.</summary>
    static bool IsSameRow(Ref<Node> value, Ref<Declared> fact) =>
        value.Type is { } type && type.Form == TypeForm.Ref && fact.Columns.At(fact.Keys - 1) is { } column && column.Type.Form == TypeForm.Ref && column.Type.Declared == type.Declared;

    [Rule]
    static Facts<JoinWait> Joins(Table<Node> nodes, Table<Inside> parts) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join && node.StillGrows && node.Owner.Kind == OwnerKind.Rule && node.Owner.In.IsRepeat && !node.HasSecondOn && node.Owner.GrownReads == 1
        join side in parts.Rows on node equals side.Of
        where side.Role < 2 && side.Part.Kind == NodeKind.Scan
        from fact in side.Part.GrownOf
        join other in parts.Rows on new { Of = node, Role = 1 - side.Role } equals new { other.Of, other.Role }
        where !other.Part.StillGrows
        join grown in parts.Rows on new { Of = node, Role = 2 + side.Role } equals new { grown.Of, grown.Role }
        join known in parts.Rows on new { Of = node, Role = 3 - side.Role } equals new { known.Of, known.Role }
        where IsKeyOf(grown.Part, side.Part, fact.Fact) && IsSameRow(known.Part, fact.Fact)
        select new JoinWait(node.Owner, side.Part);

    [Rule]
    static Facts<KnownSide> Sides(Table<JoinWait> all, Table<Inside> parts) =>
        from one in all.Rows
        join side in parts.Rows on one.Scan equals side.Part
        where side.Of.Kind == NodeKind.Join && side.Role < 2
        join other in parts.Rows on new { side.Of, Role = 1 - side.Role } equals new { other.Of, other.Role }
        select new KnownSide(side.Of, other.Part);

    [Rule]
    static Facts<KeyAt> OfJoins(Table<JoinWait> all, Table<Inside> parts) =>
        from one in all.Rows
        join side in parts.Rows on one.Scan equals side.Part
        where side.Of.Kind == NodeKind.Join && side.Role < 2
        join known in parts.Rows on new { side.Of, Role = 3 - side.Role } equals new { known.Of, known.Role }
        select new KeyAt(one.Scan, known.Part);

    [Rule] static Facts<JoinsInRounds> Joining(Table<JoinWait> all) => from one in all.Rows select new JoinsInRounds(one.Rule.In);

    [Rule]
    static Facts<HandsParameter> Hands(Table<Node> scans, Table<Inside> parts) =>
        from scan in scans.Rows
        where scan.Kind == NodeKind.Scan && scan.Owner.In.IsRepeat && scan.Owner.GrownReads == 1
        from fact in scan.GrownOf
        from output in scan.Owner.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 0 && IsColumnOfRow(part.Part, scan, fact.Fact, 0)
        select new HandsParameter(scan.Owner);

    [Rule]
    static Facts<UsesParameter> Uses(Table<Node> scans, Table<Inside> parts) =>
        from scan in scans.Rows
        where scan.Kind == NodeKind.Scan && scan.Owner.In.IsRepeat && scan.Owner.GrownReads == 1
        from fact in scan.GrownOf
        join part in parts.Rows on scan.Owner equals part.Part.Owner
        where IsColumnOfRow(part.Part, scan, fact.Fact, 0) && !(part.Of.Kind == NodeKind.Emit && part.Place == 0)
        select new UsesParameter(scan.Owner);

    [Rule]
    static Facts<HasNoParameter> Otherwise(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Owner.In.IsRepeat && node.Kind is NodeKind.Scan or NodeKind.FactOf && node.GrownOf is not null && (!node.Owner.HandsParameter || node.Owner.UsesParameter || node.Owner.GrownReads != 1)
        select new HasNoParameter(node.Owner.In);

    static bool IsPairOfValues(Ref<Declared> fact) =>
        fact.Keys == 2 && fact.Columns.Count == 3 && fact.Nesting == 0 && fact.Limit == 0 && fact.Combine is Combining.Min or Combining.Max &&
        fact.Columns.At(0) is { } first && first.Type.Form == TypeForm.Ref && fact.Columns.At(1) is { } second && second.Type.Form == TypeForm.Ref;

    [Rule]
    static Facts<HasParameter> Parameters(Table<GrownFact> facts, Table<OneWordType> types) =>
        from fact in facts.Rows
        where IsPairOfValues(fact.Fact) && !fact.In.HasNoParameter && fact.In.FactsIn == 1
        from value in fact.Fact.Columns.At(2)
        join type in types.Rows on value.Type equals type.Type
        select new HasParameter(fact);

    [Rule] static Facts<HasParameters> WithParameters(Table<HasParameter> all) => from one in all.Rows select new HasParameters(one.Fact.In);

    [Rule] static Facts<NeedsTables> Larger(Table<GrownFact> facts) => from fact in facts.Rows where !IsFlag(fact.Fact) && !fact.SpreadsAsWord && !fact.HasParameter select new NeedsTables(fact.In);

    // A rule may do something with each row by itself, after something that is known or a growing fact. If it must know one growing fact to find
    // out which other it needs, nothing can wait for that.
    [Rule]
    static Facts<CannotSpread> ByRows(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Owner.In.IsRepeat && node.StillGrows && Shaping.IsRelation(node.Kind) && node.Kind is not (NodeKind.Scan or NodeKind.Filter or NodeKind.Let or NodeKind.Present) && node.KnownSide is null
        select new CannotSpread(node.Owner.In);

    // A rule that joins may read the row of the fact that it looks for in what it gives, as that row is there when it does.
    [Rule]
    static Facts<CannotSpread> ByOutputs(Table<Node> nodes) =>
        from node in nodes.Rows where node.Owner.In.IsRepeat && node.Kind == NodeKind.Emit && node.StillGrows && node.Owner.JoinWait is null select new CannotSpread(node.Owner.In);

    [Rule]
    static Facts<CannotSpread> ByReads(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.FactOf && node.GrownOf is not null from row in node.First where row.StillGrows || row.IsLate select new CannotSpread(node.Owner.In);

    // Whether two rules hand a fact on.

    static bool IsReader(Ref<Owner> rule) => rule.Kind == OwnerKind.Rule && rule.In.IsRepeat && rule.Root.StillGrows;

    [Rule] static Facts<ReadersIn> Readers(Table<Owner> rules) => from rule in rules.Rows where IsReader(rule) select new ReadersIn(rule.In, 1);

    [Rule] static Facts<FactsIn> Made(Table<GrownFact> facts) => from fact in facts.Rows select new FactsIn(fact.In, 1);

    [Rule] static Facts<MayUnite> Few(Table<Together> all) => from one in all.Rows where one.IsRepeat && !one.NeedsTables && one.ReadersIn == 2 && one.FactsIn == 1 select new MayUnite(one);

    static bool MayHandOn(Ref<Owner> rule) => IsReader(rule) && rule.In.MayUnite;

    [Rule]
    static Facts<TwoRules> Two(Table<Owner> rules, Table<Owner> others) =>
        from one in rules.Rows
        where MayHandOn(one)
        join other in others.Rows on one.In equals other.In
        where MayHandOn(other) && one.Root.Number < other.Root.Number
        select new TwoRules(one, other);

    [Rule]
    static Facts<DoesMore> WithOtherRows(Table<Node> nodes) =>
        from node in nodes.Rows
        where MayHandOn(node.Owner) && Shaping.IsRelation(node.Kind) && (node.Kind is not (NodeKind.Scan or NodeKind.Filter or NodeKind.Let or NodeKind.Present) || (node.Kind == NodeKind.Scan && node.StillGrows))
        select new DoesMore(node.Owner);

    [Rule] static Facts<GoesAlong> Along(Table<Node> nodes) => from node in nodes.Rows where MayHandOn(node.Owner) && node.Kind == NodeKind.Scan && !node.StillGrows select new GoesAlong(node.Owner, node);

    static bool IsOfFact(Ref<Node> node) => node.Kind == NodeKind.FactOf && node.GrownOf is not null && MayHandOn(node.Owner);

    [Rule] static Facts<TimesAsked> Asked(Table<Node> nodes) => from node in nodes.Rows where IsOfFact(node) select new TimesAsked(node.Owner, 1);

    [Rule] static Facts<AskedAt> At(Table<Node> nodes) => from node in nodes.Rows where IsOfFact(node) from row in node.First select new AskedAt(node.Owner, row);

    [Rule]
    static Facts<HandsToRow> To(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Emit && part.Place == 0 && MayHandOn(part.Of.Owner) select new HandsToRow(part.Of.Owner, part.Part);

    /// <summary>Whether something that says anything of the fact is only used to hand it on.</summary>
    static bool HandsOn(Ref<Inside> part, Said what) => what switch
    {
        Said.IsThere => part.Of.IsRequired || part.Of.Kind == NodeKind.Let || (part.Of.Kind == NodeKind.Filter && part.Part.IsRequired),
        Said.IfAny => part.Of.Kind is NodeKind.HasValue or NodeKind.ValueOf or NodeKind.Let or NodeKind.Present,
        _ => part.Of.Kind == NodeKind.Let || (part.Of.Kind == NodeKind.Present && part.Role == 2) || (part.Of.Kind == NodeKind.Emit && part.Place == 1),
    };

    [Rule]
    static Facts<DoesMore> WithFact(Table<Inside> parts) => from part in parts.Rows where MayHandOn(part.Of.Owner) from what in part.Part.SaysOfFact where !HandsOn(part, what) select new DoesMore(part.Of.Owner);

    [Rule]
    static Facts<DoesMore> WithValue(Table<Inside> parts) =>
        from part in parts.Rows where MayHandOn(part.Of.Owner) && part.Of.Kind == NodeKind.Emit && part.Place == 1 && part.Part.SaysOfFact != Said.Value select new DoesMore(part.Of.Owner);

    [Rule] static Facts<AsksForGrown> InCondition(Table<IsRequired> required) => from one in required where one.Node.SaysOfFact == Said.IsThere select new AsksForGrown(one.Node.Owner);

    [Rule]
    static Facts<AsksForGrown> ByTaking(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Present && MayHandOn(node.Owner) from optional in node.Second where optional.SaysOfFact == Said.IfAny select new AsksForGrown(node.Owner);

    static bool IsAll(Ref<Node> node) => node.Kind == NodeKind.Binary && (BinaryKind)node.Operator == BinaryKind.And;

    [Rule]
    static Facts<AlsoAsked> Conditions(Table<IsRequired> required) =>
        from one in required
        where !IsAll(one.Node) && one.Node.SaysOfFact is null
        from asked in one.Node.Kind == NodeKind.HasValue ? one.Node.First : one.Node
        select new AlsoAsked(one.Node.Owner, asked, one.Node.Kind == NodeKind.HasValue);

    [Rule]
    static Facts<AlsoAsked> Taken(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Present && MayHandOn(node.Owner) from optional in node.Second where optional.SaysOfFact is null select new AlsoAsked(node.Owner, optional, true);

    // Whether the other one hands it back. Both must say the same of a link, however they name what they say.

    static bool IsCompared(Ref<Node> node) => node.Kind <= NodeKind.SetIsUnknown && MayHandOn(node.Owner);

    [Rule] static Facts<PartsIn> CountParts(Table<Inside> parts) => from part in parts.Rows where IsCompared(part.Of) select new PartsIn(part.Of, 1);

    [Rule]
    static Facts<PlaceOfPart> Places(Table<Inside> parts, Table<Inside> others) =>
        from part in parts.Rows
        where IsCompared(part.Of)
        join other in others.Rows on part.Of equals other.Of
        where other.Role < part.Role || (other.Role == part.Role && other.Place < part.Place)
        select new PlaceOfPart(part, 1);

    [Rule]
    static Facts<IsLike> Alike(Table<TwoRules> two, Table<Node> nodes, Table<Node> others) =>
        from pair in two
        join node in nodes.Rows on pair.One equals node.Owner
        where IsCompared(node) && node.Kind != NodeKind.Local
        join other in others.Rows on new { Owner = pair.Other, node.Kind, node.Type, node.Declared, node.Name, node.Operator } equals new { other.Owner, other.Kind, other.Type, other.Declared, other.Name, other.Operator }
        where node.PartsIn == other.PartsIn
        select new IsLike(node, other);

    [Rule]
    static Facts<IsAskedByBoth> ByOther(Table<AlsoAsked> all, Table<AlsoAsked> others) =>
        from one in all.Rows join other in others.Rows on new { one.Rule.In, one.IsOptional } equals new { other.Rule.In, other.IsOptional } where one.Node.SaysSame.Contains(other.Node) select new IsAskedByBoth(one);

    [Rule]
    static Facts<IsAskedByBoth> ByFirst(Table<AlsoAsked> all, Table<AlsoAsked> others) =>
        from one in all.Rows join other in others.Rows on new { one.Rule.In, one.IsOptional } equals new { other.Rule.In, other.IsOptional } where other.Node.SaysSame.Contains(one.Node) select new IsAskedByBoth(one);

    [Rule] static Facts<AsksOther> Differ(Table<TwoRules> two, Table<AlsoAsked> all) => from pair in two.Rows join one in all.Rows on pair.One equals one.Rule where !one.IsAskedByBoth select new AsksOther(pair);

    [Rule] static Facts<AsksOther> DifferToo(Table<TwoRules> two, Table<AlsoAsked> all) => from pair in two.Rows join one in all.Rows on pair.Other equals one.Rule where !one.IsAskedByBoth select new AsksOther(pair);

    static bool OnlyHandsOn(Ref<Owner> rule) => !rule.DoesMore && rule.AsksForGrown && rule.TimesAsked == 1;

    static bool AreSame(Ref<Node>? one, Ref<Node>? other) => one is { } first && other is { } second && first.SaysSame.Contains(second);

    [Rule]
    static Facts<UnitedBy> Both(Table<TwoRules> two) =>
        from pair in two.Rows
        where OnlyHandsOn(pair.One) && OnlyHandsOn(pair.Other) && !pair.AsksOther && AreSame(pair.One.AskedAt, pair.Other.HandsToRow) && AreSame(pair.One.HandsToRow, pair.Other.AskedAt)
        select new UnitedBy(pair.One.In, pair.One);

    // What each repeat is.

    static bool Unites(Ref<RepeatStep> repeat) => repeat.In.IsSolved && repeat.Rules.UnitedBy is not null;

    static bool Spreads(Ref<RepeatStep> repeat) =>
        !Unites(repeat) && !repeat.Rules.NeedsTables && !repeat.Rules.CannotSpread && (!repeat.Rules.JoinsInRounds || repeat.In.Target == Target.Cpu) && (!repeat.Rules.HasParameters || (repeat.In.Target == Target.Cpu && repeat.In.IsSolved));

    [Rule]
    static Facts<UnitedRepeat> United(Table<RepeatStep> repeats) =>
        from repeat in repeats.Rows
        where Unites(repeat)
        from rule in repeat.Rules.UnitedBy
        from scan in rule.GoesAlong
        from links in scan.Declared
        from fact in repeat.Grows.At(0)
        select new UnitedRepeat(repeat.In, repeat.Step, repeat.Rules, fact, links, rule);

    [Rule] static Facts<SpreadRepeat> Spreading(Table<RepeatStep> repeats) => from repeat in repeats.Rows where Spreads(repeat) select new SpreadRepeat(repeat.In, repeat.Step, repeat.Rules, repeat.Grows);

    [Rule]
    static Facts<DividedRepeat> Others(Table<RepeatStep> repeats) =>
        from repeat in repeats.Rows where !Unites(repeat) && !Spreads(repeat) select new DividedRepeat(repeat.In, repeat.Step, repeat.Rules, repeat.Grows);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class BeingLate
{
    [Rule]
    static Facts<IsLate> Names(Table<GivenBy> variables) =>
        from one in variables from value in Computing.NamedBy(one.Relation) where value.StillGrows || value.IsLate select new IsLate(one.Variable);

    [Rule] static Facts<IsLate> ByParts(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind <= NodeKind.SetIsUnknown && part.Of.Owner.In.IsRepeat && part.Part.IsLate select new IsLate(part.Of);
}

/// <summary>Finds what conditions require, and what says anything of the fact that a repeat makes.</summary>
[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class AskingAll
{
    static bool MayHandOn(Ref<Node> node) => node.Owner.Kind == OwnerKind.Rule && node.Owner.In.MayUnite;

    [Rule] static Facts<IsRequired> Conditions(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Filter && MayHandOn(node) from condition in node.Second select new IsRequired(condition);

    [Rule]
    static Facts<IsRequired> Parts(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.IsRequired && part.Of.Kind == NodeKind.Binary && (BinaryKind)part.Of.Operator == BinaryKind.And select new IsRequired(part.Part);

    [Rule]
    static Facts<SaysOfFact> Itself(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FactOf && node.GrownOf is not null && MayHandOn(node)
        from type in node.Type
        select new SaysOfFact(node, type.Form == TypeForm.Optional ? Said.IfAny : Said.IsThere);

    [Rule]
    static Facts<SaysOfFact> OfOptionals(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.HasValue or NodeKind.ValueOf
        from optional in node.First
        from what in optional.SaysOfFact
        where what == Said.IfAny
        select new SaysOfFact(node, node.Kind == NodeKind.HasValue ? Said.IsThere : Said.Value);

    [Rule]
    static Facts<SaysOfFact> OfTaken(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Present from optional in node.Second from what in optional.SaysOfFact where what == Said.IfAny from variable in node.Third select new SaysOfFact(variable, Said.Value);

    [Rule] static Facts<SaysOfFact> OfNames(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from value in node.Third from what in value.SaysOfFact from variable in node.Second select new SaysOfFact(variable, what);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class PairingUp
{
    [Rule]
    static Facts<SaysSame> Links(Table<TwoRules> two) =>
        from pair in two from one in pair.One.GoesAlong from other in pair.Other.GoesAlong where one.Declared == other.Declared from row in one.First from second in other.First select new SaysSame(row, second);

    // A name says what it stands for.

    [Rule]
    static Facts<SaysSame> OfNames(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from value in node.Third from other in value.SaysSame from variable in node.Second select new SaysSame(variable, other);

    [Rule]
    static Facts<SaysSame> OfOtherNames(Table<Node> nodes, Table<SaysSame> all) =>
        from one in all join node in nodes.Rows on one.Other equals node.Third where node.Kind == NodeKind.Let from variable in node.Second select new SaysSame(one.One, variable);

    // What is taken from an optional is its value.

    [Rule]
    static Facts<SaysSame> OfTaken(Table<Node> nodes, Table<Node> others, Table<SaysSame> all) =>
        from one in all
        join node in nodes.Rows on one.One equals node.Second
        where node.Kind == NodeKind.Present
        join other in others.Rows on one.Other equals other.Second
        where other.Kind == NodeKind.Present
        from variable in node.Third
        from second in other.Third
        select new SaysSame(variable, second);

    [Rule]
    static Facts<SaysSame> OfTakenAndAsked(Table<Node> nodes, Table<Node> others, Table<SaysSame> all) =>
        from one in all
        join node in nodes.Rows on one.One equals node.Second
        where node.Kind == NodeKind.Present
        join other in others.Rows on one.Other equals other.First
        where other.Kind == NodeKind.ValueOf
        from variable in node.Third
        select new SaysSame(variable, other);

    [Rule]
    static Facts<SaysSame> OfAskedAndTaken(Table<Node> nodes, Table<Node> others, Table<SaysSame> all) =>
        from one in all
        join node in nodes.Rows on one.One equals node.First
        where node.Kind == NodeKind.ValueOf
        join other in others.Rows on one.Other equals other.Second
        where other.Kind == NodeKind.Present
        from variable in other.Third
        select new SaysSame(node, variable);

    // Everything else says the same if all parts do.

    [Rule] static Facts<AgreesUpTo> Begin(Table<IsLike> all) => from two in all.Rows select new AgreesUpTo(two, 0);

    [Rule]
    static Facts<AgreesUpTo> Next(Table<AgreesUpTo> all, Table<Inside> parts, Table<Inside> others) =>
        from one in all
        join part in parts.Rows on one.Two.One equals part.Of
        where part.PlaceOfPart == one.Parts
        join other in others.Rows on one.Two.Other equals other.Of
        where other.PlaceOfPart == one.Parts && part.Part.SaysSame.Contains(other.Part)
        select new AgreesUpTo(one.Two, one.Parts + 1);

    [Rule] static Facts<SaysSame> AllParts(Table<AgreesUpTo> all) => from one in all where one.Parts == one.Two.One.PartsIn select new SaysSame(one.Two.One, one.Two.Other);
}
