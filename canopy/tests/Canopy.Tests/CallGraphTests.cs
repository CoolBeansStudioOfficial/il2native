using Canopy;
using Canopy.Examples.Calls;

namespace CanopyTests;

public class CallGraphTests
{
    [Fact]
    public void Reachability_and_ownership_over_Roslyn_are_right_on_every_device()
    {
        var runs = new CallGraphRuns();
        var (reachable, inRounds, byTree, byGroup) = (runs.Reachable(), runs.InRounds(), runs.ByTree(), runs.ByGroup());
        var (reached, called, made) = runs.Reach();
        var owned = runs.Own();
        Assert.True(reached.Length > 50_000 && owned.Length > 50_000, runs.Size);
        foreach (var device in Devices.Parallel.Prepend(Device.Scalar))
        {
            var first = Finished(() => Reachable.Run(reachable, device));
            Assert.Equal(reached, first.Reached.Select(r => r.Method.Index));
            Assert.Equal(called, first.Called.Select(r => r.Slot.Index));
            Assert.Equal(made, first.Made.Select(r => r.Class.Index));
            Assert.Equal(owned, Finished(() => OwnedInRounds.Run(inRounds, device)).Owned.Select(o => o.Parameter.Index));
            Assert.Equal(owned, Finished(() => OwnedByTree.Run(byTree, device)).Owned.Select(o => o.Parameter.Index));

            // The graphics cards cannot collapse groups yet.
            if (device is not Canopy.WebGpu.GpuDevice) Assert.Equal(owned, Finished(() => OwnedByGroup.Run(byGroup, device)).Owned.Select(o => o.Parameter.Index));
        }

        static O Finished<O>(Func<RunResult<O>> run) where O : class
        {
            RunResult<O> result;
            do result = run();
            while (result.Status is RunStatus.NeedsMoreRounds or RunStatus.NeedsMoreRoom);

            Assert.True(result.Status == RunStatus.Done, result.Problem);
            return result.Output!;
        }
    }
}
