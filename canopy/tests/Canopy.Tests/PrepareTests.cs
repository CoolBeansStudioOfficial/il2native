using Canopy;
using Canopy.Cuda;
using Canopy.Examples;
using Canopy.WebGpu;

namespace CanopyTests;

/// <summary>Sections 3.5 and 8 of CANOPY.md: what preparing kernels takes, said with each result and in estimates, and done beside other work.</summary>
[Trait("Needs", "Cards")]
public class PrepareTests
{
    static Encoded.Input Ops(int size)
    {
        var input = new Encoded.Input();
        input.Method.Add(new(default, input.Op.AddRange([.. Enumerable.Range(0, size).Select(i => new Op((OpKind)(i % 3)))])));
        return input;
    }

    /// <summary>Cards of this test's own, so that nothing is prepared on them yet.</summary>
    static void OnCards(Action<IReadOnlyList<Device>> run, string? cache = null)
    {
        using var library = WebGpuLibrary.Open(Devices.LibraryPath, cache: cache);
        using var cuda = CudaDriver.Open(cache: cache);
        run([.. library.Devices, .. cuda.Devices]);
    }

    [Fact]
    public void A_first_run_says_what_preparing_took_and_estimates_have_it() => OnCards(devices =>
    {
        var input = Ops(1000);
        foreach (var device in devices)
        {
            var before = Encoded.Estimate(input, device).Time;
            var first = Encoded.Run(input, device);
            Assert.Equal(RunStatus.Done, first.Status);
            Assert.True(first.Preparation > TimeSpan.Zero, device.Name);
            Assert.Equal(TimeSpan.Zero, Encoded.Run(input, device).Preparation);
            var after = Encoded.Estimate(input, device).Time;
            Assert.True(before > after + TimeSpan.FromMilliseconds(100), $"{device.Name}: {before} and {after}");

            // Estimates from that run leave the preparation out, which a prepared device does not do again.
            Assert.True(Encoded.Estimate(input, device, [first]).Time < first.Preparation, device.Name);
        }
    });

    [Fact]
    public void The_processors_go_on_while_a_card_is_prepared() => OnCards(devices =>
    {
        var input = Ops(1000);
        foreach (var device in devices)
        {
            using var isPreparing = new ManualResetEventSlim();
            using var mayGoOn = new ManualResetEventSlim();
            void Stop()
            {
                isPreparing.Set();
                Assert.True(mayGoOn.Wait(TimeSpan.FromMinutes(2)));
            }

            if (device is GpuDevice gpu) gpu.WhilePreparing = Stop;
            else ((CudaDevice)device).WhilePreparing = Stop;
            var preparing = Task.Run(() => Encoded.Prepare(device));
            Assert.True(isPreparing.Wait(TimeSpan.FromMinutes(2)), device.Name);
            Assert.Equal(RunStatus.Done, Encoded.Run(input, Device.Cores).Status);
            Assert.False(preparing.IsCompleted);
            mayGoOn.Set();
            Assert.True(preparing.Result > TimeSpan.Zero, device.Name);

            // What is left for the first run is less than it would have been.
            var run = Encoded.Run(input, device);
            Assert.True(run.Preparation < preparing.Result, $"{device.Name}: {run.Preparation} after {preparing.Result}");
        }
    });

    /// <summary>
    /// A card's first program has all kernels of the commands translated too, which are many. The threads for that are those of the whole process, and the tests beside this
    /// one may have all but one of them for a while. So each card is opened again until it has shown it.
    /// </summary>
    [Fact]
    public void Kernels_are_translated_on_several_cores()
    {
        if (Environment.ProcessorCount == 1) return;
        var most = new Dictionary<string, int>();
        for (var turn = 0; turn < 10 && (most.Count == 0 || most.Values.Any(m => m < 2)); turn++)
            OnCards(devices =>
            {
                foreach (var device in devices.Where(d => most.GetValueOrDefault(d.Name) < 2))
                {
                    Encoded.Prepare(device);
                    most[device.Name] = device is GpuDevice gpu ? gpu.MostTranslatedAtOnce : ((CudaDevice)device).MostTranslatedAtOnce;
                }
            });
        Assert.All(most, one => Assert.True(one.Value > 1, $"{one.Key}: {one.Value}"));
    }

    [Fact]
    public void Translated_kernels_of_CUDA_are_kept_in_a_folder()
    {
        var folder = Directory.CreateTempSubdirectory("canopy-kernels").FullName;
        try
        {
            var files = 0;
            for (var start = 0; start < 2; start++)
            {
                using var cuda = CudaDriver.Open(cache: folder);
                foreach (var device in cuda.Devices) Assert.Equal(RunStatus.Done, Encoded.Run(Ops(1000), device).Status);
                if (cuda.Devices.Count == 0) return;

                // The second start finds all that it needs.
                var kept = Directory.GetFiles(folder).Length;
                Assert.True(kept > 0);
                if (start > 0) Assert.Equal(files, kept);
                files = kept;
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
