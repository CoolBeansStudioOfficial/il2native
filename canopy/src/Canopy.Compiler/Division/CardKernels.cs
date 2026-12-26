using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>Whose kernels and commands a division makes.</summary>
public enum Target { Cpu, WebGpu, Cuda }

/// <summary>What a kernel reads: columns and row counts.</summary>
readonly record struct KernelReads(Reads Columns, Reads Counts);

/// <summary>The kernels that the back end of every target has.</summary>
abstract class TargetKernels
{
    /// <summary>Adds a kernel that computes columns row by row.</summary>
    public abstract KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows);

    /// <summary>Adds a kernel that goes over the rows of several parts, and counts for each those that its body finds something true of.</summary>
    public abstract KernelReads AddCount(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, int numbers, int rows);

    /// <summary>Adds a kernel that marks what is so before anything spreads.</summary>
    public abstract KernelReads AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts, int changed, int rows);

    /// <summary>Adds a kernel that lets what is new spread to the rows that wait for it.</summary>
    /// <param name="passing">How many lists of links there are that shortcuts can be found from. With any, the kernel goes along shortcuts too.</param>
    /// <param name="inRounds">Whether it has to go in rounds, where a kernel has another form without them.</param>
    public abstract KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing, int variant, bool inRounds);
}

/// <summary>What the kernels of a flow are made of.</summary>
sealed record FlowCall(
    IReadOnlyList<FlowFact> Facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> First, int Rules, Func<int> Control, PlanDivision.FlowArrangement Arranged, Canopy.Compiler.Rules.FlowTasks? Sizes,
    Func<int> Record);

/// <summary>
/// The kernels of a back end for graphics cards, each of which writes them in its own language and its own way. The divider
/// says only what they have to do.
/// </summary>
abstract class CardKernels : TargetKernels
{
    /// <summary>The kernels of a flow, and how many they are.</summary>
    public abstract (KernelReads Reads, int Kernels) AddFlow(FlowCall flow);

    /// <summary>Adds a kernel by which each row makes one or none, which only a card with CUDA has.</summary>
    public virtual KernelReads AddCompact(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int rows) => throw new NotSupportedException();

    /// <summary>Whether the last emplace also added a kernel that counts and stores in one pass, after the other two.</summary>
    public bool AddedOnePass { get; protected set; }

    /// <summary>
    /// Adds a kernel that may stop early at a row, or go over others for it. Without doing so, the row leaves nothing.
    /// </summary>
    /// <param name="writes">The columns with one entry for each row, which are zero unless the body stores something.</param>
    /// <param name="changes">Columns that exist already, in which the body changes something.</param>
    /// <param name="isShared">Whether threads work with what others change.</param>
    public abstract KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows, IReadOnlyList<int>? changes = null, bool isShared = false);

    /// <summary>Adds the kernels that make any number of rows from each: first how many, and then the rows.</summary>
    /// <param name="sizes">A column for how many, or for where they begin.</param>
    public abstract (KernelReads Counting, KernelReads Storing) AddEmplace(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int sizes, int rows);

    /// <summary>Whether a body may leave out rows, or go over others.</summary>
    public abstract (bool LeavesOut, bool GoesOver) IsPartial(Action<KernelWriter> body);

    /// <summary>Adds a kernel that makes rows findable by the words of a key. The script says how many rows and which is the first.</summary>
    public abstract KernelReads AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next);

    /// <summary>Adds a kernel that writes the links of some rows, for shortcuts.</summary>
    public abstract KernelReads AddLinks(Func<KernelWriter, IReadOnlyList<Leaf>> link);

    /// <summary>Adds the kernels of a fold.</summary>
    /// <param name="start">The state carried to the first row, as a number.</param>
    /// <param name="advance">Computes the next state and the amounts, from the number of the state.</param>
    /// <param name="finish">Makes a row's results too, from the state and the totals before it.</param>
    /// <param name="counted">For each result, which total counts its rows, or -1.</param>
    /// <param name="passes">The bodies of each of the passes, on a target that has several.</param>
    /// <returns>What the kernels read, and how many they are.</returns>
    public abstract (KernelReads Reads, int Kernels) AddFold(
        IReadOnlyList<Canopy.Compiler.Rules.FoldPass> passes,
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish);

    /// <summary>The finished kernels, once rules have written them.</summary>
    public abstract IReadOnlyList<string> Finish();
}
