using Canopy.Cpu;
using Canopy.Parallel;

namespace Canopy.Reference;

/// <summary>
/// Runs programs with nothing but the three <see cref="Primitives"/>. It is slow. It shows what each command means, and other back
/// ends are compared with it.
/// </summary>
/// <param name="isSolved">Whether it runs solved programs too, or only rules one by one.</param>
sealed class ReferenceDevice(int seed, bool isSolved = true) : Device
{
    public override string Name => isSolved ? "reference" : "reference, rule by rule";

    internal override bool RunsSolutions => isSolved;

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options) =>
        new ReferenceRun(program, new ShuffledPrimitives(seed), options).Execute(input);
}
