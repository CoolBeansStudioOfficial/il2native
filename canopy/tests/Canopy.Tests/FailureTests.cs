using System.Reflection;
using Canopy;
using Canopy.Examples.Coverage;
using Canopy.WebGpu;
using Canopy.Cuda;

namespace CanopyTests;

/// <summary>Runs that cannot finish say why, give no output, and leave the device able to run again.</summary>
public class FailureTests
{
    const string Broken = """
        [Table] public readonly partial record struct N(int X);
        [Fact(Combine.Only)] public readonly partial record struct One(int Key, int V);
        [Fact(Combine.Sum)] public readonly partial record struct After(int Key, int V);
        [Stage(Reads = [typeof(N)])]
        public static class S
        {
            [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n.X / 2, n.X);
            [Rule] static Facts<After> B(Table<One> ones) => from o in ones select new After(o.Key, o.V);
        }
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(One), typeof(After)])]
        public static partial class P;
        public static class Fill { public static P.Input Of(params int[] xs) { var input = new P.Input(); foreach (var x in xs) input.N.Add(new(x)); return input; } }
        """;

    /// <summary>Its own library, so that a device can be taken away without disturbing other tests.</summary>
    static WebGpuLibrary Open() => WebGpuLibrary.Open(Devices.LibraryPath);

    static Flat.Input Input(int size)
    {
        var input = new Flat.Input();
        var nodes = input.Node.Reserve(size);
        var random = new Random(size);
        var name = input.Bytes.AddRange("canopy"u8);
        for (var i = 0; i < size; i++) input.Node[nodes[i]] = new(nodes.At(random.Next(-1, size)), (Kind)random.Next(3), random.Next(16), name);
        for (var i = 0; i < size; i++) input.Edge.Add(new(nodes[random.Next(size)], nodes[random.Next(size)], random.Next(9)));
        return input;
    }

    /// <summary>What a run says that it needs depends on its input, and not on what the device has run before.</summary>
    [Fact]
    public void What_a_run_needs_does_not_depend_on_runs_before()
    {
        // Several cores may put a row more or less together before they are done, as they come to them.
        var device = new Canopy.Cpu.CpuDevice(new(1, int.MaxValue));
        var (small, large) = (Input(60), Input(3_000));
        var first = Flat.Run(small, device).MemoryNeeded;
        var least = Flat.Run(large, device).MemoryNeeded;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(first, Flat.Run(small, device).MemoryNeeded);
            Assert.Equal(least, Flat.Run(large, device).MemoryNeeded);
        }

        Assert.Equal(RunStatus.Done, Flat.Run(small, device, new() { Memory = first }).Status);
        Assert.Equal(RunStatus.NeedsMoreRoom, Flat.Run(small, device, new() { Memory = first - 1 }).Status);
    }

    [Fact]
    public void Too_little_memory()
    {
        var input = Input(60);
        foreach (var device in Devices.Parallel)
        {
            var enough = Flat.Run(input, device);
            Assert.Equal(RunStatus.Done, enough.Status);
            Assert.True(enough.MemoryNeeded > 0);
            for (var part = 0; part < 16; part++)
            {
                var few = Flat.Run(input, device, new() { Memory = enough.MemoryNeeded * part / 16 });
                Assert.True(few.Status == RunStatus.NeedsMoreRoom, $"{device.Name}, {part}/16: {few.Status}");
                Assert.Null(few.Output);
                Assert.True(few.MemoryNeeded > enough.MemoryNeeded * part / 16, $"{device.Name}, {part}/16: {few.Problem}");
            }

            // Asking again for what was missing gets there in the end.
            var memory = 1L;
            var result = Flat.Run(input, device, new() { Memory = memory });
            for (var i = 0; i < 500 && result.Status == RunStatus.NeedsMoreRoom; i++) result = Flat.Run(input, device, new() { Memory = memory = result.MemoryNeeded });
            Assert.True(result.Status == RunStatus.Done, $"{device.Name}: {result.Problem}");
            Assert.True(result.Output!.Text.Span.SequenceEqual(enough.Output!.Text.Span));
        }
    }

    [Fact]
    [Trait("Takes", "Long")]
    public void A_broken_promise()
    {
        var assembly = Build.Load(Broken);
        var pipeline = assembly.GetType("P")!;
        object Fill(params int[] xs) => assembly.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [xs])!;
        foreach (var device in Devices.Parallel.Prepend(Device.Scalar))
        {
            var result = pipeline.GetMethod("Run")!.Invoke(null, [Fill(0, 2, 3), device, null])!;
            Assert.Equal(RunStatus.Defect, result.GetType().GetProperty("Status")!.GetValue(result));
            Assert.Null(result.GetType().GetProperty("Output")!.GetValue(result));
            Assert.Contains("One", (string)result.GetType().GetProperty("Problem")!.GetValue(result)!);
            Agreement.Run(pipeline, Fill(0, 2, 4, 4), device);
        }
    }

    [Fact]
    [Trait("Needs", "Cards")]
    public void A_card_that_computes_wrong_through_several_bindings_has_one()
    {
        using var library = Open();
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            (device.WindowBits, device.FailsProbe) = (19, true);
            var below = Flat.Run(Input(40), device);
            Assert.True(below.Status == RunStatus.Done, below.Problem);
            Assert.False(device.SeesWindows);
            var above = Flat.Run(Input(200_000), device);
            Assert.Equal(RunStatus.NeedsMoreRoom, above.Status);
            Assert.Contains("through several bindings", above.Problem, StringComparison.Ordinal);

            // Once it is known to need more than the card can give, the run says that another one is of no use.
            var again = above;
            while (again.Next is { } next) again = Flat.Run(Input(200_000), device, next);
            Assert.True(again is { Status: RunStatus.NeedsMoreRoom, IsBeyondDevice: true }, $"{again.Status}: {again.Problem}");
            Assert.Contains("cannot hold", again.Problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Needs", "Cards")]
    public void A_device_taken_away()
    {
        using var library = Open();
        var input = Input(40);
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            var before = Flat.Run(input, device);
            Assert.Equal(RunStatus.Done, before.Status);
            device.AfterSubmit = device.Lose;
            var lost = Flat.Run(input, device);
            Assert.Equal(RunStatus.DeviceLost, lost.Status);
            Assert.Null(lost.Output);
            Assert.NotEmpty(lost.Problem!);
            device.AfterSubmit = null;
            var after = Flat.Run(input, device);
            Assert.True(after.Status == RunStatus.Done, after.Problem);
            Assert.True(before.Output!.Text.Span.SequenceEqual(after.Output!.Text.Span));
        }
    }

    [Fact]
    [Trait("Needs", "Cards")]
    public void Everything_is_submitted_once()
    {
        using var library = Open();
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            var result = Flat.Run(Input(60), device);
            Assert.Equal(RunStatus.Done, result.Status);
            Assert.Equal(1, device.Submissions);

            // Every rule has its own costs only as long as rules are not solved.
            var unsolved = Flat.Run(Input(60), device, new() { Unsolved = true, TimeRules = true });
            Assert.Equal(1, device.Submissions);
            Assert.Equal(Flat.Run(Input(60), Device.Scalar).Costs.Select(c => (c.Rule, c.Rows)), unsolved.Costs.Where(c => !c.Rule.Contains(' ')).Select(c => (c.Rule, c.Rows)));
            Assert.Contains(unsolved.Costs, c => c.Time > TimeSpan.Zero);
        }
    }

    [Fact]
    [Trait("Needs", "Cards")]
    public void A_card_taken_away_through_CUDA()
    {
        using var driver = CudaDriver.Open();
        var input = Input(60);
        foreach (var device in driver.Devices.Cast<CudaDevice>())
        {
            var before = Flat.Run(input, device);
            Assert.Equal(RunStatus.Done, before.Status);
            device.AfterSubmit = device.Lose;
            var lost = Flat.Run(input, device);
            Assert.Equal(RunStatus.DeviceLost, lost.Status);
            Assert.Null(lost.Output);
            Assert.NotEmpty(lost.Problem!);
            device.AfterSubmit = null;
            var after = Flat.Run(input, device);
            Assert.True(after.Status == RunStatus.Done, after.Problem);
            Assert.True(before.Output!.Text.Span.SequenceEqual(after.Output!.Text.Span));
        }
    }

    /// <summary>
    /// Section 4.1: after a failure the remaining kernels do nothing. A rule that reads what the failing one makes, and would make a row for each of
    /// its input's, makes none. Kernels that did not have to wait for the failing one may go on beside it.
    /// </summary>
    [Theory]
    [InlineData(1000)]
    [InlineData(100_000)]
    public void After_a_failure_nothing_more_is_done(int size)
    {
        var program = Build.Load("""
            using System.Linq;
            [Table] public readonly partial record struct N(int X);
            [Fact(Combine.Only)] public readonly partial record struct One(int Key, int V);
            [Fact(Combine.Only)] public readonly partial record struct Later(Ref<N> N, int V);
            [Stage(Reads = [typeof(N)])] public static class First { [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n.X / 2, n.X); }
            [Stage(Reads = [typeof(N), typeof(One)])] public static class Second { [Rule] static Facts<Later> B(Table<N> ns, Table<One> ones) => from n in ns.Rows join o in ones on n.X / 2 equals o.Key select new Later(n, o.V); }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(First), typeof(Second)], Outputs = [typeof(One), typeof(Later)])] public static partial class P;
            public static class Host
            {
                public static (RunStatus, long) Run(Device device, int size)
                {
                    var input = new P.Input();
                    for (var i = 0; i < size; i++) input.N.Add(new(i));
                    var result = P.Run(input, device, new RunOptions { Unsolved = true });
                    return (result.Status, result.Costs.Where(c => c.Rule.EndsWith(".B")).Sum(c => Math.Max(c.Rows, 0L)));
                }
            }
            """).GetType("Host")!.GetMethod("Run")!;
        foreach (var device in Devices.Parallel)
        {
            var (status, rows) = ((RunStatus, long))program.Invoke(null, [device, size])!;
            Assert.True(status == RunStatus.Defect && rows == 0, $"{device.Name}: {status}, and {rows} rows of the later rule");
        }
    }

    /// <summary>A card whose driver, from some time on, does nothing of what it is given and says that all of it is done, as drivers do that reset a card because of another program.</summary>
    sealed class Forgetful(GpuApi card) : GpuApi
    {
        public bool Forgets { get; set; }

        public override string? Lost => card.Lost;
        public override string? Error => card.Error;
        public override ulong MaxBinding => card.MaxBinding;
        public override int MaxStorageBuffers => card.MaxStorageBuffers;
        public override ulong MaxBufferSize => card.MaxBufferSize;
        public override uint Alignment => card.Alignment;
        public override bool HasSubgroups => card.HasSubgroups;
        public override bool SweepsDigits => card.SweepsDigits;
        public override bool HasWideSubgroups => card.HasWideSubgroups;
        public override bool IsIntegrated => card.IsIntegrated;
        public override bool MayBeSlow => card.MayBeSlow;
        public override bool HasTimestamps => card.HasTimestamps;
        public override int MostTranslatedAtOnce => card.MostTranslatedAtOnce;
        public override string? Identity => card.Identity;
        public override byte[]? Recall(string name) => card.Recall(name);
        public override void Remember(string name, byte[] value) => card.Remember(name, value);
        public override void ClearError() => card.ClearError();
        public override nint Layout((int Type, bool IsDynamic)[] bindings) => card.Layout(bindings);
        public override nint PipelineLayout(nint first, nint second) => card.PipelineLayout(first, second);
        public override ValueTask<nint[]> Pipelines(IReadOnlyList<string> texts, nint layout) => card.Pipelines(texts, layout);
        public override nint NewBuffer(ulong size, ulong usage) => card.NewBuffer(size, usage);
        public override void DestroyBuffer(nint buffer) => card.DestroyBuffer(buffer);
        public override nint Group(nint layout, ReadOnlySpan<(nint Buffer, ulong Offset, ulong Size)> buffers) => card.Group(layout, buffers);
        public override nint Timestamps(uint count) => card.Timestamps(count);
        public override Func<ValueTask> Mark() => card.Mark();
        public override ValueTask<T> Read<T>(nint buffer, ulong size, Func<nint, T> look) => card.Read(buffer, size, look);
        public override void ReleaseGroup(nint group) => card.ReleaseGroup(group);
        public override void ReleasePipeline(nint pipeline) => card.ReleasePipeline(pipeline);
        public override void ReleaseLayout(nint layout) => card.ReleaseLayout(layout);
        public override void ReleasePipelineLayout(nint layout) => card.ReleasePipelineLayout(layout);
        public override void ReleaseTimestamps(nint timestamps) => card.ReleaseTimestamps(timestamps);
        public override void Destroy() => card.Destroy();
        public override void Dispose() => card.Dispose();

        public override void Write(nint buffer, ulong offset, ReadOnlySpan<byte> bytes)
        {
            if (!Forgets) card.Write(buffer, offset, bytes);
        }

        public override void Submit(ReadOnlySpan<nint> recorded)
        {
            if (!Forgets) card.Submit(recorded);
        }
    }

    /// <summary>What the run before has left behind is not taken for the answer of one that the card never did, and the run after that is right again.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void A_card_that_says_it_has_done_what_it_has_not()
    {
        var program = Build.Load("""
            using System.Linq;
            [Table] public readonly partial record struct N(int X);
            [Fact(Combine.Sum)] public readonly partial record struct Sum(int Key, int V);
            [Stage(Reads = [typeof(N)])] public static class S { [Rule] static Facts<Sum> Add(Table<N> ns) => from n in ns.Rows select new Sum(n.X % 3, n.X); }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Sum)])] public static partial class P;

            public static class Host
            {
                public static string Of(int first, Device device)
                {
                    var input = new P.Input();
                    for (var i = 0; i < 1_000; i++) input.N.Add(new(first + i));
                    var result = P.Run(input, device);
                    return result.Status == RunStatus.Done ? string.Join(" ", result.Output!.Sum.OrderBy(s => s.Key).Select(s => $"{s.Key}:{s.V}")) : result.Status.ToString();
                }
            }
            """).GetType("Host")!.GetMethod("Of")!;
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        foreach (var card in library.Devices.Cast<GpuDevice>())
        {
            var open = (Func<ValueTask<GpuApi>>)typeof(GpuDevice).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).First(f => f.FieldType == typeof(Func<ValueTask<GpuApi>>)).GetValue(card)!;
            Forgetful? api = null;
            using var device = new GpuDevice(card.Name, card.IsDedicated, async () => api = new(await open()), blocks: true);
            string Run(int first) => (string)program.Invoke(null, [first, device])!;
            var right = (string)program.Invoke(null, [7, Device.Scalar])!;
            Assert.Equal((string)program.Invoke(null, [0, Device.Scalar])!, Run(0));
            Assert.Equal(right, Run(7));
            api!.Forgets = true;
            Assert.Equal(nameof(RunStatus.DeviceLost), Run(100));
            Assert.Equal(right, Run(7));
        }
    }
}
