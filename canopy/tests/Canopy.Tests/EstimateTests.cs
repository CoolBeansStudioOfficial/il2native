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

    /// <summary>Section 5.2: one function orders the devices there are, CUDA and WebGPU on the same card among them.</summary>
    [Fact]
    public void Estimates_of_the_devices_come_best_first()
    {
        var devices = Devices.Parallel.Prepend(Device.Scalar).ToList();
        var input = Input(100_000);
        var past = devices.Select(device => Encoded.Run(Input(50_000), device)).ToList();
        var estimates = Encoded.Estimates(input, devices, past);
        Assert.Equal(devices.Count, estimates.Count);
        Assert.Equal(estimates.OrderBy(e => e.Estimate.Time), estimates);
        Assert.All(estimates, e => Assert.Equal((e.Device.Name, true, Encoded.Estimate(input, e.Device, past).Time), (e.Estimate.Device, e.Estimate.IsMeasured, e.Estimate.Time)));
    }

    /// <summary>Section 4.2: "Space is reused after a table's last reader". Ten tables after each other must not need the room of ten.</summary>
    [Fact]
    public void Space_is_used_again_after_a_tables_last_reader()
    {
        var facts = Enumerable.Range(1, 10).ToList();
        var program = Build.Load($$"""
            [Table] public readonly partial record struct N(int X);
            [Fact(Combine.Max)] public readonly partial record struct F0(Ref<N> N, long V);
            {{string.Join("\n", facts.Select(i => $"[Fact(Combine.Max)] public readonly partial record struct F{i}(Ref<N> N, long V);"))}}
            [Stage(Reads = [typeof(N)])] public static class S
            {
                [Rule] static Facts<F0> R0(Table<N> ns) => from n in ns.Rows select new F0(n, n.X);
                {{string.Join("\n", facts.Select(i => $"[Rule] static Facts<F{i}> R{i}(Table<F{i - 1}> all) => from one in all select new F{i}(one.N, one.V * 3 + {i});"))}}
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(F10)])] public static partial class P;
            public static class Host
            {
                public static long Run(Device device, bool capture)
                {
                    var input = new P.Input();
                    for (var i = 0; i < 100_000; i++) input.N.Add(new(i));
                    var result = P.Run(input, device, new RunOptions { Unsolved = true, Capture = capture });
                    // A card guesses what a new program takes, and the next run has what this one lacked.
                    for (var i = 0; i < 3 && result.Status == RunStatus.NeedsMoreRoom; i++) result = P.Run(input, device, new RunOptions { Unsolved = true, Capture = capture });
                    return result.Status == RunStatus.Done ? result.MemoryNeeded : throw new Exception($"{result.Status} {result.Problem}");
                }
            }
            """).GetType("Host")!.GetMethod("Run")!;
        foreach (var device in Devices.Parallel)
        {
            var (reused, kept) = ((long)program.Invoke(null, [device, false])!, (long)program.Invoke(null, [device, true])!);
            Assert.True(reused < kept * 0.6, $"{device.Name}: {reused} bytes, and {kept} if every table is kept");
        }
    }
}
