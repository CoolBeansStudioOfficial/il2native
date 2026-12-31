using Canopy;
using Canopy.Parallel;

namespace CanopyTests;

/// <summary>
/// Section 7: commands are tested alone against the scalar version, at sizes around every device limit. These are the commands without
/// kernels that <see cref="CommandTests"/> did not have. <see cref="CommandProgramTests"/> has those with kernels, and
/// <see cref="Every_command_is_tested_alone"/> says when a command has no test.
/// </summary>
public partial class CommandTests
{
    /// <summary>Binding windows of this many words, so that a few hundred thousand rows cross them. Cards are opened with them here.</summary>
    const int Window = 19;

    /// <summary>
    /// Nothing, one, and one below, at and above what a subgroup (16, 32), a workgroup (64, 256), a tile (1,024, 3,072, 4,096), a binding
    /// window of 2^19 words and a row of workgroups (2^21 rows) take on a card, and the blocks of 64 and 2^16 rows of the CPU.
    /// </summary>
    internal static readonly int[] Limits =
    [
        0, 1, 2, 15, 16, 17, 31, 32, 33, 63, 64, 65, 255, 256, 257, 1023, 1024, 1025, 3071, 3072, 3073, 4095, 4096, 4097,
        65535, 65536, 65537, (1 << Window) - 1, 1 << Window, (1 << Window) + 1,
    ];

    /// <summary>More rows than one row of workgroups takes. Commands that only the CPU has do not run into it.</summary>
    internal static readonly int[] PastADispatch = [(1 << 21) - 1, 1 << 21, (1 << 21) + 1];

    static IReadOnlyList<Device> Processors(int size) =>
        [.. size <= 4097 ? Devices.References : [], Device.SingleCore, Device.Cores, new Canopy.Cpu.CpuDevice(new(4, Grain: 3))];

    static void OnEverything(int[] sizes, Func<int, (Bench Bench, Command[] Commands, Array[][] Expected)> of)
    {
        // A card is opened with its binding windows. Small ones for what fits behind all of them, and its own for what does not.
        foreach (var group in sizes.GroupBy(size => size <= (1 << Window) + 1))
            Devices.WithOwn(library =>
            {
                foreach (var card in library?.Devices.Cast<Canopy.WebGpu.GpuDevice>() ?? []) card.WindowBits = group.Key ? Window : card.WindowBits;
                foreach (var size in group)
                {
                    var (bench, commands, expected) = of(size);
                    foreach (var device in Devices.On(library).Concat(size <= 4097 ? Devices.References : []))
                    {
                        try
                        {
                            bench.Check(commands, expected, devices: [device]);
                        }
                        catch (Xunit.Sdk.XunitException refused) when (refused.Message.Contains("through several bindings", StringComparison.Ordinal))
                        {
                            // A card that computes wrong through several bindings has one, and says so of what needs more.
                            Console.WriteLine($"{size} rows, {device.Name}: refused");
                        }
                    }
                }
            });
    }

    /// <summary>One more row than a row of workgroups takes, for the commands that <see cref="CommandTests"/> has at smaller sizes.</summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Past_a_dispatch()
    {
        foreach (var command in (Action<int>[])[Keep, Expand, Moves, Places, Groups, Puts_rows_into_lists, Loop, WriteBytes, Sort])
            command((1 << 21) + 1);

        // Its rows are bits, 32 for each word.
        Unpack((1 << 16) + 1);
    }

    [Fact]
    public void RunningTotals() => OnEverything([.. Limits, .. PastADispatch], size =>
    {
        var bench = new Bench();
        var amounts = new long[size];
        var random = new Random(size);
        for (var i = 0; i < size; i++) amounts[i] = random.Next(8) == 0 ? long.MaxValue / 3 : random.Next(100);
        var (rows, table) = bench.Input(amounts);
        var before = bench.Column('w');
        bench.Output(rows, before);
        var expected = new long[size];
        for (var i = 1; i < size; i++) expected[i] = unchecked(expected[i - 1] + amounts[i - 1]);
        return (bench, [new RunningTotal(table[0], rows, before)], [[expected]]);
    });

    [Fact]
    public void Quotients() => OnEverything([.. Limits], size =>
    {
        var bench = new Bench();
        var values = Numbers(new(size), size, -100, 100);
        var (rows, table) = bench.Input(values);
        var (_, again) = bench.Input(values);
        var (third, whole) = (bench.Count(), bench.Count());
        bench.Output(third, table[0]);
        bench.Output(whole, again[0]);
        return (bench, [new Quotient(rows, 32, third), new Quotient(rows, 1, whole)], [[values[..((size + 31) / 32)]], [values]]);
    });

    [Fact]
    public void Eithers() => OnEverything([.. Limits], size =>
    {
        var bench = new Bench();
        var values = Numbers(new(size), size, -100, 100);
        var (rows, table) = bench.Input(values);
        var (none, _) = bench.Input(Array.Empty<int>());
        var (some, _) = bench.Input(new[] { 1, 2 });
        var (_, again) = bench.Input(values);
        var (without, with) = (bench.Count(), bench.Count());
        bench.Output(without, table[0]);
        bench.Output(with, again[0]);
        return (bench, [new Either(rows, none, without), new Either(rows, some, with)], [[Array.Empty<int>()], [values]]);
    });

    [Fact]
    public void Equal_row_counts() => Devices.WithOwn(library =>
    {
        foreach (var size in Limits)
        {
            var bench = new Bench();
            var (rows, table) = bench.Input(new int[size]);
            var (same, _) = bench.Input(new int[size]);
            var (more, _) = bench.Input(new int[size + 1]);
            bench.Output(rows, table);
            var schedule = bench.Schedule();
            foreach (var device in Devices.On(library).Concat(size <= 4097 ? Devices.References : []))
            {
                Assert.Equal(RunStatus.Done, bench.Run(device, new MustEqual(rows, same, "They differ.")).Status);
                var differ = bench.Run(device, new MustEqual(rows, more, "They differ."));
                Assert.Equal((RunStatus.Defect, "They differ."), (differ.Status, differ.Problem));
            }
        }
    });

    /// <summary>The first row of each row's group, found by one walk after another.</summary>
    static int[] GroupsOf(int rows, int[] from, int[] to, bool isEitherWay)
    {
        var links = Enumerable.Range(0, from.Length).Where(i => from[i] >= 0 && to[i] >= 0).ToList();
        var (ahead, back) = (new List<int>[rows], new List<int>[rows]);
        for (var i = 0; i < rows; i++) (ahead[i], back[i]) = ([], []);
        foreach (var i in links)
        {
            ahead[from[i]].Add(to[i]);
            back[to[i]].Add(from[i]);
            if (!isEitherWay) continue;
            ahead[to[i]].Add(from[i]);
            back[from[i]].Add(to[i]);
        }

        // Kosaraju: rows in the order in which a walk leaves them, then walks back from the last.
        var (seen, left, stack) = (new bool[rows], new List<int>(rows), new Stack<(int Row, int Next)>());
        for (var start = 0; start < rows; start++)
        {
            if (seen[start]) continue;
            seen[start] = true;
            stack.Push((start, 0));
            while (stack.TryPop(out var at))
            {
                if (at.Next == ahead[at.Row].Count)
                {
                    left.Add(at.Row);
                    continue;
                }

                stack.Push((at.Row, at.Next + 1));
                var next = ahead[at.Row][at.Next];
                if (seen[next]) continue;
                seen[next] = true;
                stack.Push((next, 0));
            }
        }

        var group = new int[rows];
        Array.Fill(group, -1);
        var walking = new Stack<int>();
        for (var l = rows - 1; l >= 0; l--)
        {
            if (group[left[l]] >= 0) continue;
            var members = new List<int>();
            group[left[l]] = 0;
            walking.Push(left[l]);
            while (walking.TryPop(out var row))
            {
                members.Add(row);
                foreach (var next in back[row].Where(n => group[n] < 0))
                {
                    group[next] = 0;
                    walking.Push(next);
                }
            }

            var first = members.Min();
            foreach (var member in members) group[member] = first;
        }

        return group;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Collapsed_links(bool isEitherWay)
    {
        foreach (var size in Limits)
        {
            var bench = new Bench();
            var random = new Random(size);

            // Links to rows nearby make long chains and circles of many sizes, and some have a missing end.
            var from = Numbers(random, size, -1, Math.Max(size, 1));
            var to = from.Select(f => f < 0 || random.Next(10) == 0 ? -1 : Math.Clamp(f + random.Next(-3, 4), 0, size - 1)).ToArray();
            var (rows, _) = bench.Input(new int[size]);
            var (links, table) = bench.Input(from, to);
            var group = bench.Column();
            bench.Output(rows, group);
            bench.Check([new Collapse(table[0], table[1], links, rows, group, isEitherWay)], [[GroupsOf(size, from, to, isEitherWay)]], devices: Processors(size));
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(2, 0)]
    [InlineData(2, 2)]
    [InlineData(int.MaxValue, 0)]
    [InlineData(int.MaxValue, 2)]
    public void Walks(int circle, int order)
    {
        foreach (var size in Limits)
        {
            var bench = new Bench();
            var random = new Random(size);

            // Each row links to an earlier one nearby or to none, so chains are long. A circle is two rows that lead to each other.
            var link = Enumerable.Range(0, size).Select(i => i == 0 || random.Next(100) == 0 ? -1 : Math.Max(i - random.Next(1, 4), 0)).ToArray();
            var from = Numbers(random, size, 0, 50).Select(n => n == 0 ? 1 : 0).ToArray();
            var isCircle = circle > 0 && size > 1;
            if (isCircle) (link[0], link[1], from[1]) = (1, 0, 1);

            // Or all rows are one circle, which walks that begin everywhere share.
            for (var i = 0; isCircle && circle > size && i < size; i++) (link[i], from[i]) = ((i + 1) % size, 1);

            // The same with rows before those that they link to, and with rows in any order.
            var name = Enumerable.Range(0, size).ToArray();
            if (order == 1) Array.Reverse(name);
            if (order == 2) random.Shuffle(name);
            var (links, starts) = (new int[size], new int[size]);
            for (var i = 0; i < size; i++) (links[name[i]], starts[name[i]]) = (link[i] < 0 ? -1 : name[link[i]], from[i]);
            (link, from) = (links, starts);
            var (rows, table) = bench.Input(from, link);
            var (loops, marks) = (bench.Count(), bench.Column());
            bench.Output(rows, marks);
            bench.Output(loops, table[0]);
            var expected = new int[size];
            for (var i = 0; i < size; i++)
                if (from[i] != 0)
                    for (var at = i; at >= 0 && expected[at] == 0; at = link[at])
                        expected[at] = 1;
            bench.Check([new Walk(table[0], table[1], rows, marks, loops)], [[expected], [from[..(isCircle ? 1 : 0)]]], devices: Processors(size));
        }
    }

    [Theory]
    [InlineData(GrownCombine.None, false)]
    [InlineData(GrownCombine.Smallest, false)]
    [InlineData(GrownCombine.Largest, false)]
    [InlineData(GrownCombine.Largest, true)]
    [InlineData(GrownCombine.Only, false)]
    [Trait("Takes", "Long")]
    public void Settled_facts(GrownCombine combine, bool isWide)
    {
        foreach (var size in Limits)
        foreach (var isInOrder in (bool[])[false, true])
        {
            var bench = new Bench();
            var random = new Random(size);
            var places = isInOrder ? size : size / 3 + 1;
            var keys = isInOrder ? Enumerable.Range(0, size).ToArray() : Numbers(random, size, 0, places);
            var values = keys.Select(k => combine == GrownCombine.Only ? k * 7L - size : random.NextInt64(long.MinValue, long.MaxValue)).Select(v => isWide ? v : (int)v).ToArray();
            Array column = isWide ? values : values.Select(v => (int)v).ToArray();
            var (rows, table) = bench.Input(keys, column);
            var (keyRows, _) = bench.Input(new int[places]);
            var (made, index) = (bench.Count(), bench.Column());
            int[] to = [bench.Column(), bench.Column(isWide ? 'w' : 'n')];
            bench.Output(made, to);
            bench.Output(keyRows, index);

            // Narrow words are compared as numbers without a sign, long ones with one.
            var best = new SortedDictionary<int, long>();
            for (var i = 0; i < size; i++)
            {
                var value = values[i];
                if (!best.TryGetValue(keys[i], out var held)) best[keys[i]] = value;
                else if (combine is GrownCombine.Smallest or GrownCombine.Largest
                    && (isWide ? value.CompareTo(held) : ((uint)value).CompareTo((uint)held)) * (combine == GrownCombine.Largest ? 1 : -1) > 0) best[keys[i]] = value;
            }

            var expected = Enumerable.Repeat(-1, places).ToArray();
            foreach (var (place, key) in best.Keys.Index().Select(p => (p.Index, p.Item))) expected[key] = place;

            // Any one of the values of a fact without a value that decides may be there.
            var kept = combine == GrownCombine.None ? best.Keys.Select(k => values[Array.IndexOf(keys, k)]).ToArray() : best.Values.ToArray();
            var words = combine == GrownCombine.None ? Array.Empty<int>() : [table[1]];
            var settle = new Settle(rows, table, words, combine, keyRows, made, to, index, "two values");
            if (combine == GrownCombine.None && !isInOrder)
            {
                foreach (var device in Processors(size))
                {
                    var result = bench.Run(device, settle);
                    Assert.Equal(best.Keys, (int[])result.Facts[0]![0]);
                    Assert.Equal(expected, (int[])result.Facts[1]![0]);
                }

                continue;
            }

            Array second = isWide ? kept : kept.Select(v => (int)v).ToArray();
            bench.Check([settle], [[best.Keys.ToArray(), second], [expected]], devices: Processors(size));
        }
    }

    [Fact]
    public void Two_values_of_one_settled_fact_are_a_defect()
    {
        foreach (var size in Limits.Where(s => s > 1))
        {
            var bench = new Bench();
            var keys = Enumerable.Range(0, size).Select(i => i % (size - 1)).ToArray();
            var (rows, table) = bench.Input(keys, Enumerable.Range(0, size).ToArray());
            var (keyRows, _) = bench.Input(new int[size]);
            var (made, index) = (bench.Count(), bench.Column());
            foreach (var device in Processors(size))
            {
                var result = bench.Run(device, new Settle(rows, table, [table[1]], GrownCombine.Only, keyRows, made, [bench.Column(), bench.Column()], index, "two values"));
                Assert.Equal((RunStatus.Defect, "two values"), (result.Status, result.Problem));
            }
        }
    }

    [Fact]
    public void Composed_pairs()
    {
        foreach (var size in Limits)
        foreach (var keys in (int[])[1 + size / 2, 1 + size / 64, size * 4 + 1])
        {
            // A few keys that lead to all rows would make far more pairs than rows.
            if ((long)size * size / keys > 1 << 22) continue;
            var bench = new Bench();
            var random = new Random(size + keys);
            var (fromWords, fromSays) = (Numbers(random, size, 0, keys), Numbers(random, size, 0, size + 1));
            var (toWords, toSays) = (Numbers(random, size, 0, keys), Numbers(random, size, 0, size + 1));

            // What a side says may lie far apart.
            if (keys % 2 == 0) fromSays = [.. fromSays.Select(f => f * (int.MaxValue / (size + 1)))];
            if (keys % 4 < 2) toSays = [.. toSays.Select(t => t * (int.MaxValue / (size + 1)))];
            var (fromRows, from) = bench.Input(fromWords, fromSays);
            var (toRows, to) = bench.Input(toWords, toSays);
            var made = bench.Count();
            int[] writes = [bench.Column(), bench.Column()];
            bench.Output(made, writes);
            var others = Enumerable.Range(0, size).ToLookup(i => toWords[i], i => toSays[i]);
            var expected = Enumerable.Range(0, size).SelectMany(i => others[fromWords[i]].Select(other => (fromSays[i], other))).Distinct().Order().ToList();
            foreach (var device in Processors(size))
            {
                var result = bench.Run(device, new Compose([from[0]], from[1], fromRows, [to[0]], to[1], toRows, made, writes));
                Assert.Equal(RunStatus.Done, result.Status);
                var pairs = ((int[])result.Facts[0]![0]).Zip((int[])result.Facts[0]![1]).ToList();
                Assert.True(expected.SequenceEqual(pairs), $"{device.Name}, {size} rows, {keys} keys: {pairs.Count} pairs, not {expected.Count}");
            }
        }
    }

    /// <summary>With a total for each pair: of what one side adds, the other, both multiplied, or a number for each time that it is found.</summary>
    /// <param name="fromKind">Whether one side adds nothing of its own, numbers of 32 bits, or of 64.</param>
    [Theory]
    [InlineData(0, 0, true), InlineData(0, 0, false), InlineData(1, 0, true), InlineData(0, 1, false), InlineData(1, 1, true), InlineData(2, 0, true), InlineData(0, 2, true), InlineData(2, 1, false)]
    [Trait("Takes", "Long")]
    public void Composed_totals(int fromKind, int toKind, bool isWide)
    {
        foreach (var size in Limits)
        foreach (var keys in (int[])[1 + size / 2, 1 + size / 64, size * 4 + 1])
        {
            if ((long)size * size / keys > 1 << 20) continue;
            var bench = new Bench();
            var random = new Random(size + keys);
            var (fromWords, fromSays, fromAdds) = (Numbers(random, size, 0, keys), Numbers(random, size, -size / 2, size / 2 + 1), Numbers(random, size, -5, 100));
            var (toWords, toSays, toAdds) = (Numbers(random, size, 0, keys), Numbers(random, size, -size / 2, size / 2 + 1), Numbers(random, size, -3, 1000));
            if (keys % 2 == 0) fromSays = [.. fromSays.Select(f => f * (int.MaxValue / (size + 1)))];
            if (keys % 4 < 2) toSays = [.. toSays.Select(t => t * (int.MaxValue / (size + 1)))];

            // Amounts of 64 bits are too large for 32, and totals of 32 bits wrap around.
            long Of(int kind, int[] adds, int row) => kind switch { 0 => 1, 1 => adds[row], _ => adds[row] * 10_000_000_000 };
            Array Amounts(int kind, int[] adds) => kind == 2 ? Enumerable.Range(0, size).Select(i => Of(2, adds, i)).ToArray() : adds;
            var (fromRows, from) = bench.Input(fromWords, fromSays, Amounts(fromKind, fromAdds));
            var (toRows, to) = bench.Input(toWords, toSays, Amounts(toKind, toAdds));
            var made = bench.Count();
            int[] writes = [bench.Column(), bench.Column(), bench.Column(isWide ? 'w' : 'n')];
            bench.Output(made, writes);
            const int Each = 3;

            // The order of numbers with a sign on one side, and without one on the other, or both the same.
            var (isFromSigned, isToSigned) = (size % 2 == 0, size % 3 == 0);
            uint Placed(int number, bool isSigned) => (uint)number ^ (isSigned ? 1u << 31 : 0);
            var others = Enumerable.Range(0, size).ToLookup(i => toWords[i]);
            var expected = Enumerable.Range(0, size)
                .SelectMany(i => others[fromWords[i]].Select(row => (First: fromSays[i], Last: toSays[row], Add: unchecked(Each * Of(fromKind, fromAdds, i) * Of(toKind, toAdds, row)))))
                .GroupBy(p => (p.First, p.Last)).OrderBy(g => (Placed(g.Key.First, isFromSigned), Placed(g.Key.Last, isToSigned))).Select(g => (g.Key.First, g.Key.Last, Total: g.Aggregate(0L, (sum, p) => unchecked(sum + p.Add)))).ToList();
            Array totals = isWide ? expected.Select(e => e.Total).ToArray() : expected.Select(e => unchecked((int)e.Total)).ToArray();
            bench.Check(
                [new Compose([from[0]], from[1], fromRows, [to[0]], to[1], toRows, made, writes, fromKind == 0 ? -1 : from[2], toKind == 0 ? -1 : to[2], Each, isFromSigned, isToSigned)],
                [[expected.Select(e => e.First).ToArray(), expected.Select(e => e.Last).ToArray(), totals]], devices: Processors(size));
        }
    }

    /// <summary>Rows of bits find a closure where the numbers call for it, and nothing otherwise, which leaves it to the rounds.</summary>
    [Fact]
    public void Closed_links()
    {
        var foundSome = false;
        foreach (var size in Limits)
        {
            var bench = new Bench();
            var random = new Random(size);
            var places = Math.Clamp(size / 4, 1, 400);
            var starts = Math.Min(size, 300);
            var (from, to) = (Numbers(random, size, 0, places), Numbers(random, size, 0, places));
            var (kept, moved) = (Enumerable.Range(0, starts).ToArray(), Numbers(random, starts, 0, places));
            var (before, facts) = bench.Input(kept, moved);
            var (links, linked) = bench.Input(from, to);
            var count = bench.Count();
            int[] result = [bench.Column(), bench.Column()];
            bench.Output(count, result);
            bench.Output(before, facts[0]);
            var ahead = Enumerable.Range(0, size).ToLookup(i => from[i], i => to[i]);
            var closure = new List<(int, int)>();
            var expected = new SortedSet<(int, int)>();
            if (starts * places >= 65536)
                for (var s = 0; s < starts; s++)
                {
                    var (seen, waiting) = (new HashSet<int> { moved[s] }, new Stack<int>([moved[s]]));
                    while (waiting.TryPop(out var at))
                        foreach (var next in ahead[at])
                            if (seen.Add(next))
                                waiting.Push(next);
                    foreach (var place in seen) expected.Add((kept[s], place));
                }

            foreach (var device in Processors(size))
            {
                var run = bench.Run(device, new Close(before, [0, 1, facts[0], facts[1], links, linked[0], linked[1], 0, 0, count, result[0], result[1]]));
                Assert.Equal(RunStatus.Done, run.Status);
                var found = ((int[])run.Facts[0]![0]).Zip((int[])run.Facts[0]![1]).ToList();
                var left = run.Facts[1]![0].Length;
                if (found.Count == 0) Assert.Equal(starts, left);
                else
                {
                    Assert.Equal(0, left);
                    Assert.True(expected.SequenceEqual(found), $"{device.Name}, {size} links: {found.Count} facts, not {expected.Count}");
                    foundSome = true;
                }
            }
        }

        Assert.True(foundSome, "Rows of bits found no closure.");
    }
}
