using Canopy;
using Canopy.Cuda;
using Canopy.Examples;
using Canopy.WebGpu;

namespace CanopyTests;

/// <summary>Sections 4.1, 4.2 and 6 of CANOPY.md: how a run is submitted, what it says when it has no room, and what it costs when nobody asks.</summary>
public class RunningTests
{
    static Encoded.Input Ops(int size)
    {
        var input = new Encoded.Input();
        input.Method.Add(new(default, input.Op.AddRange([.. Enumerable.Range(0, size).Select(i => new Op((OpKind)(i % 3)))])));
        return input;
    }

    static void OnCards(Action<IReadOnlyList<Device>> run)
    {
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        using var cuda = CudaDriver.Open();
        run([.. library.Devices, .. cuda.Devices]);
    }

    /// <summary>Only the first run of a program cannot know how large its answer is, and says that it submitted more than once.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Large_outputs_need_one_submission() => OnCards(devices =>
    {
        var input = Ops(1_000_000);
        foreach (var device in devices)
        {
            var first = Encoded.Run(input, device);
            Assert.Equal(RunStatus.Done, first.Status);
            if (device is GpuDevice gpu)
            {
                Assert.True(first.Submissions > 1, $"{device.Name}: {first.Submissions}");
                Assert.Equal(first.Submissions, gpu.Submissions);
            }

            for (var i = 0; i < 2; i++) Assert.Equal((RunStatus.Done, 1), (Encoded.Run(input, device).Status, Encoded.Run(input, device).Submissions));
        }
    });

    [Fact]
    [Trait("Needs", "Cards")]
    public void A_card_without_memory_needs_more_room() => OnCards(devices =>
    {
        foreach (var device in devices)
        {
            var (input, expected) = (Ops(1000), Encoded.Run(Ops(1000), device));
            Assert.Equal(RunStatus.Done, expected.Status);
            if (device is GpuDevice gpu) gpu.MostBytes = 1 << 10;
            else ((CudaDevice)device).MostBytes = 1 << 10;
            var none = Encoded.Run(input, device);
            Assert.Equal(RunStatus.NeedsMoreRoom, none.Status);
            Assert.True(none.MemoryNeeded > 1 << 10, $"{device.Name}: {none.MemoryNeeded}");

            // The card is as good as before once it has memory again.
            if (device is GpuDevice again) again.MostBytes = ulong.MaxValue;
            else ((CudaDevice)device).MostBytes = ulong.MaxValue;
            Assert.Equal(RunStatus.Done, Encoded.Run(input, device).Status);
        }
    });

    [Fact]
    public void A_run_without_room_improves_the_estimate()
    {
        foreach (var device in Devices.Parallel.Prepend(Device.Scalar))
        {
            var few = Encoded.Run(Ops(5000), device, new() { Memory = 1000 });
            Assert.Equal(RunStatus.NeedsMoreRoom, few.Status);
            var estimate = Encoded.Estimate(Ops(5000), device, [few]);
            Assert.True(estimate.Memory >= few.MemoryNeeded, device.Name);
            Assert.True(estimate.IsMeasured && estimate.Time > TimeSpan.Zero, device.Name);
        }
    }

    /// <summary>Section 6: the report costs nothing when unused. CUDA's kernels do not even note times then.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void CUDA_notes_no_times_unless_asked() => OnCards(devices =>
    {
        foreach (var device in devices.OfType<CudaDevice>())
        {
            Assert.Equal(RunStatus.Done, Encoded.Run(Ops(100_000), device).Status);
            Assert.Equal(0UL, device.Noted);
            Assert.Equal(RunStatus.Done, Encoded.Run(Ops(100_000), device, new() { TimeRules = true }).Status);
            Assert.True(device.Noted > 0, device.Name);
        }
    });

    [Fact]
    public void Times_are_taken_only_when_asked_for()
    {
        foreach (var device in Devices.Parallel.Prepend(Device.Scalar))
        {
            Assert.All(Encoded.Run(Ops(100_000), device).Costs, c => Assert.Equal(TimeSpan.Zero, c.Time));
            Assert.Contains(Encoded.Run(Ops(100_000), device, new() { TimeRules = true }).Costs, c => c.Time > TimeSpan.Zero);
            if (device is GpuDevice) Assert.Equal(TimeSpan.Zero, Encoded.Run(Ops(100), device).Computation);
        }
    }
}
