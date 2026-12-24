using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Expand = Canopy.Compiler.Plan.Expand;
using Task = Canopy.Compiler.Rules.Task;

namespace Canopy.Compiler.Division;

/// <summary>
/// Takes over what Canopy's own rules made of a step. Here the names of columns and row counts become numbers, and what bodies do is recorded.
/// </summary>
sealed partial class Divider
{
    readonly PlanDivision? divided;

    /// <summary>The numbers of columns and of row counts that rules named.</summary>
    readonly Dictionary<Label, int> named = [];

    /// <summary>
    /// The number of something that rules name. What is said of a table is where the table is now, whoever made it. So rules read what C# makes
    /// by the names that a table has, and C# reads what rules make through the same layouts.
    /// </summary>
    int NumberOf(Label label, IReadOnlyList<string> tables) => label.As switch
    {
        Parameter.One => One,
        Parameter.Never => never,
        Parameter.RowNumber => RowNumber,
        Parameter.TableRows => layouts.Tables[tables[label.Of]].Rows,
        Parameter.PlaceIsThere => ReducedOf(Fact(tables[label.Of])).IsThere,
        Parameter.PlaceValue => ReducedOf(Fact(tables[label.Of])).Values.SelectMany(v => v.Columns).ElementAt(label.Part),
        _ => named[label],
    };

    /// <summary>Adds the commands of a rule, and says what they make of its fact.</summary>
    (int Rows, IReadOnlyList<int> Columns) Take(PlanDivision.Step step, FactTable fact)
    {
        Take(step);
        var made = step.Made!.Value;
        return (NumberOf(made.Rows, step.Tables), [.. ColumnsOf(fact, part => named[made.First with { Part = part }])]);
    }

    /// <summary>What there is for each column of a fact, by <see cref="Labels.PartOf"/>.</summary>
    IEnumerable<int> ColumnsOf(FactTable fact, Func<int, int> of) => fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => of(Labels.PartOf(column, leaf))));

    /// <summary>Adds the commands of a solution, and remembers where its results are.</summary>
    void Take(PlanDivision.Step step, Solved solved)
    {
        Take(step);
        foreach (var result in step.Results)
        {
            int Of(int field, int place) => named[new(Parameter.AlongResults, result.At.At, Labels.InRecord(result.Number, field, place))];
            var rule = solved.Results[result.Number];
            Keep(rule, result.Goes, Of(1, 0), result.Goes == Landing.Bytes ? Of(3, 0) : RowNumber, result.Goes is Landing.Next or Landing.Every ? [.. ColumnsOf(Fact(((Emit)rule.Output).Fact), part => Of(2, part))] : [], result.IsFinal);
        }
    }

    /// <summary>What something is called that a command makes for one of its arguments.</summary>
    static Label NameOf(Argument argument) =>
        new(argument.As, argument.At.Inside > 0 ? argument.At.Inside : argument.At.At, argument.Field == 0 ? argument.Place : Labels.InRecord(argument.Item, argument.Field, argument.Place));

    /// <summary>Adds the commands that rules made for a step.</summary>
    void Take(PlanDivision.Step step)
    {
        // Everything gets its number first, because a kernel may be for several commands.
        foreach (var command in step.Commands)
            foreach (var argument in step.Arguments[command.At])
                if (argument.Value.Is is Giving.NewColumn or Giving.NewCount)
                    named.Add(
                        NameOf(argument),
                        argument.Value.Is == Giving.NewCount ? Count() : Column(argument.Value.Stored switch { Stored.Wide => 'w', Stored.Text => 'b', _ => 'n' }));
        var storing = new Dictionary<Label, KernelReads>();
        var inside = new List<MadeCommand>();
        foreach (var command in step.Commands)
        {
            var (_, count, lists) = CommandTables.Forms[(int)command.Do];
            var arguments = new object?[count];
            foreach (var list in lists) arguments[(int)list % 32] = new List<int>();
            KernelReads reads = default;
            foreach (var argument in step.Arguments[command.At])
            {
                var (value, place) = (argument.Value, (int)argument.As % 32);
                object? given = value.Is switch
                {
                    Giving.Column or Giving.Count => NumberOf(value.Label, step.Tables),
                    Giving.NewColumn or Giving.NewCount => named[NameOf(argument)],
                    Giving.Number => value.Number,
                    Giving.True => true,
                    Giving.False => false,
                    Giving.Null => null,
                    Giving.Kernel => Kernel(command, value, ref reads),
                    Giving.States => ValuesOf((Solved)step.Bodies[new(Parameter.AlongKernel, command.At.At, 0)].Single().Node),
                    Giving.Rounds => (Parallel.Rounds)value.Number,
                    Giving.FormsLoop => FormsLoop(step.Tables[argument.Table!.Index]),
                    Giving.Record or Giving.List => new List<int>(),
                    Giving.ColumnsRead => reads.Columns,
                    Giving.CountsRead => reads.Counts,
                    _ => throw new NotSupportedException(value.Is.ToString()),
                };
                if (argument.Field > 0 || value.Is == Giving.Record) AddField((List<object[]>)(arguments[place] = arguments[place] as List<object[]> ?? []), argument, given!);
                else if (value.Is == Giving.List) (arguments[place] = arguments[place] as List<IReadOnlyList<int>> ?? []).Add(new List<int>());
                else if (argument.Place > 0 && arguments[place] is List<IReadOnlyList<int>> lists) ((List<int>)lists[^1]).Add((int)given!);
                else if (argument.Place > 0) ((List<int>)arguments[place]!).Add((int)given!);
                else arguments[place] = given;
            }

            if (command.Do == CommandKind.Loop)
            {
                commands.Add(new(CommandKind.Loop, -1, now, arguments[..2], inside = []));
                continue;
            }

            // What is in a loop comes after it.
            var all = commands;
            if (command.At.Inside > 0) commands = inside;
            Command(command.Do, arguments);
            commands = all;
        }

        // The fields of a record come one after another, and what is in a list after the list.
        static void AddField(List<object[]> records, Argument argument, object given)
        {
            if (argument.Field == 0) records.Add([]);
            else if (argument.Place > 0) ((List<int>)records[^1][^1]).Add((int)given);
            else records[^1] = [.. records[^1], given];
        }

        int Kernel(Command command, Handed kernel, ref KernelReads reads)
        {
            var tasks = step.Bodies[kernel.Label].ToList();
            IReadOnlyList<int> Writes(Command of) => [.. step.Arguments[of.At].Where(a => a.Value.Is == Giving.NewColumn && a.Place > 0).Select(a => named[NameOf(a)])];
            var writes = Writes(command);
            var rows = step.Arguments[command.At].Where(a => a.Value.Is == Giving.Count).Select(a => NumberOf(a.Value.Label, step.Tables)).First();
            var (columns, counts) = (KernelForm)kernel.Number switch
            {
                KernelForm.Each when isGpu => card.Add(w => w.StoreAt(writes, Do(w, tasks), w.Current), writes, rows),
                KernelForm.Each => cpu.Add(w => w.StoreAt(writes, Do(w, tasks), w.Current), writes),
                KernelForm.Stage => card.AddStage(w => w.StoreAt(writes, Do(w, tasks), w.Current), writes, rows),
                KernelForm.Stream => cpu.AddStream(w => Do(w, tasks), writes, []),
                KernelForm.Compact => cuda!.AddCompact(w => Do(w, tasks), writes, rows),
                KernelForm.Counting => Emplace(writes[0], out storing),
                KernelForm.Storing => storing[kernel.Label],
                KernelForm.Change or KernelForm.SharedChange or KernelForm.Tree or KernelForm.Count => Climb(),
                KernelForm.Each when tasks is [{ Do: Task.Solve }] => Climb(),
                KernelForm.Along or KernelForm.Measure => Along(command, (Solved)tasks.Single().Node, kernel.Number == (int)KernelForm.Measure),
                _ => throw new NotSupportedException(((KernelForm)kernel.Number).ToString()),
            };
            reads = reads.Columns is null ? new(columns, counts) : new(reads.Columns.With(columns), reads.Counts.With(counts));
            return kernels++;

            KernelReads Climb()
            {
                var ((_, tree, at), count) = (tasks[0], step.Arguments[command.At].FirstOrDefault(a => a.As == Parameter.CountNumbers));
                return Solve(
                    (Relation)tree, at, kernel.Label.Of - Times.Of(at, 0), command.Do, rows, writes, [.. step.Arguments[command.At].Where(a => a.As == Parameter.UpdateChanges).Select(a => NumberOf(a.Value.Label, step.Tables))],
                    command.Do == CommandKind.Count ? named[NameOf(count)] : -1);
            }

            KernelReads Along(Command command, Solved solved, bool isMeasure) => AddAlong(
                solved, [.. step.Results.Select(r => (r.Goes, (IReadOnlyList<int>)[.. step.Arguments[command.At].Where(a => a.Item == r.Number && a.Field == 2 && a.Place > 0).Select(a => named[NameOf(a)])]))], NoVariables,
                [.. step.Arguments[command.At].Where(a => a.As == Parameter.AlongChanges && a.Place > 0).Select(a => NumberOf(a.Value.Label, step.Tables))], isMeasure);

            // Both kernels have the same body, and are made together.
            KernelReads Emplace(int sizes, out Dictionary<Label, KernelReads> second)
            {
                var other = step.Commands.First(c => step.Arguments[c.At].Any(a => a.Value.Is == Giving.Kernel && a.Value.Number == (int)KernelForm.Storing && a.Value.Label == kernel.Label));
                var (counting, stores) = card.AddEmplace(w => Do(w, tasks), Writes(other), sizes, rows);
                second = new(storing) { [kernel.Label] = stores };
                return counting;
            }
        }

        // What a body does, and what it gives.
        IReadOnlyList<Leaf> Do(KernelWriter w, IReadOnlyList<(Task Do, object Node, int Number)> tasks)
        {
            // Finds the row that this one came from.
            var members = new Dictionary<object, Leaf>(ReferenceEqualityComparer.Instance);
            var row = w.Current;
            foreach (var (_, node, number) in tasks.Where(t => t.Do is Task.Enter or Task.At).Reverse())
            {
                var place = Times.Of(number, Routing.ExpandedBy);
                members.Add(node, w.ColumnAt(named[new(Parameter.ExpandRow, place, 0)], row));
                row = w.ColumnAt(named[new(Parameter.ExpandOwner, place, 0)], row);
            }

            if (members.Count > 0) w.Origin = row;
            IReadOnlyList<Leaf> given = [];
            foreach (var (task, node, _) in tasks)
                switch (task)
                {
                    case Task.Bind: w.Bind(node is Scan scan ? new Dictionary<int, Source> { [scan.Row.Id] = new(scan.Row.Type, []) } : NoVariables); break;
                    case Task.Run: StepOf((Relation)node).Run!(w); break;
                    case Task.Define: StepOf((Relation)node).Define!(w); break;
                    case Task.GoOver:
                        var over = StepOf((Relation)node).Goes!;
                        var (from, number) = over.Range!(w);
                        over.Enter(w, w.Over(from, number));
                        break;
                    case Task.Enter: StepOf((Relation)node).Goes!.Enter(w, members[node]); break;
                    case Task.At: StepOf((Relation)node).Goes!.Define(w, members[node]); break;
                    case Task.StoreRange:
                        var (start, count) = StepOf((Relation)node).Goes!.Range!(w);
                        given = [start, count];
                        break;
                    case Task.GiveFact: given = [.. ((Emit)node).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))]; break;
                    default: throw new NotSupportedException(task.ToString());
                }

            return given;
        }
    }
}
