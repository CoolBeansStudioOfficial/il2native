using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Where the rules of a repeat begin in a round. Such a place is a read: a scan of a growing table, or an expression that asks for a growing
// fact of a row. From there a rule goes on through the relations that the rows of the read are part of, which are steps like those of any
// other rule. A join that it comes to from one side looks for rows of the other.

/// <summary>A fact that a repeat makes.</summary>
/// <param name="IsHelper">Whether it only passes rows from one part of a rule to the next.</param>
/// <param name="Number">Its place among all facts of all repeats.</param>
[Table] public readonly partial record struct GrownFact(Ref<Together> In, Ref<Declared> Fact, bool IsHelper, int Number);

/// <summary>A repeat of the plan that is divided by rules and not by C#.</summary>
/// <param name="Step">Its number among the steps of the plan, as <see cref="Time.Step"/> has it.</param>
[Fact(Combine.Any)] public readonly partial record struct DividedRepeat(Ref<Partition> In, int Step, Ref<Together> Rules, Range<GrownFact> Grows);

/// <summary>What grows in the table that a node of a repeat names.</summary>
[Fact(Combine.Only)] public readonly partial record struct GrownOf(Ref<Node> Node, Ref<GrownFact> Fact);

/// <summary>That something is not known before the repeat ends, because something in it still grows.</summary>
[Fact(Combine.Any)] public readonly partial record struct StillGrows(Ref<Node> Node);

/// <summary>The largest relation around one that is known before the repeat begins. Its rows are gone over like those of a table.</summary>
[Fact(Combine.Only)] public readonly partial record struct LeafOf(Ref<Node> Relation, Ref<Node> Leaf);

/// <summary>That the rows of such a relation are stored, because something is done to find them.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsKnownBefore(Ref<Node> Relation);

/// <summary>That a relation is part of a group, an order or a tree, which is known before the repeat begins. Then nothing in the repeat itself needs its rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInForeign(Ref<Node> Relation);

/// <summary>The relation that all rows of a rule begin with: that of its first sides alone.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsFirst(Ref<Node> Relation);

/// <summary>The fact that has the members of the set that a node gives: the node that names it, which a choice or a name takes from.</summary>
[Fact(Combine.Only)] public readonly partial record struct SetSource(Ref<Node> Node, Ref<Node> Is);

/// <summary>A step that goes over the members of a set that is a list, as the set still grows. In a finished table they are next to each other.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsListSet(Ref<Node> Members);

/// <summary>The relation that gives each of its rows a variable.</summary>
[Fact(Combine.Only)] public readonly partial record struct GivenBy(Ref<Node> Variable, Ref<Node> Relation);

/// <summary>The relations whose rows decide a value: such leaves, and scans of growing tables.</summary>
[Fact(Combine.Union)] public readonly partial record struct SettledBy(Ref<Node> Value, Ref<Node> Leaf);

/// <summary>That a value may change as facts grow, or is found by going over others.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnsettled(Ref<Node> Value);

[Fact(Combine.Min)] public readonly partial record struct FirstSettling(Ref<Node> Value, Ref<Node> Leaf);

[Fact(Combine.Max)] public readonly partial record struct LastSettling(Ref<Node> Value, Ref<Node> Leaf);

/// <summary>That a rule cannot begin with what is new, and so goes over everything in each round.</summary>
[Fact(Combine.Any)] public readonly partial record struct BeginsAnew(Ref<Owner> Rule);

/// <summary>A read that a rule begins with in a round, and the relation whose rows it gives.</summary>
[Fact(Combine.Only)] public readonly partial record struct BeginsAt(Ref<Node> Read, Ref<Node> Leaf);

/// <summary>Which of the reads of its rule it is, from 1 on.</summary>
[Fact(Combine.Sum)] public readonly partial record struct DriveOf(Ref<Node> Read, long Number);

/// <summary>For whoever records what kernels do: an expression that asks for a growing fact and that a rule begins with in a round.</summary>
/// <param name="Lists">What says for which rows there are lists that this uses, if rows must be found: an expression that refers to them in the same way.</param>
[Fact(Combine.Any)] public readonly partial record struct FactRead(Ref<Node> Read, Ref<Node> Lists, Ref<Node> Leaf, bool IsOnlyGoneThrough);

/// <summary>Such lists: for each row that an expression may refer to, the rows of the leaf for which it does.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReferenceList(Ref<Node> Reference, Ref<Node> Leaf, Ref<Owner> Rule);

/// <summary>The first expression of a repeat that refers to rows by a column of a table, or by the rows themselves.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstByColumn(Ref<Together> In, Ref<Declared> Table, Ref<Name>? Column, Ref<Node> Reference);

/// <summary>The expression whose lists are used for one that refers to rows.</summary>
[Fact(Combine.Only)] public readonly partial record struct ListedBy(Ref<Node> Reference, Ref<Node> By);

/// <summary>That an expression, whatever it is called, is a set that still gets members.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsGrowingSet(Ref<Node> Node);

/// <summary>That a set is read only to go through its members, so of a set that is there only its new members count.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOnlyGoneThrough(Ref<Node> Read);

[Fact(Combine.Sum)] public readonly partial record struct TimesUsed(Ref<Node> Read, long Number);

/// <summary>That some rule begins with the rows of a relation.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBegun(Ref<Node> Leaf);

/// <summary>Where rules begin that then come to a step.</summary>
[Fact(Combine.Union)] public readonly partial record struct ComesFrom(Ref<Node> Step, Ref<Node> Leaf);

/// <summary>That such a way comes to a join from its second side, so the first one is looked for.</summary>
[Fact(Combine.Union)] public readonly partial record struct ComesFromSecond(Ref<Node> Join, Ref<Node> Leaf);

/// <summary>The number of the last thing before a step that goes over others, on the way from a read. That may be the leaf. -1 if there is none.</summary>
/// <param name="Step">A step, or the rule itself for the end of the way.</param>
[Fact(Combine.Max)] public readonly partial record struct OverBefore(Ref<Node> Read, Ref<Node> Step, int Number);

/// <summary>That a rule gives nothing as long as there are no facts.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsFacts(Ref<Owner> Rule);

[Stage(
    Reads = [typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name)],
    Rules = [typeof(Depending), typeof(Leafing), typeof(Descending), typeof(SettlingRows), typeof(NamingSets), typeof(SourcingSets), typeof(Coming)])]
public static class Beginning
{
    // What grows.

    [Rule]
    static Facts<GrownOf> Named(Table<Node> nodes, Table<GrownFact> facts) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.Scan or NodeKind.FactOf or NodeKind.ColumnOf or NodeKind.Emit
        from table in node.Declared
        join fact in facts.Rows on new { node.Owner.In, Fact = table } equals new { fact.In, fact.Fact }
        select new GrownOf(node, fact);

    [Rule]
    static Facts<GivenBy> Variables(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Owner.In.IsRepeat && node.Kind is NodeKind.Scan or NodeKind.Let or NodeKind.Present or NodeKind.Expand or NodeKind.Members
        from variable in node.Kind == NodeKind.Scan ? node.First : node.Kind == NodeKind.Let ? node.Second : node.Third
        select new GivenBy(variable, node);

    [Rule] static Facts<IsKnownBefore> Stored(Table<LeafOf> leaves) => from one in leaves where one.Relation == one.Leaf && one.Leaf.Kind != NodeKind.Scan select new IsKnownBefore(one.Leaf);

    [Rule] static Facts<GrownIn> Makes(Table<GrownFact> facts) => from fact in facts.Rows select new GrownIn(fact.In, fact.Fact);

    [Rule] static Facts<DeepestIn> Nested(Table<GrownFact> facts) => from fact in facts.Rows where fact.Fact.Nesting > 0 select new DeepestIn(fact.In, fact.Fact.Nesting);

    // Where rules begin.

    static bool IsRead(Ref<Node> node) => node.Kind is NodeKind.Scan or NodeKind.FactOf && node.GrownOf is not null;

    [Rule] static Facts<FirstSettling> FirstOne(Table<SettledBy> all) => from one in all select new FirstSettling(one.Value, one.Leaf);

    [Rule] static Facts<LastSettling> LastOne(Table<SettledBy> all) => from one in all select new LastSettling(one.Value, one.Leaf);

    /// <summary>The one relation whose rows say of which row a fact is read. None if that changes, or if there are several.</summary>
    static Ref<Node>? LeafFor(Ref<Node> read) =>
        read.Kind == NodeKind.Scan ? read
        : read.First is { } row && !row.IsUnsettled && row.FirstSettling is { } first && row.LastSettling is { } last && first == last ? first
        : null;

    [Rule] static Facts<BeginsAnew> Anew(Table<Node> nodes) => from node in nodes.Rows where IsRead(node) && LeafFor(node) is null select new BeginsAnew(node.Owner);

    [Rule]
    static Facts<BeginsAt> Begins(Table<Node> nodes) => from node in nodes.Rows where IsRead(node) && !node.Owner.BeginsAnew from leaf in LeafFor(node) select new BeginsAt(node, leaf);

    /// <summary>Whether a rule begins with all rows of a relation, and not with something new.</summary>
    internal static bool IsAll(Ref<Node> read) => read.Kind != NodeKind.FactOf && (read.GrownOf is null || read.Owner.BeginsAnew);

    [Rule]
    static Facts<BeginsAt> BeginsWithAll(Table<IsFirst> all) =>
        from one in all
        where !(Shaping.IsStep(one.Relation.Kind) && !one.Relation.IsKnownBefore) && (!one.Relation.Owner.NeedsFacts || one.Relation.Owner.BeginsAnew)
        select new BeginsAt(one.Relation, one.Relation);

    [Rule] static Facts<IsBegun> Begun(Table<BeginsAt> reads) => from read in reads select new IsBegun(read.Leaf);

    [Rule]
    static Facts<DriveOf> Drives(Table<BeginsAt> reads, Table<BeginsAt> others) =>
        from read in reads
        join other in others on read.Read.Owner equals other.Read.Owner
        where other.Read.Number <= read.Read.Number
        select new DriveOf(read.Read, 1);

    /// <summary>Whether a fact is asked for of rows that must be found first, because they only refer to the row that it is about.</summary>
    internal static bool FindsRows(Ref<Node> read, Ref<Node> leaf) => read.Kind == NodeKind.FactOf && !(leaf.Kind == NodeKind.Scan && leaf.StillGrows && leaf.First == read.First);

    [Rule]
    static Facts<NeedsFacts> Needing(Table<Node> nodes) =>
        from node in nodes.Rows
        where (node.Kind == NodeKind.Scan && node.GrownOf is not null)
            || (node.Kind is NodeKind.Present or NodeKind.Members && node.Second is { } asked && asked.Kind == NodeKind.FactOf && asked.GrownOf is not null)
        select new NeedsFacts(node.Owner);

    [Rule]
    static Facts<TimesUsed> Uses(Table<Inside> parts) =>
        from part in parts.Rows where part.Part.Kind == NodeKind.FactOf && part.Part.GrownOf is not null select new TimesUsed(part.Part, part.Of.Kind == NodeKind.Members ? 1 : 2);

    [Rule]
    static Facts<IsOnlyGoneThrough> GoneThrough(Table<TimesUsed> uses) =>
        from use in uses where use.Number == 1 && use.Read.Declared is { } set && set.Combine == Combining.Union && set.Limit == 0 select new IsOnlyGoneThrough(use.Read);

    [Rule]
    static Facts<FactRead> FactsRead(Table<BeginsAt> reads) =>
        from read in reads
        where read.Read.Kind == NodeKind.FactOf
        from reference in read.Read.First
        select new FactRead(read.Read, reference.ListedBy ?? reference, read.Leaf, read.Read.IsOnlyGoneThrough);

    // Several rules may refer to a table's rows by the same column. One list for each row is enough for all of them.

    static bool IsColumn(Ref<Node> reference, Ref<Node> leaf) =>
        leaf.Kind == NodeKind.Scan && (reference == leaf.First || (reference.Kind == NodeKind.ColumnOf && reference.First == leaf.First));

    [Rule]
    static Facts<FirstByColumn> ByColumns(Table<BeginsAt> reads) =>
        from read in reads
        where FindsRows(read.Read, read.Leaf)
        from reference in read.Read.First
        where IsColumn(reference, read.Leaf)
        from table in read.Leaf.Declared
        select new FirstByColumn(read.Leaf.Owner.In, table, reference.Name, reference);

    [Rule]
    static Facts<ListedBy> BySame(Table<BeginsAt> reads, Table<FirstByColumn> firsts) =>
        from read in reads
        where FindsRows(read.Read, read.Leaf)
        from reference in read.Read.First
        where IsColumn(reference, read.Leaf)
        from table in read.Leaf.Declared
        join one in firsts on new { read.Leaf.Owner.In, Table = table, Column = reference.Name } equals new { one.In, one.Table, one.Column }
        select new ListedBy(reference, one.Reference);

    [Rule]
    static Facts<ReferenceList> Lists(Table<BeginsAt> reads) =>
        from read in reads
        where FindsRows(read.Read, read.Leaf)
        from reference in read.Read.First
        where (reference.ListedBy ?? reference) == reference
        select new ReferenceList(reference, read.Leaf, read.Read.Owner);

    // What is gone over on the way.

    /// <summary>Whether a step goes over others when its rule begins with a read. If that is a set's new member, it does not go through the set.</summary>
    internal static bool GoesOver(Ref<Node> step, Ref<Node> read) => Shaping.GoesOver(step.Kind) && !GivesMember(step, read);

    internal static bool GivesMember(Ref<Node> step, Ref<Node> read) => step.Kind == NodeKind.Members && step.Second == read && read.IsOnlyGoneThrough;

    [Rule]
    static Facts<ComesFromSecond> FromStep(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Join && part.Role == 1 from leaf in part.Part.ComesFrom select new ComesFromSecond(part.Of, leaf);

    [Rule]
    static Facts<ComesFromSecond> FromLeaf(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Join && part.Role == 1 && part.Part.IsBegun select new ComesFromSecond(part.Of, part.Part);

    [Rule]
    static Facts<OverBefore> AtLeaf(Table<BeginsAt> reads, Table<ComesFrom> steps) =>
        from read in reads join step in steps on read.Leaf equals step.Leaf select new OverBefore(read.Read, step.Step, FindsRows(read.Read, read.Leaf) ? read.Leaf.Number : -1);

    [Rule]
    static Facts<OverBefore> AtSteps(Table<BeginsAt> reads, Table<ComesFrom> steps, Table<ComesFrom> others) =>
        from read in reads
        join step in steps on read.Leaf equals step.Leaf
        join other in others on read.Leaf equals other.Leaf
        where GoesOver(other.Step, read.Read) && other.Step.Number < step.Step.Number
        select new OverBefore(read.Read, step.Step, other.Step.Number);
}

[Repeat(BoundedBy = "how deep rules are")]
static class Depending
{
    [Rule]
    static Facts<StillGrows> Itself(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Scan or NodeKind.FactOf or NodeKind.ColumnOf && node.GrownOf is not null select new StillGrows(node);

    [Rule] static Facts<StillGrows> ByParts(Table<Inside> parts) => from part in parts.Rows where part.Part.StillGrows select new StillGrows(part.Of);
}

[Repeat(BoundedBy = "how deep rules are")]
static class Leafing
{
    /// <summary>Whether a relation of a repeat is not a step, nor the rows of a table.</summary>
    internal static bool IsOther(Ref<Node> relation) =>
        Shaping.IsRelation(relation.Kind) && !Shaping.IsStep(relation.Kind) && relation.Kind is not (NodeKind.Unit or NodeKind.Scan) && relation.Owner.In.IsRepeat;

    [Rule]
    static Facts<IsInForeign> Covered(Table<Inside> parts) =>
        from part in parts.Rows where Shaping.IsRelation(part.Part.Kind) && (part.Of.IsInForeign || IsOther(part.Of)) select new IsInForeign(part.Part);

    static bool CanBeLeaf(Ref<Node> relation) => Shaping.IsRelation(relation.Kind) && relation.Kind != NodeKind.Unit && !relation.StillGrows;

    // Of a rule that is known altogether, nothing begins in a round.
    [Rule]
    static Facts<LeafOf> Itself(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.StillGrows && part.Of.Kind is >= NodeKind.Unit and <= NodeKind.Rule && CanBeLeaf(part.Part) select new LeafOf(part.Part, part.Part);

    [Rule]
    static Facts<LeafOf> Below(Table<Inside> parts) =>
        from part in parts.Rows where Shaping.IsRelation(part.Of.Kind) && CanBeLeaf(part.Part) from leaf in part.Of.LeafOf select new LeafOf(part.Part, leaf);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class SettlingRows
{
    [Rule] static Facts<SettledBy> OfLeaf(Table<GivenBy> variables) => from one in variables from leaf in one.Relation.LeafOf select new SettledBy(one.Variable, leaf);

    [Rule]
    static Facts<SettledBy> OfNew(Table<GivenBy> variables) => from one in variables where one.Relation.Kind == NodeKind.Scan && one.Relation.StillGrows select new SettledBy(one.Variable, one.Relation);

    /// <summary>What a variable stands for that a relation gives which is not known yet.</summary>
    internal static Ref<Node>? DefinitionOf(Ref<Node> relation) =>
        !relation.StillGrows ? null : relation.Kind == NodeKind.Let ? relation.Third : relation.Kind == NodeKind.Present ? relation.Second : null;

    [Rule]
    static Facts<SettledBy> OfDefinition(Table<GivenBy> variables) =>
        from one in variables from definition in DefinitionOf(one.Relation) from leaf in definition.SettledBy select new SettledBy(one.Variable, leaf);

    [Rule]
    static Facts<SettledBy> OfParts(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind <= NodeKind.SetIsUnknown && part.Of.Owner.In.IsRepeat from leaf in part.Part.SettledBy select new SettledBy(part.Of, leaf);

    /// <summary>Whether a column of a growing fact is its value, which may still change.</summary>
    static bool IsValue(Ref<Node> column) =>
        column.Declared is { } table && table.Keys < table.Columns.Count && table.Combine != Combining.Only && table.Columns.At(table.Keys) is { } value && value.Name == column.Name;

    [Rule]
    static Facts<IsUnsettled> Itself(Table<Node> nodes) =>
        from node in nodes.Rows where node.GrownOf is not null && (node.Kind == NodeKind.FactOf || (node.Kind == NodeKind.ColumnOf && IsValue(node))) select new IsUnsettled(node);

    [Rule]
    static Facts<IsUnsettled> OfRowsGoneOver(Table<GivenBy> variables) =>
        from one in variables where one.Relation.StillGrows && Shaping.GoesOver(one.Relation.Kind) select new IsUnsettled(one.Variable);

    [Rule]
    static Facts<IsUnsettled> ByDefinition(Table<GivenBy> variables) =>
        from one in variables from definition in DefinitionOf(one.Relation) where definition.IsUnsettled select new IsUnsettled(one.Variable);

    [Rule] static Facts<IsUnsettled> ByParts(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind <= NodeKind.SetIsUnknown && part.Part.IsUnsettled select new IsUnsettled(part.Of);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class NamingSets
{
    [Rule]
    static Facts<IsGrowingSet> Itself(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.FactOf && node.GrownOf is not null from set in node.Declared where set.Combine == Combining.Union select new IsGrowingSet(node);

    [Rule]
    static Facts<IsGrowingSet> ByNames(Table<GivenBy> variables) => from one in variables from set in Computing.NamedBy(one.Relation) where set.IsGrowingSet select new IsGrowingSet(one.Variable);

    [Rule]
    static Facts<IsGrowingSet> ByParts(Table<Inside> parts) =>
        from part in parts.Rows where part.Part.IsGrowingSet && (part.Of.Kind == NodeKind.Choose || (part.Of.Kind is NodeKind.Some or NodeKind.ValueOf && part.Role == 0)) select new IsGrowingSet(part.Of);
}

[Repeat(BoundedBy = "how deep rules are")]
static class Descending
{
    [Rule]
    static Facts<IsFirst> OfRules(Table<Owner> rules) =>
        from rule in rules.Rows where rule.Kind == OwnerKind.Rule && rule.In.IsRepeat from relation in rule.Root.First select new IsFirst(relation);

    [Rule]
    static Facts<IsFirst> OfInputs(Table<Node> nodes) =>
        from node in nodes.Rows where node.IsFirst && Shaping.IsStep(node.Kind) && !node.IsKnownBefore from input in node.First select new IsFirst(input);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class SourcingSets
{
    [Rule] static Facts<SetSource> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.FactOf select new SetSource(node, node);

    // A variable stands for what it is defined as, a choice between sets of one fact for either, and a value that is there for what is inside of it.

    [Rule]
    static Facts<SetSource> ByNames(Table<Node> nodes, Table<SetSource> found) =>
        from given in nodes.Rows
        where given.Kind is NodeKind.Let or NodeKind.Present
        from variable in given.Kind == NodeKind.Let ? given.Second : given.Third
        from set in Computing.NamedBy(given)
        join source in found on set equals source.Node
        select new SetSource(variable, source.Is);

    [Rule]
    static Facts<SetSource> ByParts(Table<Inside> parts, Table<SetSource> found) =>
        from part in parts.Rows
        where (part.Of.Kind == NodeKind.Choose && part.Role == 1) || (part.Of.Kind is NodeKind.Some or NodeKind.ValueOf && part.Role == 0)
        join source in found on part.Part equals source.Node
        select new SetSource(part.Of, source.Is);

    [Rule]
    static Facts<IsListSet> Lists(Table<Node> nodes, Table<SetSource> found) =>
        from members in nodes.Rows
        where members.Kind == NodeKind.Members
        from set in members.Second
        join source in found on set equals source.Node
        where source.Is.GrownOf is not null
        select new IsListSet(members);
}

[Repeat(BoundedBy = "how deep rules are")]
static class Coming
{
    /// <summary>Whether a way goes on to what a relation is part of. It ends at the rule.</summary>
    static bool IsOnWay(NodeKind kind) => Shaping.IsRelation(kind) || kind == NodeKind.Rule;

    [Rule] static Facts<ComesFrom> FromLeaf(Table<Inside> parts) => from part in parts.Rows where part.Part.IsBegun && IsOnWay(part.Of.Kind) select new ComesFrom(part.Of, part.Part);

    [Rule]
    static Facts<ComesFrom> FromStep(Table<Inside> parts) =>
        from part in parts.Rows where Shaping.IsRelation(part.Part.Kind) && IsOnWay(part.Of.Kind) from leaf in part.Part.ComesFrom select new ComesFrom(part.Of, leaf);
}
