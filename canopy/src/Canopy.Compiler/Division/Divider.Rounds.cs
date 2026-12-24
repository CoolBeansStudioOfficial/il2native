using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>Takes over what Canopy's own rules made of a repeat.</summary>
sealed partial class Divider
{
    /// <summary>The numbers of growing tables that rules name by theirs.</summary>
    readonly Dictionary<int, int> grownAs = [];

    /// <summary>For the rules of a repeat, by the numbers of their nodes and of their owners: which of the rules it is whose cost is told, or -1.</summary>
    readonly Dictionary<int, int> costs = [], costsOf = [];

    /// <summary>The rows of relations that C# divides, by the numbers of their nodes.</summary>
    readonly Dictionary<int, Frame> foreign = [];

    int GrownAs(int number) => grownAs.TryGetValue(number, out var known) ? known : grownAs[number] = grownFacts++;

    /// <summary>Adds the commands of a repeat, and takes over the tables that it leaves.</summary>
    void Take(PlanDivision.Step step)
    {
        foreach (var (owner, node, rule, isHelper) in step.Rules)
        {
            costs[node] = costsOf[owner] = isHelper ? -1 : rules.Count;
            if (!isHelper) rules.Add((rule.Name, Count(), RowNumber, step.Flows.Count > 0 ? One : Count()));
        }

        // What there are no rules for is all before the loop. Everything in a repeat is merged.
        var wasMerged = isMerged;
        isMerged = true;
        foreach (var number in step.Foreign)
        {
            foreign[number] = Rows((Relation)divided!.Parts[number], VariablesOf([divided.RuleOf(number)]));
            named[new(Parameter.RelationRows, number, 0)] = foreign[number].Rows;
        }

        isMerged = wasMerged;
        Add(step);
        foreach (var left in step.Left)
        {
            var fact = (FactTable)divided!.Declared[divided.Grown[left.Fact.Index]];
            produced[fact.Name] = [(NumberOf(step.Partition, left.Rows), ColumnsAt(step.Partition, left.First, fact))];
            if (fact.Nesting > 0) nestings[fact.Name] = NumberOf(step.Partition, left.First with { Part = Unfolding.DepthPart });
            if (left.IsInOrder) finished.Add(fact.Name);
        }

        foreach (var fact in step.Grows) layouts.Tables.Remove(divided!.Declared[divided.Grown[fact]].Name);
    }

    /// <summary>The columns of a fact that a command makes, or changes.</summary>
    IReadOnlyList<int> ColumnsAt(int partition, Label first, FactTable fact) =>
        [.. fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => NumberOf(partition, first with { Part = Labels.PartOf(column, leaf) })))];

    /// <summary>Says where a growing table is, which its first merge makes.</summary>
    void PlaceGrown(ILookup<Parameter, Argument> given)
    {
        int Of(Parameter parameter) => given[parameter].Single() is { Value.Is: Giving.NewColumn or Giving.NewCount } made ? named[NameOf(made)] : -1;
        var number = given[Parameter.MergeFact].Single().Value.Number;
        var fact = (FactTable)divided!.Declared[divided.Grown[number]];
        var columns = SourcesOf(fact, [.. given[Parameter.MergeKnown].Select(k => named[NameOf(k)])]).ConvertAll(s => s.Columns);
        news[fact.Name] = (Of(Parameter.MergeNew), Of(Parameter.MergeChanged));
        layouts.Tables.Add(fact.Name, new(fact, Of(Parameter.MergeKnownRows), columns)
        {
            Grown = GrownAs(number),
            Index = Of(Parameter.MergeIndex),
            First = Of(Parameter.MergeFirst),
            Count = Of(Parameter.MergeCount),

            // A set's first member is its place in the table, where the key says whose it is.
            Owners = columns[0][0],
            Next = Of(Parameter.MergeNext),
            Stamps = Of(Parameter.MergeStamps),
            Slots = Of(Parameter.MergeSlots),
            Nesting = fact.Nesting > 0 ? named[NameOf(given[Parameter.MergeKnown].Last())] : -1,
            Held = [.. given[Parameter.MergeHeld].Select(h => h.Value.Is == Giving.NewColumn ? named[NameOf(h)] : -1)],
        });
    }

    /// <summary>What says which facts of a growing table are new.</summary>
    readonly Dictionary<string, (int New, int Changed)> news = [];

    /// <summary>Goes over the rows that refer to the one that a new fact is about.</summary>
    Goes RowsFor(int partition, FactOf read, int number)
    {
        var (reference, leaf, _) = divided!.Reads[number];
        var all = FrameOf(partition, leaf).Variables;
        if (named.TryGetValue(new(Parameter.ChainHeads, Times.BeforeNodes(8, reference, 0), 0), out var heads))
        {
            var (word, next) = (named[new(Parameter.ChainWords, Times.BeforeNodes(8, reference, 0), 1)], named[new(Parameter.ChainNext, Times.BeforeNodes(8, reference, 0), 0)]);
            return new(null, w => w.Along(heads, next, [NewRow(w, read, number)]), (w, at) =>
            {
                w.Require(w.Op(BinaryKind.Equal, w.ColumnAt(word, at), NewRow(w, read, number)));
                w.Attach(all, at);
            }, (w, at) => w.Attach(all, at), w => w.FirstOf(heads, [NewRow(w, read, number)]), next);
        }

        var place = Times.AfterNodes(0, reference, 1);
        var (start, members) = (named[new(Parameter.GatherStart, place, 0)], named[new(Parameter.GatherMembers, place, 0)]);
        void Attach(KernelWriter w, Leaf row) => w.Attach(all, w.ColumnAt(members, row));
        return new(w => BucketOf(w, start, NewRow(w, read, number)), null, Attach, Attach);
    }

    /// <summary>The row that an expression refers to. A reference that is missing may be anything here, because the rule itself will drop its row.</summary>
    Leaf ReferenceOf(KernelWriter w, int partition, Expr reference, int number)
    {
        var (rule, leaf) = divided!.References[number];
        DefineFor(w, reference, rule.Rows, FrameOf(partition, leaf).Variables.Keys);
        return w.Evaluate(reference).Only;
    }

    /// <summary>A kernel that counts the rows of several parts that something is true of.</summary>
    KernelReads CountParts(int partition, Label body, int numbers, int rows, Func<KernelWriter, IReadOnlyList<PlanDivision.Does>, IReadOnlyList<int>, IReadOnlyList<Leaf>> run)
    {
        var parts = divided!.Counted[(partition, body.Of)].Select((part, i) =>
            (NumberOf(partition, part.Rows), (Action<KernelWriter>)(w => w.CountRow(run(w, [.. divided.Bodies[(partition, part.Body)]], [.. divided.Handed[(partition, part.Body)].Select(l => NumberOf(partition, l))])[0], numbers, i)))).ToList();
        return isGpu ? card.AddCount(parts, numbers, rows) : cpu.AddSweep(parts, [numbers], isCount: true);
    }

    Leaf IsNegative(KernelWriter w, Expr amount, int number, int row)
    {
        var there = new Dictionary<int, Source>();
        if (row >= 0) there.Add(((Local)divided!.Parts[row]).Id, new(((Local)divided.Parts[row]).Type, []));
        w.Bind(there);
        DefineFor(w, amount, divided!.RuleOf(number).Rows, there.Keys);
        return w.Op(BinaryKind.Less, w.Evaluate(amount).Only, w.Constant(((PrimitiveType)amount.Type).Kind, "0"));
    }

    /// <summary>The variables of the row that is new, or that a new fact is about.</summary>
    void BindNew(KernelWriter w, object read, int number)
    {
        if (read is Scan scan)
        {
            w.Bind(new Dictionary<int, Source> { [scan.Row.Id] = new(scan.Row.Type, isAtOnce ? [] : [news[scan.Table].New]) });
            return;
        }

        var row = (Local)((FactOf)read).Row;
        w.Attach(new Dictionary<int, Source> { [row.Id] = new(row.Type, []) }, NewRow(w, (FactOf)read, number));
    }

    /// <summary>The row that something new is about: a fact, or a set's member if the set is only gone through.</summary>
    /// <param name="number">The number of the node that reads it.</param>
    Leaf NewRow(KernelWriter w, FactOf read, int number) =>
        isAtOnce ? w.Column(layouts.Tables[read.Fact].Columns[0][0]) : divided!.Reads[number].IsOnlyGoneThrough ? w.ColumnAt(layouts.Tables[read.Fact].Columns[0][0], w.Column(news[read.Fact].New)) : w.Column(news[read.Fact].Changed);

    void DefineMember(KernelWriter w, Members members)
    {
        var set = ((FactOf)members.Set).Fact;
        var member = new Source(members.Member.Type, layouts.Tables[set].Columns[((FactTable)layouts.Tables[set].Table).Keys]);
        w.Define(members.Member.Id, isAtOnce ? w.Read(member) : w.ReadAt(member, w.Column(news[set].New)));
    }

    /// <summary>The fact that is about the row at hand, if there is one.</summary>
    IEnumerable<Leaf> FactInOrder(KernelWriter w, string fact)
    {
        var layout = layouts.Tables[fact];
        w.Require(IsRow(w, w.Column(layout.Index)));
        return layout.Columns.SelectMany(c => c).Select(c => w.ColumnAt(c, w.Column(layout.Index), storage[c] == 'w' ? Primitive.I64 : Primitive.I32));
    }
}
