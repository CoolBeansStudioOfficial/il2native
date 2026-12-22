using Canopy;
using Canopy.Examples;

namespace CanopyTests;

/// <summary>What Canopy expects of a run before it happens.</summary>
public class EstimateTests
{
    static Encoded.Input Input(int size)
    {
        var input = new Encoded.Input();
        input.Method.Add(new(default, input.Op.AddRange([.. Enumerable.Range(0, size).Select(i => new Op((OpKind)(i % 3)))])));
        return input;
    }

    [Fact]
    public void Every_device_has_an_estimate_and_earlier_runs_make_it_exact()
    {
        foreach (var device in Devices.Parallel.Append(Device.Scalar))
        {
            var guess = Encoded.Estimate(Input(1000), device);
            Assert.Equal((device.Name, false), (guess.Device, guess.IsMeasured));
            Assert.True(guess.Time > TimeSpan.Zero && guess.Memory > 0);
            var past = new[] { 1000, 2000, 4000 }.Select(size => Encoded.Run(Input(size), device)).ToList();
            var known = Encoded.Estimate(Input(8000), device, past);
            Assert.True(known.IsMeasured);

            // Memory grows with the input, and nothing else decides it here.
            var needed = Encoded.Run(Input(8000), device).MemoryNeeded;
            Assert.InRange(known.Memory, needed * 0.9, needed * 1.5);
        }
    }

    [Fact]
    public void A_larger_input_is_expected_to_take_longer()
    {
        foreach (var device in Devices.Parallel) Assert.True(Encoded.Estimate(Input(200_000), device).Time > Encoded.Estimate(Input(1000), device).Time);
    }
}
