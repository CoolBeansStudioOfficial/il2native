using Canopy.Cuda;

namespace CanopyTests;

/// <summary>Section 3.5 of CANOPY.md: kernels are generated when a pipeline is built, not on a user's machine.</summary>
public class BuiltKernelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_assembly_carries_the_ptx_of_every_command(bool leavesOut)
    {
        var built = CudaBuilt.Read(leavesOut);
        var sources = CudaBuilt.Sources(leavesOut);
        Assert.Equal(sources.Count, built.Count);
        for (var i = 0; i < built.Count; i++) Assert.Equal(PtxWriter.Write(sources[i]), built[i]);
    }
}
