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
            var first = Finished(next => Reachable.Run(reachable, device, next));
            Assert.Equal(reached, first.Reached.Select(r => r.Method.Index));
            Assert.Equal(called, first.Called.Select(r => r.Slot.Index));
            Assert.Equal(made, first.Made.Select(r => r.Class.Index));
            Assert.Equal(owned, Finished(next => OwnedInRounds.Run(inRounds, device, next)).Owned.Select(o => o.Parameter.Index));
            Assert.Equal(owned, Finished(next => OwnedByTree.Run(byTree, device, next)).Owned.Select(o => o.Parameter.Index));
            Assert.Equal(owned, Finished(next => OwnedByGroup.Run(byGroup, device, next)).Owned.Select(o => o.Parameter.Index));
        }

        static O Finished<O>(Func<RunOptions?, RunResult<O>> run) where O : class
        {
            var result = run(null);
            while (result.Status != RunStatus.Done && result.Next is { } next) result = run(next);

            Assert.True(result.Status == RunStatus.Done, result.Problem);
            return result.Output!;
        }
    }
}
