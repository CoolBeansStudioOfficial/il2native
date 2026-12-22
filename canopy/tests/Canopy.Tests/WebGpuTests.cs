using Canopy;
using Canopy.WebGpu;

namespace CanopyTests;

public class WebGpuTests
{
    [Fact]
    [Trait("Needs", "Cards")]
    public void There_are_cards_from_more_than_one_vendor() =>
        Assert.True(Devices.Gpus.Cast<GpuDevice>().Select(d => d.Vendor).Distinct().Count() > 1, string.Join(", ", Devices.Gpus.Select(d => d.Name)));
}
