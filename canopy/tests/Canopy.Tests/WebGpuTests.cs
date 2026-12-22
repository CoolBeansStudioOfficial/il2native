using Canopy;
using Canopy.Examples.Coverage;
using Canopy.WebGpu;
using CoverageRun = Canopy.Examples.Coverage.Everything;

namespace CanopyTests;

public class WebGpuTests
{
    [Fact]
    [Trait("Needs", "Cards")]
    public void There_are_cards_from_more_than_one_vendor() =>
        Assert.True(Devices.Gpus.Cast<GpuDevice>().Select(d => d.Vendor).Distinct().Count() > 1, string.Join(", ", Devices.Gpus.Select(d => d.Name)));

    /// <summary>
    /// A heap that no kernel can see through one binding is seen through several. Small ones let little inputs reach all of them.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Runs_with_more_memory_than_one_binding_agree()
    {
        using var library = WebGpuLibrary.Open(Devices.LibraryPath, isChecked: true);
        var (coverage, graph) = (ExampleTests.Forest(1, 200), CollapseTests.Graph(600, Enumerable.Range(0, 900).Select(i => (i * 7 % 600, i * i % 600)), 1));
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            device.WindowBits = 18;
            foreach (var (pipeline, input) in new (Type, object)[] { (typeof(CoverageRun), coverage), (typeof(Collapsed), graph) })
            {
                var expected = Agreement.Run(pipeline, input, Device.Scalar);
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), device.Name);
                Agreement.SameSolved(pipeline, input, expected, device, device.Name);
            }

            // Five windows are all there is.
            var large = CollapseTests.Graph(10, Enumerable.Repeat((1, 2), 700_000), 1);
            Assert.Equal(RunStatus.NeedsMoreRoom, Collapsed.Run(large, device, new() { Memory = 1L << 30 }).Status);
        }
    }
}
