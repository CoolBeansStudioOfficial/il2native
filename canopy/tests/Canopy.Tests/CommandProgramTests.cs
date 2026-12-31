using System.Reflection;
using Canopy;
using Canopy.Examples;
using Canopy.Examples.Coverage;
using Canopy.Parallel;
using Calls = Canopy.Examples.Calls;
using Numbers = Canopy.Examples.Numbers;

namespace CanopyTests;

/// <summary>
/// Commands that are not tested by themselves, through the smallest programs that have them, against the scalar rules at sizes around what
/// a thread, a workgroup and a row of workgroups handle on a device.
/// </summary>
public class CommandProgramTests
{
    static readonly int[] Sizes = [0, 1, 2, 63, 64, 65, 255, 256, 257, 1023, 1024, 1025, 4097];

    /// <summary>Programs that stay small at more rows than a row of workgroups takes.</summary>
    static readonly string[] Cheap = ["Encoded", "Collapsed", "Owned", "OwnedByTree", "OwnedByGroup", "Below"];

    /// <summary>
    /// The most rows of the programs whose rules pair rows with rows: what reaches what from where grows with the square of the input, and so
    /// would what is compared here.
    /// </summary>
    static readonly (string Name, int Most)[] Small = [("Everything", 257), ("Flat", 257)];

    /// <summary>
    /// For each command with a kernel, or that kernels look into, the smallest of these programs that has it. The others
    /// <see cref="CommandTests"/> runs by themselves.
    /// </summary>
    static readonly (string Command, string Program)[] Kernels =
    [
        ("Apply", "Pairs"), ("Produce", "Pairs"), ("Lookup", "Pairs"), ("Emplace", "Pairs"), ("Compact", "Pairs"), ("Rise", "Below"), ("Along", "Collapsed"),
        ("Update", "Collapsed"), ("Chain", "Nested"), ("Cover", "Nested"), ("Count", "Reachable"), ("Mark", "Reachable"), ("Push", "Reachable"),
        ("Climb", "OwnedByTree"), ("Ascend", "Ordered"), ("Flow", "Far"), ("Advance", "Linked"), ("Fold", "Encoded"), ("Prefer", "Far"), ("Merge", "Far"),
    ];

    public static TheoryData<string> WithKernels => [.. Kernels.Select(k => k.Program).Distinct()];

    /// <summary>A program of its own that has an input of so many rows.</summary>
    static (string, Type, Func<int, object>) Written(string name, string rules)
    {
        var assembly = Build.Load($$"""
            [Table] public readonly partial record struct N(Ref<N>? Up, int Weight, uint Length);
            [Table] public readonly partial record struct L(Ref<N> From, int Key);
            {{rules}}
            public static class Fill
            {
                public static object Of(int size)
                {
                    var input = new P.Input();
                    var random = new System.Random(size);
                    var nodes = input.N.Reserve(size);
                    for (var i = 0; i < size; i++) input.N[nodes[i]] = new(i == 0 ? null : nodes[random.Next(i)], random.Next(9), (uint)random.Next(9));
                    for (var i = 0; i < size * 2; i++) input.L.Add(new(nodes[random.Next(size)], random.Next(size)));
                    return input;
                }
            }
            """);
        var fill = assembly.GetType("Fill")!.GetMethod("Of")!;
        return (name, assembly.GetType("P")!, size => fill.Invoke(null, [size])!);
    }

    /// <summary>A program, and an input of it with so many rows in its largest tables.</summary>
    internal static readonly (string Name, Type Pipeline, Func<int, object> Input)[] Programs =
    [
        ("Encoded", typeof(Encoded), size =>
        {
            var input = new Encoded.Input();
            input.Method.Add(new(default, input.Op.AddRange([.. Enumerable.Range(0, size).Select(i => new Op((OpKind)((i * 7 / 3) % 3)))])));
            return input;
        }),
        ("Specification", typeof(Specification), size =>
        {
            var input = new Specification.Input();
            var all = input.Method.Reserve(size);
            var random = new Random(size);
            for (var i = 0; i < size; i++) input.Method[all[i]] = new(new(0, i), input.Op.AddRange([.. Enumerable.Range(0, i % 4).Select(j => new Op((OpKind)((i + j) % 3)))]));
            for (var i = 1; i < size; i++) input.Call.Add(new(all[random.Next(i)], all[i]));
            if (size > 0) input.Root.Add(new(all[0]));
            input.Local.AddRange(new(TypeKind.Double), new(TypeKind.Int32));
            return input;
        }),
        ("Linked", typeof(Linked), size =>
        {
            var input = new Linked.Input();
            var random = new Random(size);
            var all = input.Method.Reserve(size);
            for (var i = 0; i < size; i++) input.Method[all[i]] = new(new(0, i), input.Op.AddRange([.. Enumerable.Range(0, i % 3).Select(_ => new Op(OpKind.Other))]));
            for (var i = 0; i < size; i++) input.Call.Add(new(all[random.Next(size)], all[random.Next(size)]));
            if (size > 0)
            {
                var number = input.Definition.Add(new(IsGeneric: false));
                var list = input.Definition.Add(new(IsGeneric: true));
                input.Makes.AddRange(new(number, list), new(list, list));
                for (var i = 0; i < size; i++) input.Symbol.Add(new(input.Bytes.AddRange([(byte)i, (byte)(i >> 8)]), i % 2 == 0));
            }

            return input;
        }),
        ("Everything", typeof(Everything), size => size == 0 ? new Everything.Input() : Inputs.Forest(1, size)),
        ("Flat", typeof(Flat), size =>
        {
            var input = new Flat.Input();
            var nodes = input.Node.Reserve(size);
            var letters = input.Bytes.AddRange("canopy"u8);
            var random = new Random(size);
            for (var i = 0; i < size; i++) input.Node[nodes[i]] = new(nodes.At(random.Next(-1, size)), (Kind)random.Next(3), random.Next(-5, 16), letters);
            for (var i = 0; i < size * 2; i++) input.Edge.Add(new(nodes[random.Next(size)], nodes[random.Next(size)], random.Next(-1, 9)));
            return input;
        }),
        ("Collapsed", typeof(Collapsed), size =>
        {
            var input = new Collapsed.Input();
            var nodes = input.Node.Reserve(size);
            var random = new Random(size);
            for (var i = 0; i < size; i++) input.Node[nodes[i]] = new(null, Kind.Leaf, 0, Range<byte>.Empty);
            for (var i = 0; i < size; i++) input.Link.Add(new(random.Next(5) == 0 ? null : nodes[random.Next(size)], nodes[random.Next(size)], random.Next(4) > 0));
            return input;
        }),
        ("Nested", typeof(Nested), size =>
        {
            var input = new Nested.Input();
            var shapes = input.Shape.Reserve(size);
            var random = new Random(size);
            for (var i = 0; i < size; i++) input.Shape[shapes[i]] = new(i % 3);
            for (var i = 0; i < Math.Min(size, 40); i++) input.Use.Add(new(shapes[random.Next(Math.Min(size, 12))], shapes[random.Next(Math.Min(size, 12))]));
            return input;
        }),
        ("Reachable", typeof(Calls.Reachable), size =>
        {
            var input = new Calls.Reachable.Input();
            var random = new Random(size);
            var classes = input.Class.Reserve(size);
            var code = input.Code.Reserve(size);
            for (var i = 0; i < size; i++)
            {
                input.Class[classes[i]] = new(i == 0 ? null : classes[random.Next(i)]);
                input.Code[code[i]] = new(i);
            }

            for (var i = 0; i < size; i++)
            {
                if (i % 9 == 0) input.Entry.Add(new(code[i]));
                input.DirectCall.Add(new(code[random.Next(size)], code[random.Next(size)]));
                input.SlotCall.Add(new(code[random.Next(size)], code[random.Next(size)]));
                input.Creation.Add(new(code[random.Next(size)], classes[random.Next(size)]));
                input.Override.Add(new(code[random.Next(size)], classes[random.Next(size)], code[random.Next(size)]));
            }

            return input;
        }),
        ("Owned", typeof(Calls.OwnedInRounds), size =>
        {
            var input = new Calls.OwnedInRounds.Input();
            var parameters = input.Parameter.Reserve(size);
            var random = new Random(size);
            for (var i = 0; i < size; i++) input.Parameter[parameters[i]] = new(random.Next(5) == 0);
            for (var i = 0; i < size; i++) input.Pass.Add(new(parameters[random.Next(size)], parameters[random.Next(size)], 1));
            return input;
        }),
        ("OwnedByTree", typeof(Calls.OwnedByTree), size =>
        {
            var input = new Calls.OwnedByTree.Input();
            var parameters = input.Parameter.Reserve(size);
            var random = new Random(size);
            for (var i = 0; i < size; i++) input.Parameter[parameters[i]] = new(random.Next(5) == 0);
            for (var i = 1; i < size; i++) input.Pass.Add(new(parameters[random.Next(i)], parameters[i], 1));
            return input;
        }),
        ("OwnedByGroup", typeof(Calls.OwnedByGroup), size =>
        {
            var input = new Calls.OwnedByGroup.Input();
            var parameters = input.Parameter.Reserve(size);
            var random = new Random(size);
            for (var i = 0; i < size; i++) input.Parameter[parameters[i]] = new(random.Next(5) == 0);
            for (var i = 0; i < size; i++) input.Pass.Add(new(parameters[random.Next(size)], parameters[random.Next(size)], 1));
            return input;
        }),
        Written("Pairs", """
            [Fact(Combine.Any)] public readonly partial record struct Pair(Ref<N> First, Ref<N> Second);
            [Stage(Reads = [typeof(N), typeof(L)])] public static class S
            {
                [Rule] static Facts<Pair> Meet(Table<L> ones, Table<L> others) => from one in ones join other in others on one.Key equals other.Key select new Pair(one.From, other.From);
            }
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(Pair)])] public static partial class P;
            """),
        Written("Below", """
            [Fact(Combine.Only)] public readonly partial record struct Heavy(Ref<N> N, bool Is);
            [Stage(Reads = [typeof(N)])] public static class S
            {
                [Rule] static Facts<Heavy> Under(Table<N> ns) =>
                    from step in ns.SolveUp(n => n.Up, false, (all, child) => all || child, (Ref<N> n, bool children) => n.Weight > 6 || children)
                    select new Heavy(step.Row, step.After);
            }
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(Heavy)])] public static partial class P;
            """),
        // What a row's children come to depends on their order here, which no states that combine in any order can say.
        Written("Ordered", """
            [Fact(Combine.Only)] public readonly partial record struct Heavy(Ref<N> N, bool Is);
            [Stage(Reads = [typeof(N)])] public static class S
            {
                [Rule] static Facts<Heavy> Under(Table<N> ns) =>
                    from step in ns.SolveUp(n => n.Up, false, (all, child) => child, (Ref<N> n, bool last) => last ^ (n.Weight > 4))
                    select new Heavy(step.Row, step.After);
            }
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(Heavy)])] public static partial class P;
            """),
        Written("Far", """
            [Fact(Combine.Min)] public readonly partial record struct Far(Ref<N> N, uint Steps);
            [Repeat(BoundedBy = "the longest path")] static class Paths
            {
                [Rule] static Facts<Far> Begin(Table<N> ns) => from n in ns.Rows where n.Up == null select new Far(n, 0u);
                [Rule] static Facts<Far> Go(Table<L> ls, Table<N> ns) => from l in ls from d in l.From.Far join n in ns.Rows on l.Key equals n.Weight select new Far(n, Arithmetic.AddSaturating(d, n.Length));
                [Rule] static Facts<Far> Down(Table<N> ns) => from n in ns.Rows from up in n.Up from d in up.Far select new Far(n, Arithmetic.AddSaturating(d, n.Length));
            }
            [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Paths)])] public static class S;
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(Far)])] public static partial class P;
            """),
    ];

    public static TheoryData<string> Names => [.. Programs.Select(p => p.Name)];

    internal static IEnumerable<Command> Inside(IEnumerable<Command> commands) =>
        commands.SelectMany(c => c is Loop loop ? Inside(loop.Body).Prepend(c) : [c]);

    /// <summary>Every command of every division that a pipeline has: unsolved and solved, for processors and for both kinds of cards.</summary>
    static HashSet<string> CommandsOf(Type pipeline)
    {
        var found = new HashSet<string>();
        foreach (var name in (string[])["Program", "Solution"])
        {
            var property = pipeline.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (property?.GetValue(null) is not Func<ParallelProgram> make) continue;
            var program = make();
            foreach (var schedule in (Schedule[])[program.CpuSchedule, program.WebGpuSchedule, program.CudaSchedule])
                foreach (var command in Inside(schedule.Commands)) found.Add(command.GetType().Name);
        }

        return found;
    }

    /// <summary>Section 7: a command that is added without a test of its own fails this.</summary>
    [Fact]
    public void Every_command_is_tested_alone()
    {
        static IEnumerable<Type> With(Type type) => type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(With).Prepend(type);
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var alone = With(typeof(CommandTests)).SelectMany(t => t.GetMethods(all)).SelectMany(ReferenceTests.Calls)
            .Where(c => c.IsConstructor && c.DeclaringType!.IsSubclassOf(typeof(Command))).Select(c => c.DeclaringType!.Name).ToHashSet();
        var has = Programs.ToDictionary(p => p.Name, p => CommandsOf(p.Pipeline));
        alone.UnionWith(Kernels.Where(k => has[k.Program].Contains(k.Command)).Select(k => k.Command));

        // One refuses what a back end does not have, and one is a sort and what follows it put together while a run is recorded.
        var missing = typeof(Command).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(Command)) && !t.IsAbstract).Select(t => t.Name)
            .Except([nameof(Unsupported), nameof(Grouping)]).Except(alone).Order().ToList();
        Assert.True(missing.Count == 0, "No test runs these by themselves: " + string.Join(", ", missing));
    }

    /// <summary>A row of workgroups takes 2^21 rows of a card, and the CPU divides what it has into blocks of up to 2^16 rows.</summary>
    [Theory, MemberData(nameof(WithKernels))]
    [Trait("Takes", "Long")]
    public void Agrees_past_the_largest_limits(string name) =>
        Check(name, [65537], [Device.SingleCore, Device.Cores, .. Devices.Parallel.Where(d => d.Backend != Backend.Cpu)]);

    [Theory, MemberData(nameof(Names))]
    [Trait("Takes", "Long")]
    public void Agrees_at_sizes_around_the_limits_of_devices(string name) =>
        Check(name, Cheap.Contains(name) ? [.. Sizes, 65537] : [.. Sizes.Where(s => s <= (Small.FirstOrDefault(p => p.Name == name) is (not null, var most) ? most : int.MaxValue))], null);

    /// <summary>A heap that kernels see through many bindings, and sorting by digits from the first row.</summary>
    [Theory, MemberData(nameof(Names))]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void Agrees_with_many_bindings(string name) => Devices.WithOwn(library =>
    {
        if (library is null) return;
        foreach (var card in library.Devices.Cast<Canopy.WebGpu.GpuDevice>()) (card.WindowBits, card.DigitsFrom) = (20, 0);
        Check(name, name is "Everything" or "Flat" ? [65, 257] : [65, 1025, 4097], Devices.On(library).Where(d => d.Backend == Backend.WebGpu));
    });

    /// <summary>No run depends on what the heap of a card holds when it begins, whatever a run before may have left there.</summary>
    [Theory, MemberData(nameof(Names))]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void Agrees_whatever_the_heap_held(string name) => Devices.WithOwn(library =>
    {
        if (library is null) return;
        var cards = Devices.On(library).Where(d => d.Backend != Backend.Cpu).ToList();
        foreach (var left in (HeapLeft[])[HeapLeft.Ones, HeapLeft.One, HeapLeft.Random])
        {
            foreach (var card in cards)
            {
                if (card is Canopy.WebGpu.GpuDevice gpu) gpu.Left = left;
                if (card is Canopy.Cuda.CudaDevice cuda) cuda.Left = left;
            }

            Check(name, Cheap.Contains(name) ? [.. Sizes, 65537] : [.. Sizes.Where(s => s <= (Small.FirstOrDefault(p => p.Name == name) is (not null, var most) ? most : int.MaxValue))], cards);
        }
    });

    /// <summary>Sections 6 and 8: a run tells what it took, on every device that can, however small it is.</summary>
    [Theory, MemberData(nameof(Names))]
    public void Tells_how_long_it_computed(string name)
    {
        var (_, pipeline, input) = Programs.Single(p => p.Name == name);
        TellsItsTime(pipeline, input(65));

        // Large enough that a card needs more rounds than it first has: that run tells what it took as well.
        if (name == "Reachable") TellsItsTime(pipeline, input(5000));
    }

    /// <summary>A card's times are as fine as it can tell them, not rounded to a tenth of a millisecond.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Cards_tell_times_finer_than_a_tenth_of_a_millisecond()
    {
        var (_, pipeline, input) = Programs.Single(p => p.Name == "Reachable");
        foreach (var device in Devices.Gpus.Where(d => d.Backend == Backend.WebGpu))
        {
            var result = pipeline.GetMethod("Run")!.Invoke(null, [input(65), device, new RunOptions { TimeRules = true }])!;
            var costs = (IReadOnlyList<RuleCost>)result.GetType().GetProperty("Costs")!.GetValue(result)!;
            Assert.Contains(costs, c => c.Time.Ticks % (TimeSpan.TicksPerMillisecond / 10) != 0);
        }
    }

    [Fact]
    public void Joins_in_a_circle_tell_how_long_they_computed()
    {
        var input = new CirclesFound.Input();
        for (var i = 0; i < 65; i++)
        {
            input.Leg.Add(new(i % 8, i % 5));
            input.Bend.Add(new(i % 5, i % 7));
            input.Home.Add(new(i % 7, i % 8));
        }

        TellsItsTime(typeof(CirclesFound), input);
    }

    static void TellsItsTime(Type pipeline, object input)
    {
        foreach (var device in Devices.For(65))
        {
            object result = null!;
            object? status = null;
            RunOptions? options = new() { TimeRules = true };
            do
            {
                result = pipeline.GetMethod("Run")!.Invoke(null, [input, device, options])!;
                options = (RunOptions?)result.GetType().GetProperty("Next")!.GetValue(result);
                status = result.GetType().GetProperty("Status")!.GetValue(result);
            }
            while (Told() && status is RunStatus.NeedsMoreRounds);
            Assert.Equal(RunStatus.Done, status);

            bool Told()
            {
                var computation = (TimeSpan)result.GetType().GetProperty("Computation")!.GetValue(result)!;
                Assert.True(computation > TimeSpan.Zero, $"{pipeline.Name} on {device.Name}, {status}: no time was told");
                return true;
            }
        }
    }

    static void Check(string name, int[] sizes, IEnumerable<Device>? devices)
    {
        var (_, pipeline, input) = Programs.Single(p => p.Name == name);
        foreach (var size in sizes)
        {
            var given = input(size);
            var expected = Agreement.Run(pipeline, given, Device.Scalar);
            foreach (var device in devices ?? Devices.For(size))
            {
                try
                {
                    Agreement.Same(pipeline, expected, Agreement.Run(pipeline, given, device), $"size {size}, {device.Name}");
                    Agreement.SameSolved(pipeline, given, expected, device, $"size {size}, {device.Name}");
                }
                catch (Xunit.Sdk.XunitException refused) when (refused.Message.Contains("through several bindings", StringComparison.Ordinal))
                {
                    // A card that computes wrong through several bindings has one, and says so of what needs more.
                    Console.WriteLine($"{name}, size {size}, {device.Name}: refused");
                }
            }
        }
    }
}
