using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Examples;
using Canopy.Examples.Coverage;
using CoverageRun = Canopy.Examples.Coverage.Everything;

namespace CanopyTests;

public class ExampleTests
{
    static readonly RunOptions Everything = new() { Capture = true, Why = true };

    static Specification.Input Calls(int methods, params (int Caller, int Target)[] calls)
    {
        var input = new Specification.Input();
        var all = input.Method.Reserve(methods);
        for (var i = 0; i < methods; i++) input.Method[all[i]] = new(new(0, i), Range<Op>.Empty);
        foreach (var (caller, target) in calls) input.Call.Add(new(all[caller], all[target]));
        if (methods > 0) input.Root.Add(new(all[0]));
        return input;
    }

    [Fact]
    public void Calls_in_live_methods_make_their_targets_live()
    {
        var result = Specification.Run(Calls(6, (0, 1), (1, 2), (2, 1), (3, 4), (4, 5)), Device.Scalar, Everything);

        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Equal([0, 1, 2], result.Output!.Live.Select(live => live.Method.Identity.Member));
        Agreement.Check(typeof(Specification), result, 1);
    }

    [Fact]
    public void A_state_is_carried_within_each_method_only()
    {
        var input = new Specification.Input();
        foreach (var body in (OpKind[][])[[OpKind.EnterTry, OpKind.Other, OpKind.LeaveTry, OpKind.Other], [OpKind.EnterTry], [OpKind.Other]])
            input.Method.Add(new(default, input.Op.AddRange([.. body.Select(kind => new Op(kind))])));

        var result = Specification.Run(input, Device.Scalar, Everything);

        Assert.Equal(["Op#1", "Op#2"], result.Output!.Protected.Select(row => row.Op.ToString()));
        Agreement.Check(typeof(Specification), result, 2);
    }

    [Fact]
    public void Row_functions_choose_by_data()
    {
        var input = new Specification.Input();
        input.Local.AddRange(new(TypeKind.Double), new(TypeKind.Int32), new(TypeKind.Pointer));

        var result = Specification.Run(input, Device.Scalar, Everything);

        Assert.Equal([Width.Eight, Width.Four, Width.Pointer], result.Output!.LocalWidth.Select(row => row.Width));
    }

    [Fact]
    public void Loops_nested_rows_and_lengths_are_as_the_document_says()
    {
        var input = new Linked.Input();
        var methods = input.Method.Reserve(5);
        for (var i = 0; i < 5; i++) input.Method[methods[i]] = new(new(0, i), i == 1 ? input.Op.AddRange(new(), new(), new(), new()) : Range<Op>.Empty);
        foreach (var (caller, target) in ((int, int)[])[(0, 1), (1, 2), (2, 1), (2, 3), (4, 4)]) input.Call.Add(new(methods[caller], methods[target]));
        var number = input.Definition.Add(new(IsGeneric: false));
        var list = input.Definition.Add(new(IsGeneric: true));
        input.Makes.AddRange(new(number, list), new(list, list));
        input.Symbol.AddRange(new(input.Bytes.AddRange([.. "main"u8]), true), new(Range<byte>.Empty, false));

        var result = Linked.Run(input, Device.Scalar, Everything);

        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Equal([0, 1, 1, 3, 4], result.Output!.CallGroup.OrderBy(row => row.Method.Identity.Member).Select(row => row.Group.Identity.Member));
        Assert.Equal(9, result.Output.Constructed.Count());
        Assert.Equal([5, 1, .. "main"u8, 1, 0], result.Output.Names.ToArray());
        Assert.Equal(["0+1", "0+2", "1+1", "1+2", "2+1"], result.Output.Soon.Select(row => $"{row.Op.ToString()[3..]}+{row.Distance}"));
        Agreement.Check(typeof(Linked), result, 6);
    }

    [Fact]
    public void Why_a_method_is_live_has_an_answer()
    {
        var result = Specification.Run(Calls(3, (0, 1), (1, 2)), Device.Scalar, Everything);

        var why = result.Why(result.Output!.Live[2])!.ToString();

        Assert.Equal(
            """
            Live { Method = Method#2 } by Canopy.Examples.Reachability.CallsReach
              Call { Caller = Method#1, Target = Method#2 }
              Live { Method = Method#1 } by Canopy.Examples.Reachability.CallsReach
                Call { Caller = Method#0, Target = Method#1 }
                Live { Method = Method#0 } by Canopy.Examples.Reachability.RootsAreLive
                  Root { Method = Method#0 }

            """.ReplaceLineEndings("\n"), why);
    }

    [Fact]
    public void Recording_changes_no_result_and_an_input_can_be_used_again()
    {
        var input = Calls(4, (0, 3));
        var plain = Specification.Run(input, Device.Scalar);
        var recorded = Specification.Run(input, Device.Scalar, Everything);
        Assert.Equal(plain.Output!.Live.Select(l => l.ToString()), recorded.Output!.Live.Select(l => l.ToString()));
        Assert.Equal(plain.MemoryNeeded, recorded.MemoryNeeded);
        Assert.Throws<InvalidOperationException>(() => plain.Table<Live>());
        Assert.Throws<InvalidOperationException>(() => plain.Why(plain.Output!.Live[0]));
    }

    [Fact]
    public void Too_little_memory_gives_no_output_and_says_how_much_is_needed()
    {
        var input = Calls(50, [.. Enumerable.Range(0, 49).Select(i => (i, i + 1))]);
        var enough = Specification.Run(input, Device.Scalar);
        Assert.Equal(RunStatus.Done, Specification.Run(input, Device.Scalar, new() { Memory = enough.MemoryNeeded }).Status);

        for (var memory = 0L; memory < enough.MemoryNeeded; memory += 37)
        {
            var result = Specification.Run(input, Device.Scalar, new() { Memory = memory });
            Assert.Equal(RunStatus.NeedsMoreRoom, result.Status);
            Assert.Null(result.Output);
            Assert.InRange(result.MemoryNeeded, memory + 1, enough.MemoryNeeded);
        }
    }

    [Fact]
    public void Costs_name_every_rule_and_its_rounds()
    {
        var costs = Specification.Run(Calls(4, (0, 1), (1, 2), (2, 3)), Device.Scalar).Costs;
        var reach = Assert.Single(costs, c => c.Rule == "Canopy.Examples.Reachability.CallsReach");
        Assert.InRange(reach.Rounds, 2, 5);
        Assert.Equal(4, costs.Count);
    }

    [Fact]
    public void Input_rows_must_belong_to_the_input()
    {
        var other = new Specification.Input().Method.Add(default);
        var foreign = new Specification.Input();
        foreign.Root.Add(new(other));
        Assert.Throws<ArgumentException>(() => Specification.Run(foreign, Device.Scalar));

        var missing = new Specification.Input();
        missing.Root.Add(default);
        Assert.Throws<ArgumentException>(() => Specification.Run(missing, Device.Scalar));

        var unfilled = new Specification.Input();
        unfilled.Method.Reserve(1);
        Assert.Throws<ArgumentException>(() => Specification.Run(unfilled, Device.Scalar));
    }

    internal static CoverageRun.Input Forest(int seed, int size)
    {
        var random = new Random(seed);
        var input = new CoverageRun.Input();
        var nodes = input.Node.Reserve(size);
        var names = random.GetItems("aeiouXYZAE"u8, size * 4);
        for (var i = 0; i < size; i++)
        {
            var name = input.Bytes.AddRange(names.AsSpan(i * 4, random.Next(5)));
            input.Node[nodes[i]] = new(
                random.Next(4) == 0 ? null : nodes.At(random.Next(-1, i)), (Kind)random.Next(3), random.Next(-5, 16), name);
        }

        for (var i = 0; i < size * 2; i++)
            input.Edge.Add(new(nodes[random.Next(size)], nodes[random.Next(size)], random.Next(-1, 9)));
        var steps = input.Step.Reserve(size);
        for (var i = 0; i < size; i++)
            input.Step[steps[i]] = new(steps.At(i + random.Next(1, 4)), random.Next(6) == 0);
        return input;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(40)]
    [InlineData(70)]
    public void Every_part_of_the_language_means_the_same_in_the_plan(int size)
    {
        for (var seed = 0; seed < 8; seed++)
        {
            var result = CoverageRun.Run(size == 0 ? new() : Forest(seed, size), Device.Scalar, Everything);
            Assert.True(result.Status == RunStatus.Done, result.Problem);
            Agreement.Check(typeof(CoverageRun), result, seed);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(70)]
    [InlineData(600)]
    public void Every_part_of_the_language_means_the_same_on_every_device(int size)
    {
        for (var seed = 0; seed < 2; seed++)
        {
            var input = size == 0 ? new() : Forest(seed, size);
            var expected = Agreement.Run(typeof(CoverageRun), input, Device.Scalar);
            foreach (var device in Devices.For(10 * size))
                {
                Agreement.Same(typeof(CoverageRun), expected, Agreement.Run(typeof(CoverageRun), input, device), $"seed {seed}, {device.Name}");
                Agreement.SameSolved(typeof(CoverageRun), input, expected, device, $"seed {seed}, {device.Name}");
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(120)]
    public void Every_device_gives_the_same_tables_and_bytes(int size)
    {
        for (var seed = 0; seed < 4; seed++)
        {
            var input = new Flat.Input();
            var nodes = input.Node.Reserve(size);
            var letters = input.Bytes.AddRange([.. Enumerable.Range(0, 256).Select(i => (byte)i)]);
            var random = new Random(seed);
            for (var i = 0; i < size; i++)
                input.Node[nodes[i]] = new(
                    nodes.At(random.Next(-1, size)), (Kind)random.Next(3), random.Next(-5, 16),
                    random.Next(3) > 0 ? input.Bytes.AddRange("canopy"u8[random.Next(6)..]) : letters);
            for (var i = 0; i < size * 2; i++) input.Edge.Add(new(nodes[random.Next(size)], nodes[random.Next(size)], random.Next(-1, 9)));
            var expected = Agreement.Run(typeof(Flat), input, Device.Scalar);
            if (size <= 7) Agreement.Check(typeof(Flat), expected, seed);
            foreach (var device in Devices.For(size))
            {
                Agreement.Same(typeof(Flat), expected, Agreement.Run(typeof(Flat), input, device), $"seed {seed}, {device.Name}");
                Agreement.SameSolved(typeof(Flat), input, expected, device, $"seed {seed}, {device.Name}");
            }
        }
    }

    /// <summary>No output names an edge, so the order in which edges were added must not show.</summary>
    [Fact]
    public void Shuffled_inputs_give_the_same_tables_and_bytes()
    {
        const int Size = 100;
        var random = new Random(5);
        var edges = Enumerable.Range(0, Size * 3).Select(_ => (From: random.Next(Size), To: random.Next(Size), Length: random.Next(-1, 9))).ToArray();
        var expected = Flat.Run(Given(), Device.Scalar).Output!;
        Assert.NotEmpty(expected.Near);
        for (var order = 0; order < 3; order++)
        {
            random.Shuffle(edges);
            foreach (var device in Devices.For(Size).Prepend(Device.Scalar))
            {
                var result = Flat.Run(Given(), device);
                Assert.True(result.Status == RunStatus.Done, $"{device.Name}: {result.Problem}");
                var actual = result.Output!;
                Assert.Equal(expected.Neighbours.Select(r => r.ToString()), actual.Neighbours.Select(r => r.ToString()));
                Assert.Equal(expected.Near.Select(r => r.ToString()), actual.Near.Select(r => r.ToString()));
                Assert.Equal(expected.Heavy.Select(r => r.ToString()), actual.Heavy.Select(r => r.ToString()));
                Assert.True(expected.Text.Span.SequenceEqual(actual.Text.Span), $"{device.Name}: bytes differ");
            }
        }

        Flat.Input Given()
        {
            var input = new Flat.Input();
            var nodes = input.Node.Reserve(Size);
            var name = input.Bytes.AddRange("canopy"u8);
            for (var i = 0; i < Size; i++) input.Node[nodes[i]] = new(nodes.At(i / 2), (Kind)(i % 3), i % 16, name);
            foreach (var (from, to, length) in edges) input.Edge.Add(new(nodes[from], nodes[to], length));
            return input;
        }
    }

    [Fact]
    public void References_that_form_a_loop_are_a_defect()
    {
        var nodes = new CoverageRun.Input();
        var pair = nodes.Node.Reserve(2);
        nodes.Node[pair[0]] = new(pair.At(1), Kind.Leaf, 0, Range<byte>.Empty);
        nodes.Node[pair[1]] = new(pair.At(0), Kind.Leaf, 0, Range<byte>.Empty);
        var result = CoverageRun.Run(nodes, Device.Scalar);
        Assert.Equal(RunStatus.Defect, result.Status);
        Assert.Null(result.Output);
        Assert.Contains("form a loop", result.Problem);
    }

    [Fact]
    public void A_plan_survives_its_text_form()
    {
        foreach (var text in (string[])[Specification.Plan, CoverageRun.Plan])
            Assert.Equal(text, PlanText.Write(PlanText.Read<Pipeline>(text)));
        Assert.Throws<FormatException>(() => PlanText.Read<Pipeline>("(Nonsense)"));
    }

    [Fact]
    public void Leb128_takes_its_shortest_form()
    {
        Assert.Equal([0xE5, 0x8E, 0x26], Write.Unsigned(624485).Content.ToArray());
        Assert.Equal([0xC0, 0xBB, 0x78], Write.Signed(-123456).Content.ToArray());
        Assert.Equal([0x3F], Write.Signed(63).Content.ToArray());
        Assert.Equal([0xC0, 0x00], Write.Signed(64).Content.ToArray());
        Assert.Equal([0x40], Write.Signed(-64).Content.ToArray());
        Assert.Equal(10, Write.Unsigned(ulong.MaxValue).Content.Length);
        Assert.Equal("ab"u8.ToArray(), (Write.Byte(97) + Write.Nothing + Write.Byte(98)).Content.ToArray());
    }

    /// <summary>Methods with a few operations each, called in a tree from the second of them.</summary>
    static Specification.Input Methods(int methods)
    {
        var input = new Specification.Input();
        var all = input.Method.Reserve(methods);
        for (var i = 0; i < methods; i++)
            input.Method[all[i]] = new(new(0, i), input.Op.AddRange([.. Enumerable.Range(0, i % 5).Select(j => new Op((OpKind)((i + j) % 3)))]));
        for (var i = 1; i < methods; i++) input.Call.Add(new(all[i / 3], all[i]));
        input.Root.Add(new(all[1]));
        input.Local.AddRange(new(TypeKind.Double), new(TypeKind.Int32), new(TypeKind.Pointer));
        return input;
    }

    /// <summary>Section 2: the document's own examples, on every device and not only on scalar.</summary>
    [Fact]
    public void The_examples_agree_on_every_device()
    {
        var linked = new Linked.Input();
        var methods = linked.Method.Reserve(5);
        for (var i = 0; i < 5; i++) linked.Method[methods[i]] = new(new(0, i), i == 1 ? linked.Op.AddRange(new(), new(), new(), new()) : Range<Op>.Empty);
        foreach (var (caller, target) in ((int, int)[])[(0, 1), (1, 2), (2, 1), (2, 3), (4, 4)]) linked.Call.Add(new(methods[caller], methods[target]));
        var number = linked.Definition.Add(new(IsGeneric: false));
        var list = linked.Definition.Add(new(IsGeneric: true));
        linked.Makes.AddRange(new(number, list), new(list, list));
        linked.Symbol.AddRange(new(linked.Bytes.AddRange([.. "main"u8]), true), new(Range<byte>.Empty, false));
        foreach (var (type, input) in new (Type, object)[] { (typeof(Linked), linked), (typeof(Specification), Methods(70)) })
        {
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(70))
            {
                Agreement.Same(type, expected, Agreement.Run(type, input, device), device.Name);
                Agreement.SameSolved(type, input, expected, device, device.Name);
            }
        }
    }

    /// <summary>Section 6: why a fact holds, asked of every device.</summary>
    [Fact]
    public void Every_device_says_why()
    {
        var input = Methods(20);
        string Why(Device device)
        {
            RunResult<Specification.Output> result;
            do result = Specification.Run(input, device, new() { Why = true });
            while (result.Status == RunStatus.NeedsMoreRounds);
            return string.Join("\n", result.Output!.Live.Select(l => result.Why(l)!.ToString()).Concat(result.Output.Protected.Select(p => result.Why(p)!.ToString())));
        }

        var expected = Why(Device.Scalar);
        Assert.Contains("by Canopy.Examples.Reachability.CallsReach", expected);
        foreach (var device in Devices.For(20)) Assert.True(expected == Why(device), device.Name);
    }
}
