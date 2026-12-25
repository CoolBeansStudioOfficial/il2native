using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>What the kernels of repeats do whose facts spread, by the numbers that <see cref="SpreadDividing"/> gives them.</summary>
sealed partial class Divider
{
    /// <summary>Adds the commands of a repeat whose facts spread, and remembers what it leaves.</summary>
    void TakeSpreading(PlanDivision.Step step)
    {
        Take(step);
        var first = step.Grows[0];
        foreach (var (i, (owner, _, rule, _)) in step.Rules.Index())
            rules.Add((rule.Name, named.TryGetValue(Spread.CountOf(first, i), out var count) ? count : -1, RowNumber, divided.WaitsOf[owner].Any() ? named[Spread.RoundsOf(first)] : One));
        foreach (var number in step.Grows) layouts.Tables.Remove(divided.Tables[divided.Grown[number]]);
        Leave(step);
    }

    /// <summary>Remembers the tables that a repeat leaves.</summary>
    void Leave(PlanDivision.Step step)
    {
        foreach (var made in step.Left)
        {
            var fact = (FactTable)divided.Declared[divided.Grown[made.Fact.Index]];
            produced[fact.Name] = [(NumberOf(step.Partition, made.Rows), [.. ColumnsOf(fact, part => NumberOf(step.Partition, made.First with { Part = part }))])];
            finished.Add(fact.Name);
        }
    }

    /// <summary>While facts spread, rules read them where they are.</summary>
    void PlaceSpreading(PlanDivision.Step step)
    {
        foreach (var number in step.Grows)
        {
            if (!named.TryGetValue(Spread.BitsOf(number), out var bits)) continue;
            var fact = (FactTable)divided.Declared[divided.Grown[number]];
            var columns = ColumnsFor(fact);
            if (named.TryGetValue(Spread.RowsAsFacts(number), out var rows)) columns = [.. columns.Select((column, i) => i == fact.Keys - 1 ? [rows] : column)];
            layouts.Tables.Add(fact.Name, new(fact, SpreadRows(fact), columns) { Bits = bits, Words = named.GetValueOrDefault(Spread.ValuesOf(number), -1) });
        }
    }

    /// <summary>Adds a kernel of such a repeat, of which rules have said all that it does.</summary>
    /// <param name="body">The name of its body.</param>
    KernelReads AddSpread(PlanDivision.Step step, Command command, PlanDivision.Does task, Label body, int rows, IReadOnlyList<int> writes, KernelForm form)
    {
        var (partition, first) = (step.Partition, step.Grows[0]);
        var told = divided.Tells[(partition, body)];
        var parts = divided.SpreadParts[(partition, body)].ToList();
        if (form == KernelForm.Link)
        {
            var (reads, counts) = card.AddLinks(w => Tell(w, partition, told));
            return new(reads, counts.With([NumberOf(partition, parts[0].Rows)]));
        }

        switch (task.Number)
        {
            case Spread.Waiting or Spread.Counts:
                var numbers = named[new(Parameter.CountNumbers, body.Of, 0)];
                var counted = parts.Select(p => (NumberOf(partition, p.Rows), (Action<KernelWriter>)(w => Tell(w, partition, told, p.Part)))).ToList();
                return isGpu ? card.AddCount(counted, numbers, rows) : cpu.AddSweep(counted, [numbers], isCount: true);

            // Some parts are there once for each of those that have made a fact before.
            case Spread.Mark:
                var marked = parts.SelectMany(p => p.Earlier < 0
                    ? [(NumberOf(partition, p.Rows), Marks(p.Part, -1))]
                    : produced[divided.Tables[p.Earlier]].Select((made, i) => (made.Rows, Marks(p.Part, i)))).ToList();
                return isGpu ? card.AddFirst(marked, Facts(), named[Spread.ChangedIn(first)], rows) : cpu.AddFirst(marked, Facts());

            case Spread.Push:
                var passed = step.Arguments[command.At].Count(a => a.As == Parameter.PushLinks && a.Value.Is == Giving.Kernel);
                return isGpu ? card.AddPush(Facts(), named[Spread.ChangedIn(first)], passed, divided.SpreadVariants[(partition, command.At.Step)], form == KernelForm.SpreadInRounds) : cpu.AddPush(Facts());

            default:
                void Give(KernelWriter w)
                {
                    if (Tell(w, partition, told) is { Count: > 0 } given) w.StoreAt(writes, given, w.Current);
                }

                return isGpu ? card.Add(Give, writes, rows) : cpu.Add(Give, writes);
        }

        Action<KernelWriter> Marks(int part, int of) => w =>
        {
            atHand = of;
            Tell(w, partition, told, part);
        };

        // The facts, with the rows that wait for each.
        IReadOnlyList<Spreading> Facts()
        {
            var uses = divided.SpreadUses[(partition, command.At.Step)].ToLookup(u => u.Fact);
            var numbered = divided.SpreadNumbers[(partition, command.At.Step)].ToDictionary(f => f.Fact);
            return [.. step.Grows.Select(number =>
            {
                var fact = (FactTable)divided.Declared[divided.Grown[number]];
                var next = Column(Spread.NewOf(number, isLater: false));
                return new Spreading(
                    SpreadRows(fact), named[Spread.BitsOf(number)], next < 0 ? [] : [next, named[Spread.NewOf(number, isLater: true)]],
                    [.. uses[number].Select(u => new Waiting(At(u.Start), At(u.Members), At(u.Target), u.Target.As != Parameter.Never ? null : w => Tell(w, partition, told, u.Read), u.IsOnlyWait))],
                    Column(Spread.ValuesOf(number)), numbered[number].IsLeast, numbered[number].Number, numbered[number].IsAwaited);
            })];
        }

        int At(Label name) => name.As == Parameter.Never ? -1 : NumberOf(partition, name);
        int Column(Label name) => named.GetValueOrDefault(name, -1);
    }

    // Facts that linked rows have together.

    /// <summary>The columns that say which group each row is in, for facts whose places are those of groups.</summary>
    readonly Dictionary<string, int> grouped = [];

    /// <summary>Adds the commands of such a repeat, and remembers what it leaves.</summary>
    void TakeUnited(PlanDivision.Step step)
    {
        Take(step);
        var fact = divided.Tables[divided.Grown[step.Grows[0]]];
        grouped.Remove(fact);
        foreach (var (_, _, rule, _) in step.Rules) rules.Add((rule.Name, -1, RowNumber, One));
        Leave(step);
    }

    /// <summary>What rules give goes to the places of groups while such a repeat is divided.</summary>
    void PlaceUnited(PlanDivision.Step step)
    {
        if (step.Grows is not [var number] || !named.TryGetValue(Unite.GroupOf(number), out var group)) return;
        grouped.Add(divided.Tables[divided.Grown[number]], group);
    }
}
