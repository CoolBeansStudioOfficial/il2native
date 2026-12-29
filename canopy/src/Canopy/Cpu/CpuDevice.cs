using Canopy.Parallel;

namespace Canopy.Cpu;

/// <summary>The processor, running generated C# over columns.</summary>
sealed class CpuDevice(Workers workers) : Device
{
    readonly KeptArrays kept = new();

    public override string Name => workers.Count == 1 ? "single core" : $"{workers.Count} cores";

    internal override bool RunsSolutions => true;

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options)
    {
        var arrays = kept.Take();
        var result = new CpuRun(program, workers, options, arrays).Execute(input);
        if (result.Status != RunStatus.Done) return result;
        kept.GiveBack(arrays);
        return result with { TakesBack = kept.Return };
    }
}
