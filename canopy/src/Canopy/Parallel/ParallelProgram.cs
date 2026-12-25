using System.ComponentModel;
using Canopy.Cpu;

namespace Canopy.Parallel;

/// <summary>What Canopy generates for a pipeline's parallel back ends when the pipeline is built.</summary>
/// <param name="CpuSchedule">The commands of the CPU back end.</param>
/// <param name="Tables">Says which type each table of the schedule has.</param>
/// <param name="Cpu">The kernels of the CPU back end, by number.</param>
/// <param name="WebGpu">The kernels of the WebGPU back end, by number.</param>
/// <param name="WebGpuSchedule">Its commands. It divides the plan in its own way, but has the same inputs and facts in the same order.</param>
/// <param name="Cuda">The kernels of the CUDA back end, by number, as PTX.</param>
/// <param name="CudaSchedule">Its commands. It too divides the plan in its own way.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ParallelProgram(
    Schedule CpuSchedule, Action<FinishedTables> Tables, IReadOnlyList<CpuKernel> Cpu, IReadOnlyList<string> WebGpu, Schedule WebGpuSchedule,
    IReadOnlyList<string> Cuda, Schedule CudaSchedule)
{
    /// <summary>What a solved program takes for granted of its input. Without it, the unsolved one runs.</summary>
    public IReadOnlyList<Tiled> Assumes { get; init; } = [];

    /// <summary>
    /// Whether the kernels for processors ask a lookup where its rows begin, so that it may find keys in one table instead of lists.
    /// Kernels that read those places from the column, as an earlier compiler's do, need the lists.
    /// </summary>
    public bool KeyTables { get; init; }
}

/// <summary>Says that ranges cover a table exactly, each beginning where the one before it ended.</summary>
/// <param name="Owner">The position of the table that has the ranges.</param>
/// <param name="Column">The column of their starts. Their counts are in the next.</param>
/// <param name="Table">The position of the table they cover, or -1 for bytes.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record Tiled(int Owner, int Column, int Table)
{
    internal bool Holds(InputColumns input)
    {
        var owner = input.Tables[Owner];
        var (starts, counts, next) = ((int[])owner[Column], (int[])owner[Column + 1], 0);
        for (var i = 0; i < owner.Rows; i++)
        {
            if (counts[i] > 0 && starts[i] != next) return false;
            next += counts[i];
        }

        return next == (Table < 0 ? input.Bytes!.Length : input.Tables[Table].Rows);
    }
}
