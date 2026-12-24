using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Tree = Canopy.Compiler.Rules.Tree;

namespace Canopy.Compiler.Division;

/// <summary>The kernels of trees. What they do is said by <see cref="TreeLines"/>.</summary>
sealed partial class Divider
{
    /// <summary>Adds the kernel of a command of a tree.</summary>
    /// <param name="n">The number of the tree among all nodes.</param>
    /// <param name="number">That of the command.</param>
    KernelReads Solve(Relation tree, int partition, PlanDivision.Told told, int n, int number, CommandKind command, int rows, IReadOnlyList<int> writes, IReadOnlyList<int> changes, int numbers)
    {
        void Do(KernelWriter w) => Tell(w, partition, told);
        void Count(KernelWriter w) => w.CountRow(Tell(w, partition, told)[0], numbers, 0);
        int Of(Parameter parameter, int by) => named[new(parameter, Times.Of(n, by), 0)];
        return command switch
        {
            CommandKind.Apply => isGpu ? card.Add(Do, writes, rows) : cpu.Add(Do, writes),
            CommandKind.Update => isGpu ? card.AddStage(Do, [], rows, changes, isShared: number == Tree.UpClimb) : cpu.Add(Do, changes, isUpdate: true),
            CommandKind.Count when isGpu => card.AddCount([(rows, Count)], numbers, rows),
            CommandKind.Count => cpu.AddSweep([(rows, Count)], [numbers], isCount: true),
            CommandKind.Climb => AddClimb(),
            CommandKind.Ascend => AddAscend(),
            CommandKind.Rise => AddRise(),
            _ => throw new NotSupportedException(command.ToString()),
        };

        // The CPU's commands that go along each chain once. Their kernels have parts. See the end of TreeLines.

        KernelReads AddClimb()
        {
            var down = tree as SolveDown;
            var type = down?.Start.Type;
            return cpu.AddClimb(
                named[Tree.Links(n)], Of(Parameter.ClimbDone, Tree.Once), down is null ? writes : ValueColumns(tree, n, 1), writes, type is null ? [Primitive.I32, Primitive.I32] : layouts.Leaves(type),
                w => [.. Tell(w, partition, told, 0).Select(w.Keep)],
                (w, known) => type is null ? Tell(w, partition, told, 1, [.. known.Select(k => new Value(new PrimitiveType(Primitive.I32), [k]))]) : Tell(w, partition, told, 1, new Value(type, known)));
        }

        KernelReads AddRise()
        {
            var known = Together(layouts, (SolveUp)tree)!.Value;
            return cpu.AddRise(
                named[Tree.Links(n)], Of(Parameter.RiseWords, Tree.Once), writes, known.States, known.All, known.Start, (w, state) => Tell(w, partition, told, 1, new Value(new PrimitiveType(Primitive.I32), [state]))[0]);
        }

        KernelReads AddAscend()
        {
            var type = ((SolveUp)tree).Start.Type;
            return cpu.AddAscend(
                named[Tree.Links(n)], Of(Parameter.AscendWaits, Tree.Once), Of(Parameter.GatherStart, Tree.Second), Of(Parameter.GatherMembers, Tree.Second), ValueColumns(tree, n, 1), writes, layouts.Leaves(type),
                w => [.. Tell(w, partition, told, 0).Select(w.Keep)], (w, soFar, child) => Tell(w, partition, told, 1, new(type, soFar), new(type, child)), (w, state) => Tell(w, partition, told, 2, new Value(type, state)));
        }
    }

    /// <summary>The columns of a value that a tree gives each row on the CPU, where one core goes along each chain.</summary>
    IReadOnlyList<int> ValueColumns(Relation tree, int n, int value)
    {
        var (kind, type) = tree is SolveDown down ? (NodeKind.SolveDown, down.Start.Type) : (NodeKind.SolveUp, ((SolveUp)tree).Start.Type);
        return [.. layouts.Storage(type).Select((_, leaf) => named[Tree.Value(kind, n, true, false, value, leaf)])];
    }
}
