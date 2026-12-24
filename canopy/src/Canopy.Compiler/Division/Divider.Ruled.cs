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
        _ => named[label],
    };

    /// <summary>Adds the commands of a rule, and says what they make of its fact.</summary>
    (int Rows, IReadOnlyList<int> Columns) Take(PlanDivision.Step step, FactTable fact)
    {
        // Everything gets its number first, because a kernel may be for several commands.
        foreach (var command in step.Commands)
            foreach (var argument in step.Arguments[command.At])
                if (argument.Value.Is is Giving.NewColumn or Giving.NewCount)
                    named.Add(
                        new(argument.As, command.At.Inside > 0 ? command.At.Inside : command.At.At, argument.Place),
                        argument.Value.Is == Giving.NewCount ? Count() : Column(argument.Value.Stored switch { Stored.Wide => 'w', Stored.Text => 'b', _ => 'n' }));
        var storing = new Dictionary<Label, KernelReads>();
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
                    Giving.NewColumn or Giving.NewCount => named[new(argument.As, command.At.Inside > 0 ? command.At.Inside : command.At.At, argument.Place)],
                    Giving.Number => value.Number,
                    Giving.True => true,
                    Giving.False => false,
                    Giving.Null => null,
                    Giving.Kernel => Kernel(command, value, out reads),
                    Giving.ColumnsRead => reads.Columns,
                    Giving.CountsRead => reads.Counts,
                    _ => throw new NotSupportedException(value.Is.ToString()),
                };
                if (argument.Place > 0) ((List<int>)arguments[place]!).Add((int)given!);
                else arguments[place] = given;
            }

            Command(command.Do, arguments);
        }

        var (made, next) = (step.Made!.Value, 0);
        return (
            NumberOf(made.Rows, step.Tables),
            [.. fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => named[made.First with { Part = Labels.PartOf(column, leaf) }]))]);

        int Kernel(Command command, Handed kernel, out KernelReads reads)
        {
            var tasks = step.Bodies[kernel.Label].ToList();
            IReadOnlyList<int> Writes(Command of) => [.. step.Arguments[of.At].Where(a => a.Value.Is == Giving.NewColumn && a.Place > 0).Select(a => named[new(a.As, of.At.At, a.Place)])];
            var writes = Writes(command);
            var rows = step.Arguments[command.At].Where(a => a.Value.Is == Giving.Count).Select(a => NumberOf(a.Value.Label, step.Tables)).First();
            reads = (KernelForm)kernel.Number switch
            {
                KernelForm.Each when isGpu => card.Add(w => w.StoreAt(writes, Do(w, tasks), w.Current), writes, rows),
                KernelForm.Each => cpu.Add(w => w.StoreAt(writes, Do(w, tasks), w.Current), writes),
                KernelForm.Stage => card.AddStage(w => w.StoreAt(writes, Do(w, tasks), w.Current), writes, rows),
                KernelForm.Stream => cpu.AddStream(w => Do(w, tasks), writes, []),
                KernelForm.Compact => cuda!.AddCompact(w => Do(w, tasks), writes, rows),
                KernelForm.Counting => Emplace(writes[0], out storing),
                KernelForm.Storing => storing[kernel.Label],
                _ => throw new NotSupportedException(((KernelForm)kernel.Number).ToString()),
            };
            return kernels++;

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
