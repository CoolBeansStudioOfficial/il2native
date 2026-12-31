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

    /// <summary>How often the last run of a card gave it work, and waited for it.</summary>
    static (int Submissions, int Waits) Asked(Device device) =>
        device is GpuDevice gpu ? (gpu.Submissions, gpu.Waits) : (((CudaDevice)device).Submissions, ((CudaDevice)device).Waits);

    /// <summary>Also the first run of a program, which cannot know how large its answer is.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Large_outputs_need_one_submission_and_one_wait() => OnCards(devices =>
    {
        foreach (var device in devices)
            for (var i = 0; i < 3; i++)
            {
                var result = Encoded.Run(Ops(400_000), device);
                Assert.True((result.Status, Asked(device)) == (RunStatus.Done, (1, 1)), $"{device.Name}, run {i}: {result.Status} {Asked(device)} {result.Problem}");
            }
    });

    /// <summary>
    /// Nothing is learned yet of a program's first run on a card. It then has at most as many dispatches in a submission as are sure to
    /// be short, several hundred for few rows, and a run with no more than those is one submission.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void A_short_first_run_is_one_submission() => OnCards(devices =>
    {
        foreach (var device in devices)
        {
            var result = Encoded.Run(Ops(1000), device);
            Assert.Equal((RunStatus.Done, (1, 1)), (result.Status, Asked(device)));
        }
    });

    /// <summary>A driver gives up on a submission that takes too long, so a long run is given to the card in several, and still waited for once.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void A_long_run_is_cut_into_submissions() => OnCards(devices =>
    {
        foreach (var device in devices.OfType<GpuDevice>())
        {
            var random = new Random(1);
            const int Nodes = 5_000;
            var input = Inputs.Graph(Nodes, Enumerable.Range(0, Nodes * 2).Select(_ => random.Next(Nodes)).Select(a => (a, Math.Min(a + random.Next(40), Nodes - 1))), 1);
            var expected = Agreement.Run(typeof(Canopy.Examples.Coverage.Collapsed), input, Device.Scalar);
            device.SecondsPerSubmission = 1e-9;
            var result = Agreement.Run(typeof(Canopy.Examples.Coverage.Collapsed), input, device);
            Agreement.Same(typeof(Canopy.Examples.Coverage.Collapsed), expected, result, device.Name);
            var (submissions, waits) = Asked(device);
            Assert.True(submissions > 1 && waits == 1, $"{device.Name}: {submissions} submissions, {waits} waits");
        }
    });

    /// <summary>
    /// Rounds are recorded ahead, and those with nothing to do are quick. That must not make room in a submission for more of
    /// the ones that have, which together would take longer than a driver allows.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Empty_rounds_make_no_submission_longer() => OnCards(devices =>
    {
        foreach (var device in devices.OfType<GpuDevice>())
        {
            var random = new Random(1);
            const int Nodes = 5_000;
            var input = Inputs.Graph(Nodes, Enumerable.Range(0, Nodes * 2).Select(_ => random.Next(Nodes)).Select(a => (a, Math.Min(a + random.Next(40), Nodes - 1))), 1);
            var expected = Agreement.Run(typeof(Canopy.Examples.Coverage.Collapsed), input, Device.Scalar);

            // So many rounds that most are empty, and a submission so short that the run is cut.
            (device.FirstRounds, device.SecondsPerSubmission) = (2000, 1e-3);
            for (var run = 0; run < 2; run++)
            {
                var result = Agreement.Run(typeof(Canopy.Examples.Coverage.Collapsed), input, device);
                Agreement.Same(typeof(Canopy.Examples.Coverage.Collapsed), expected, result, device.Name);

                // Of a program that nothing is known of no dispatch is taken to need less than 30 us, and later none less than 10 us,
                // and then, when a submission may take twice as long, none less than 10 us: at most 33 and then at most 200.
                Assert.InRange(device.MostDispatches, 1, run == 0 ? 33 : 200);
                Assert.True(Asked(device).Submissions > 1, $"{device.Name}: {Asked(device).Submissions} submissions");
            }
        }
    });

    /// <summary>
    /// What a round only moves at its end is done at the start of the next one. So loops that end after no round, one, two and more, while
    /// many are recorded ahead: chains of so many links, many of them side by side.
    /// </summary>
    [Theory, InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(8), InlineData(9), InlineData(17), InlineData(33), InlineData(1023), InlineData(1024)]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void Loops_that_end_after_so_many_rounds_carry_what_they_found(int links) => OnCards(devices =>
    {
        var input = new Canopy.Examples.Calls.OwnedByTree.Input();
        var all = input.Parameter.AddRange([.. Enumerable.Range(0, 1024).Select(i => new Canopy.Examples.Calls.Parameter(i % links == links - 1))]);
        input.Pass.AddRange([.. Enumerable.Range(0, 1023).Where(i => i % links != links - 1).Select(i => new Canopy.Examples.Calls.Pass(all[i], all[i + 1], 1))]);
        var expected = Agreement.Run(typeof(Canopy.Examples.Calls.OwnedByTree), input, Device.Scalar);
        foreach (var device in devices)
            for (var run = 0; run < 2; run++)
                Agreement.Same(typeof(Canopy.Examples.Calls.OwnedByTree), expected, Agreement.Run(typeof(Canopy.Examples.Calls.OwnedByTree), input, device), device.Name);
    });

    /// <summary>A kernel of a rule may run in several dispatches, each of which takes some of its rows. Nothing comes out otherwise.</summary>
    [Theory, InlineData(2), InlineData(7)]
    [Trait("Needs", "Cards")]
    public void Kernels_in_parts_find_the_same(int parts) => Devices.WithOwn(library =>
    {
        if (library is null) return;
        foreach (var card in library.Devices.Cast<Canopy.WebGpu.GpuDevice>()) card.Parts = parts;
        var input = new CallGraphRuns().ByTree(1);
        var expected = Agreement.Run(typeof(Canopy.Examples.Calls.OwnedByTree), input, Device.Scalar);
        foreach (var device in Devices.On(library).Where(d => d.Backend == Backend.WebGpu))
            Agreement.Same(typeof(Canopy.Examples.Calls.OwnedByTree), expected, Agreement.Run(typeof(Canopy.Examples.Calls.OwnedByTree), input, device), device.Name);
    });

    /// <summary>
    /// A join of four matches a row of 10 million rows took an AMD integrated chip 1.45 s in its longest dispatch, so two such in one
    /// submission are more than Windows allows. A card of its own is taken to be some ten times as fast.
    /// </summary>
    [Fact]
    public void Of_ten_million_rows_an_integrated_chip_gets_one_dispatch_to_a_submission_until_it_has_shown_more()
    {
        Assert.Equal(1, (int)(0.5 / GpuSession.Assumed(10_000_000, isIntegrated: true)));
        Assert.True(0.5 / GpuSession.Assumed(10_000_000, isIntegrated: false) >= 10);
    }

    /// <summary>Every row of one table with every row of another takes far more than a new program is guessed to take.</summary>
    const string Pairs = """
        [Table] public readonly partial record struct N(int X, int Same);
        [Fact(Combine.Any)] public readonly partial record struct F(Ref<N> A, Ref<N> B);
        [Stage(Reads = [typeof(N)])] public static class S
        {
            [Rule] static Facts<F> R(Table<N> ns) => from a in ns.Rows join b in ns.Rows on a.Same equals b.Same select new F(a, b);
        }
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(F)])] public static partial class P;
        public static class Host
        {
            public static (RunStatus, long, int) Run(Device device) => With(device, null);

            public static (RunStatus, long, int) With(Device device, long? memory) => Of(1500, device, memory);

            public static (RunStatus, long, int) Many(Device device, long memory) => Of(3000, device, memory);

            // Runs until one is done or nothing is left to try: its status, whether that is beyond the device, what it needed, and how many there were.
            public static (RunStatus, bool, long, int) Until(Device device, int rows, long memory)
            {
                var input = new P.Input();
                for (var i = 0; i < rows; i++) input.N.Add(new(i, 0));
                var result = P.Run(input, device, new RunOptions { Memory = memory });
                var runs = 1;
                for (; result.Status != RunStatus.Done && result.Next is { } next; runs++) result = P.Run(input, device, next);
                return (result.Status, result.IsBeyondDevice, result.MemoryNeeded, runs);
            }

            // The run after one that lacked memory, with what that one says.
            public static (RunStatus, long, int) Second(Device device)
            {
                var input = new P.Input();
                for (var i = 0; i < 1500; i++) input.N.Add(new(i, 0));
                var result = P.Run(input, device, P.Run(input, device).Next);
                return (result.Status, result.MemoryNeeded, result.Output?.F.Count ?? 0);
            }

            public static (RunStatus, long, int) Told(Device device, long memory, long needed) => Of(3000, device, memory, needed);

            static (RunStatus, long, int) Of(int rows, Device device, long? memory, long? needed = null)
            {
                var input = new P.Input();
                for (var i = 0; i < rows; i++) input.N.Add(new(i, 0));
                var result = P.Run(input, device, new RunOptions { Memory = memory, StartingMemory = needed });
                return (result.Status, result.MemoryNeeded, result.Output?.F.Count ?? 0);
            }
        }
        """;

    [Fact]
    [Trait("Needs", "Cards")]
    public void A_run_that_lacked_memory_does_not_make_the_next_ones_take_all_the_host_allows_on_cuda()
    {
        var run = Build.Load(Pairs).GetType("Host")!.GetMethod("Until")!;
        OnCards(devices =>
        {
            foreach (var device in devices.OfType<CudaDevice>())
            {
                // Each run asks for no less than the one before it, so the last one says it for all.
                const long Allowed = 1L << 30;
                var (status, _, _, runs) = ((RunStatus, bool, long, int))run.Invoke(null, [device, 1500, Allowed])!;
                Assert.Equal(RunStatus.Done, status);
                Assert.InRange(runs, 2, 4);
                Assert.True(device.Asked <= Allowed / 4, $"{device.Name}: the last of {runs} runs asked for {device.Asked} bytes");
            }
        });
    }

    /// <summary>
    /// A run after one that a card refused memory asks for less, and never for less than a run is known to need, though the device was given up
    /// with the refusal: the options say it. So a run that the card can hold is found in a few runs, also where it holds hardly more than
    /// that, and one it cannot hold is said to be beyond it.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void What_a_card_refuses_is_said_to_the_next_run_until_it_fits_or_cannot()
    {
        var run = Build.Load(Pairs).GetType("Host")!.GetMethod("Until")!;
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        using var cuda = CudaDriver.Open();
        foreach (var device in (Device[])[.. library.Devices, .. cuda.Devices])
        {
            // What it takes where nothing is refused.
            var (status, isBeyond, needed, _) = ((RunStatus, bool, long, int))run.Invoke(null, [device, 3000, 1L << 31])!;
            Assert.True(status == RunStatus.Done, $"{device.Name}: {status}");

            foreach (var (holds, fits) in ((ulong, bool)[])[((ulong)needed * 3 / 2, true), ((ulong)needed * 9 / 8, true), ((ulong)needed / 2, false)])
            {
                using var again = WebGpuLibrary.Open(Devices.LibraryPath);
                using var other = CudaDriver.Open();
                var card = ((Device[])[.. again.Devices, .. other.Devices]).Single(d => d.Name == device.Name);
                if (card is GpuDevice gpu) gpu.MostBytes = holds;
                else ((CudaDevice)card).MostBytes = holds;
                (status, isBeyond, _, var count) = ((RunStatus, bool, long, int))run.Invoke(null, [card, 3000, 1L << 31])!;
                Assert.True((fits ? status == RunStatus.Done : isBeyond) && count <= 12, $"{card.Name}, {holds} of {needed} bytes: {status}, beyond {isBeyond}, after {count} runs");
            }
        }
    }

    /// <summary>
    /// What a run that was done needed, given to one on a card that knows nothing of the program, has room for it from the start.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void A_run_told_what_it_needs_is_done_at_once()
    {
        var host = Build.Load(Pairs).GetType("Host")!;
        var (run, told) = (host.GetMethod("Until")!, host.GetMethod("Told")!);
        foreach (var name in Names())
        {
            var needed = 0L;
            With(name, device =>
            {
                var (status, _, memory, runs) = ((RunStatus, bool, long, int))run.Invoke(null, [device, 3000, 1L << 31])!;
                Assert.True(status == RunStatus.Done && runs > 1, $"{name}: {status} after {runs} runs, though nothing was known");
                needed = memory;
            });
            With(name, device =>
            {
                var (status, _, rows) = ((RunStatus, long, int))told.Invoke(null, [device, 1L << 31, needed])!;
                Assert.True(status == RunStatus.Done, $"{name}: {status} with the {needed} bytes it needed");
                Assert.Equal(9_000_000, rows);
            });
        }

        static IReadOnlyList<string> Names()
        {
            using var library = WebGpuLibrary.Open(Devices.LibraryPath);
            using var cuda = CudaDriver.Open();
            return [.. library.Devices.Select(d => d.Name), .. cuda.Devices.Select(d => d.Name)];
        }

        // Each time with the cards opened anew, so that nothing is left of the time before.
        static void With(string name, Action<Device> use)
        {
            using var library = WebGpuLibrary.Open(Devices.LibraryPath);
            using var cuda = CudaDriver.Open();
            use(((Device[])[.. library.Devices, .. cuda.Devices]).Single(d => d.Name == name));
        }
    }

    /// <summary>
    /// A card on which others hold memory, and a program that needs a little more than a first run has: it is not asked for a
    /// gigabyte, so it is done in a few runs.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void A_program_that_lacked_a_little_is_done_on_a_card_that_holds_little()
    {
        var run = Build.Load(Pairs).GetType("Host")!.GetMethod("Until")!;
        OnCards(devices =>
        {
            foreach (var device in devices)
            {
                if (device is GpuDevice gpu) gpu.MostBytes = 300 << 20;
                else ((CudaDevice)device).MostBytes = 300 << 20;
                var (status, _, _, runs) = ((RunStatus, bool, long, int))run.Invoke(null, [device, 1500, 1L << 31])!;
                Assert.True(status == RunStatus.Done && runs <= 3, $"{device.Name}: {status} after {runs} runs");
            }
        });
    }

    [Fact]
    [Trait("Needs", "Cards")]
    public void Too_little_memory_ends_the_run_and_the_next_one_fits()
    {
        var host = Build.Load(Pairs).GetType("Host")!;
        var (run, second) = (host.GetMethod("Run")!, host.GetMethod("Second")!);
        OnCards(devices =>
        {
            foreach (var device in devices)
            {
                var (status, needed, rows) = ((RunStatus, long, int))run.Invoke(null, [device])!;
                Assert.Equal((RunStatus.NeedsMoreRoom, 0, (1, 1)), (status, rows, Asked(device)));
                Assert.True(needed > 16 << 20, $"{device.Name}: {needed}");

                // One more run is enough: CUDA gives it twice what was needed, and no less than 64 MB, and WebGPU all that the host allows.
                (status, needed, rows) = ((RunStatus, long, int))second.Invoke(null, [device])!;
                Assert.Equal((1, 1), Asked(device));
                Assert.True(status == RunStatus.Done, $"{device.Name}: {status} {needed}");
                Assert.Equal((RunStatus.Done, 2_250_000), (status, rows));
            }
        });
    }

    /// <summary>What a chain of edges reaches, one edge a round, where rounds are recorded beforehand.</summary>
    const string Chain = """
        [Table] public readonly partial record struct Node(bool IsStart);
        [Table] public readonly partial record struct Edge(Ref<Node> From, Ref<Node> To);
        [Fact(Combine.Any)] public readonly partial record struct Reached(Ref<Node> Node);
        [Repeat(BoundedBy = "nodes")] static class Reaching
        {
            [Rule] static Facts<Reached> First(Table<Node> nodes) => from node in nodes.Rows where node.IsStart select new Reached(node);
            [Rule] static Facts<Reached> Next(Table<Reached> reached, Table<Edge> edges) =>
                from at in reached join edge in edges.Rows on at.Node equals edge.From select new Reached(edge.To);
        }
        [Stage(Reads = [typeof(Node), typeof(Edge)], Rules = [typeof(Reaching)])] public static class S;
        [Pipeline(Inputs = [typeof(Node), typeof(Edge)], Stages = [typeof(S)], Outputs = [typeof(Reached)])] public static partial class P;
        public static class Host
        {
            public static (RunStatus, int, RunOptions?) Run(Device device, RunOptions? options)
            {
                var input = new P.Input();
                var nodes = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(System.Linq.Enumerable.Range(0, 300), i => input.Node.Add(new(i == 0))));
                for (var i = 0; i < 299; i++) input.Edge.Add(new(nodes[i], nodes[i + 1]));
                var result = P.Run(input, device, options ?? new RunOptions { Unsolved = true });
                return (result.Status, result.Output?.Reached.Count ?? 0, result.Next);
            }
        }
        """;

    [Fact]
    [Trait("Needs", "Cards")]
    public void Too_few_rounds_end_the_run_and_a_later_one_has_enough()
    {
        var run = Build.Load(Chain).GetType("Host")!.GetMethod("Run")!;
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            device.FirstRounds = 4;
            var (status, rows, next) = ((RunStatus, int, RunOptions?))run.Invoke(null, [device, null])!;
            Assert.Equal((RunStatus.NeedsMoreRounds, 0, (1, 1)), (status, rows, Asked(device)));
            for (var i = 0; i < 12 && status == RunStatus.NeedsMoreRounds; i++)
            {
                (status, rows, next) = ((RunStatus, int, RunOptions?))run.Invoke(null, [device, next])!;
                // Many rounds go to the card in several pieces, with one wait after the last.
                Assert.Equal(1, device.Waits);
            }

            Assert.Equal((RunStatus.Done, 300), (status, rows));
        }
    }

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
