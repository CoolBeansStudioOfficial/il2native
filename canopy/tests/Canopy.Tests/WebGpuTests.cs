using Canopy;
using Canopy.Examples.Coverage;
using Canopy.WebGpu;
using CoverageRun = Canopy.Examples.Coverage.Everything;
using Canopy.Cuda;

namespace CanopyTests;

public class WebGpuTests
{
    [Fact]
    [Trait("Needs", "Cards")]
    public void There_are_cards_from_more_than_one_vendor() =>
        // A card's name begins with its maker's.
        Assert.True(Devices.Gpus.Select(d => d.Name.Split(' ', '(')[0]).Distinct().Count() > 1, string.Join(", ", Devices.Gpus.Select(d => d.Name)));

    /// <summary>
    /// A heap that no kernel can see through one binding is seen through several. Small ones let little inputs reach all of them.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Runs_with_more_memory_than_one_binding_agree()
    {
        using var library = WebGpuLibrary.Open(Devices.LibraryPath, isChecked: true);
        var (coverage, graph) = (Inputs.Forest(1, 200), Inputs.Graph(600, Enumerable.Range(0, 900).Select(i => (i * 7 % 600, i * i % 600)), 1));
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            device.WindowBits = 18;
            foreach (var (pipeline, input) in new (Type, object)[] { (typeof(CoverageRun), coverage), (typeof(Collapsed), graph) })
            {
                var expected = Agreement.Run(pipeline, input, Device.Scalar);
                try
                {
                    Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), device.Name);
                    Agreement.SameSolved(pipeline, input, expected, device, device.Name);
                }
                catch (Xunit.Sdk.XunitException refused) when (refused.Message.Contains("through several bindings", StringComparison.Ordinal))
                {
                    // A card that computes wrong through several bindings has one, and says so of what needs more.
                    Assert.False(device.SeesWindows);
                }
            }

            // Five windows are all there is.
            var large = Inputs.Graph(10, Enumerable.Repeat((1, 2), 700_000), 1);
            Assert.Equal(RunStatus.NeedsMoreRoom, Collapsed.Run(large, device, new() { Memory = 1L << 30 }).Status);
        }
    }

    /// <summary>
    /// If waiting for a card fails, what was asked for still ends some time, at the latest when the library is closed. It must not write to what
    /// is something else by then. That ended the whole process, and nobody saw what had failed.
    /// </summary>
    /// <summary>Section 4.1 of CANOPY.md: a device that can no longer be waited for is lost, and a run says so instead of failing.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void A_wait_that_fails_is_a_lost_device()
    {
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        foreach (var device in library.Devices)
        {
            var input = Cases.Windows();
            Assert.Equal(RunStatus.Done, Collapsed.Run(input, device).Status);
            library.FailsWaits = true;
            var lost = Collapsed.Run(input, device);
            library.FailsWaits = false;
            Assert.Equal(RunStatus.DeviceLost, lost.Status);
        }
    }

    [Fact]
    [Trait("Needs", "Cards")]
    public void An_answer_can_come_after_waiting_for_it_has_failed()
    {
        var input = Inputs.Graph(60, Enumerable.Range(0, 90).Select(i => (i * 7 % 60, i * i % 60)), 1);
        var others = new List<System.Runtime.InteropServices.GCHandle>();
        for (var failing = 1; failing <= 6; failing++)
        {
            using var library = WebGpuLibrary.Open(Devices.LibraryPath);
            var left = failing;
            library.BeforeWait = () =>
            {
                if (--left == 0) throw new InvalidOperationException("no wait");
            };
            foreach (var device in library.Devices)
            {
                try
                {
                    Collapsed.Run(input, device);
                }
                catch (InvalidOperationException problem) when (problem.Message == "no wait")
                {
                    // Whatever is given out next must not be where the answer goes.
                    for (var i = 0; i < 100; i++) others.Add(System.Runtime.InteropServices.GCHandle.Alloc("something else"));
                }
            }
        }

        foreach (var other in others)
        {
            Assert.Equal("something else", other.Target);
            other.Free();
        }
    }

    /// <summary>What the library made of kernels is kept if the host says where, and a file that is damaged is made again.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Kernels_are_kept_where_the_host_says()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"canopy-kernels-{Guid.NewGuid():N}");
        try
        {
            var input = Inputs.Graph(600, Enumerable.Range(0, 900).Select(i => (i * 7 % 600, i * i % 600)), 1);
            var expected = Agreement.Run(typeof(Collapsed), input, Device.Scalar);
            Run();
            var first = Directory.GetFiles(folder).ToDictionary(f => f, File.ReadAllBytes);
            Assert.NotEmpty(first);

            // Whatever a driver makes of a kernel, a kernel that does little takes little room.
            Assert.InRange(first.Values.Max(f => f.Length), 1, 1 << 20);

            // Nothing is made that is there already.
            var times = first.Keys.ToDictionary(f => f, File.GetLastWriteTimeUtc);
            Run();
            Assert.Equal(times, Directory.GetFiles(folder).ToDictionary(f => f, File.GetLastWriteTimeUtc));

            var damaged = first.Keys.Order().First();
            byte[] wrong = [.. first[damaged].Select((b, i) => i == first[damaged].Length - 1 ? (byte)~b : b)];
            File.WriteAllBytes(damaged, wrong);
            File.WriteAllBytes(first.Keys.Order().Last(), []);
            Run();
            Assert.NotEqual(wrong, File.ReadAllBytes(damaged));
            Assert.NotEqual(0, new FileInfo(first.Keys.Order().Last()).Length);

            // What was made again is right, so it stays. A driver may write the same kernel in another number of bytes.
            times = first.Keys.ToDictionary(f => f, File.GetLastWriteTimeUtc);
            Run();
            Assert.Equal(times, Directory.GetFiles(folder).ToDictionary(f => f, File.GetLastWriteTimeUtc));

            void Run()
            {
                using var library = WebGpuLibrary.Open(Devices.LibraryPath, cache: folder);
                foreach (var device in library.Devices) Agreement.Same(typeof(Collapsed), expected, Agreement.Run(typeof(Collapsed), input, device), device.Name);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// How the list of what has a place is gone through depends on how long it can be: near by if it is short, with more room near by, or
    /// where it is.
    /// </summary>
    [Theory]
    [Trait("Needs", "Cards")]
    [InlineData(12)]
    [InlineData(64)]
    public void Programs_with_many_columns_agree(int tables)
    {
        var all = Enumerable.Range(0, tables).ToList();
        var columns = string.Join(", ", Enumerable.Range(0, 16).Select(c => $"int C{c}"));
        var values = string.Join(", ", Enumerable.Range(0, 16).Select(c => $"i * {c + 3} % 7"));
        var program = Build.Load($$"""
            using Canopy;
            using System.Linq;
            {{string.Join("\n", all.Select(t => $"[Table] public readonly partial record struct T{t}({columns});\n[Fact(Combine.Sum)] public readonly partial record struct F{t}(int Key, long Total);"))}}
            static class Rules
            {
                {{string.Join("\n", all.Select(t => $"[Rule] static Facts<F{t}> R{t}(Table<T{t}> rows) => from r in rows group r by r.C{t % 16} into g select new F{t}(g.Key, g.Sum(r => (long)r.C{(t + 5) % 16}));"))}}
            }
            [Fact(Combine.Any)] public readonly partial record struct Leads(int From, int To);
            [Repeat(BoundedBy = "the values of a column")] static class Closing
            {
                [Rule] static Facts<Leads> First(Table<T1> rows) => from r in rows select new Leads(r.C1, r.C2);
                [Rule] static Facts<Leads> Further(Table<Leads> leads, Table<T2> rows) => from l in leads join r in rows on l.To equals r.C3 select new Leads(l.From, r.C5);
            }
            [Stage(Reads = [{{string.Join(", ", all.Select(t => $"typeof(T{t})"))}}], Rules = [typeof(Rules), typeof(Closing)])] public static class S;
            [Pipeline(Inputs = [{{string.Join(", ", all.Select(t => $"typeof(T{t})"))}}], Stages = [typeof(S)], Outputs = [typeof(Leads), {{string.Join(", ", all.Select(t => $"typeof(F{t})"))}}])] public static partial class Wide;
            public static class Host
            {
                public static object Fill()
                {
                    var input = new Wide.Input();
                    for (var i = 0; i < 90; i++) { {{string.Join(" ", all.Select(t => $"if (i % {t % 4 + 1} == 0) input.T{t}.Add(new({values}));"))}} }
                    return input;
                }
            }
            """);
        var (type, input) = (program.GetType("Wide")!, program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, null)!);
        var expected = Agreement.Run(type, input, Device.Scalar);
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library)) Agreement.Same(type, expected, Agreement.Run(type, input, device), $"{tables} tables, {device.Name}");
        });
    }

    /// <summary>Section 7: "on an NVIDIA GPU through CUDA". Without such a card or driver every CUDA test passes by doing nothing.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void There_is_a_card_for_CUDA()
    {
        using var driver = CudaDriver.Open();
        Assert.NotEmpty(driver.Devices);
    }

    /// <summary>Features beyond the core of WebGPU are used where the card has them, and never required.</summary>
    [Theory]
    [Trait("Needs", "Cards")]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, false)]
    [Trait("Takes", "Long")]
    public void Cards_without_what_is_optional_agree(bool subgroups, bool timestamps, bool threads, bool timedWait)
    {
        using var library = timedWait ? WebGpuLibrary.Open(Devices.LibraryPath, isChecked: true) : WebGpuLibrary.OpenWithoutTimedWait(Devices.LibraryPath);
        var (coverage, graph) = (Inputs.Forest(2, 700), Inputs.Graph(600, Enumerable.Range(0, 900).Select(i => (i * 7 % 600, i * i % 600)), 1));
        library.Features = (subgroups, timestamps, threads);
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            (device.FirstRounds, device.DigitsFrom) = (6, 0);
            foreach (var (pipeline, input) in new (Type, object)[] { (typeof(CoverageRun), coverage), (typeof(Collapsed), graph) })
            {
                var expected = Agreement.Run(pipeline, input, Device.Scalar);
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), device.Name);
                Agreement.SameSolved(pipeline, input, expected, device, device.Name);
            }
        }
    }
}
