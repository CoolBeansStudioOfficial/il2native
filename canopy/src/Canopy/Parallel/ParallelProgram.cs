using System.ComponentModel;
using Canopy.Cpu;

namespace Canopy.Parallel;

/// <summary>What Canopy generates for a pipeline's parallel back ends when the pipeline is built.</summary>
/// <param name="CpuSchedule">The commands of the CPU back end.</param>
/// <param name="Tables">Says which type each table of the schedule has.</param>
/// <param name="Cpu">The kernels of the CPU back end, by number.</param>
/// <param name="WebGpu">The kernels of the WebGPU back end, by number.</param>
/// <param name="WebGpuSchedule">Its commands. It divides the plan in its own way, but has the same inputs and facts in the same order.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ParallelProgram(
    Schedule CpuSchedule, Action<FinishedTables> Tables, IReadOnlyList<CpuKernel> Cpu, IReadOnlyList<string> WebGpu, Schedule WebGpuSchedule);
