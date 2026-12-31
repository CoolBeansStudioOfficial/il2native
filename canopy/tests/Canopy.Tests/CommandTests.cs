using Canopy;
using Canopy.Cpu;
using Canopy.Cuda;
using Canopy.Parallel;
using Canopy.Scalar;

namespace CanopyTests;

/// <summary>Runs each command by itself on every parallel device, and compares it with a plain loop.</summary>
public partial class CommandTests
{
    /// <summary>
    /// Sizes around what one thread, one workgroup and one row of workgroups handle on a device, and around the powers
    /// of two at which sorting needs another round.
    /// </summary>
    public static TheoryData<int> Sizes => [0, 1, 2, 15, 16, 17, 31, 32, 33, 63, 64, 65, 255, 257, 1023, 1024, 1025, 2048, 2049, 4095, 4096, 4097, 8193, 65537, 100_000];

    /// <summary>One command on tables of its own, whose results are the outputs.</summary>
    sealed class Bench
    {
        readonly List<TablePlace> inputs = [];
        readonly List<TablePlace> outputs = [];
        readonly InputColumns given = new();
        string columns = "";
        int counts = 1;

        public int Count() => counts++;

        public int Column(char kind = 'n')
        {
            columns += kind;
            return columns.Length - 1;
        }

        /// <summary>A table with these columns: numbers of 32 or of 64 bits.</summary>
        public (int Rows, int[] Columns) Input(params Array[] values)
        {
            var kinds = string.Concat(values.Select(v => v is long[] ? 'w' : 'n'));
            var set = new ColumnSet(kinds, values[0].Length, new Store());
            for (var i = 0; i < values.Length; i++) set.Replace(i, values[i]);
            given.Tables.Add(set);
            var place = new TablePlace("in", false, Count(), [.. kinds.Select(Column)], 0, []);
            inputs.Add(place);
            return (place.Rows, place.Columns);
        }

        public int Bytes(byte[] values)
        {
            given.Bytes = values;
            var column = Column('b');
            inputs.Add(new("bytes", false, Count(), [column], 0, []));
            return column;
        }

        public void Output(int rows, params int[] table) => outputs.Add(new("out", true, rows, table, 0, []));

        public Schedule Schedule(params Command[] commands) =>
            new() { Columns = columns, Counts = counts, Inputs = inputs, Facts = outputs, Rules = [.. written], Commands = commands };

        readonly List<RulePlace> written = [];

        public void Writes(int size, int column) => written.Add(new("bytes", size, column));

        public DeviceResult Run(Schedule schedule, Device device)
        {
            var result = device.Run(new ParallelProgram(schedule, _ => { }, [], [], schedule, [], schedule), given, new());
            Assert.True(result.Status == RunStatus.Done, $"{device.Name}: {result.Status} {result.Problem}");
            return result;
        }

        public void Check(Command[] commands, Array[][] expected, byte[]? bytes = null, IEnumerable<Device>? devices = null, long? memory = null, int again = 0)
        {
            var schedule = Schedule(commands);
            var program = new ParallelProgram(schedule, _ => { }, [], [], schedule, [], schedule);
            foreach (var device in devices ?? Devices.For(given.Tables.Select(t => t.Rows).Append(given.Bytes?.Length ?? 0).Max()))
                CheckOn(device, program, expected, bytes, memory, again);
        }

        /// <summary>What a device says to commands, whatever that is.</summary>
        public DeviceResult Run(Device device, params Command[] commands)
        {
            var schedule = Schedule(commands);
            return device.Run(new(schedule, _ => { }, [], [], schedule, [], schedule), given, new());
        }

        /// <summary>The same for a program that may have been run before, with an input of the same shape.</summary>
        /// <param name="again">How many times it is run again with the options that the run before gives.</param>
        public void CheckOn(Device device, ParallelProgram program, Array[][] expected, byte[]? bytes = null, long? memory = null, int again = 0)
        {
            var result = device.Run(program, given, new() { Memory = memory });

            // A run that lacked memory or rounds says so, and whoever asked for it runs it again.
            for (var i = 0; i < 8 && result.Status is RunStatus.NeedsMoreRoom or RunStatus.NeedsMoreRounds; i++) result = device.Run(program, given, result.Next ?? new() { Memory = memory });
            for (var run = 0; run <= again; run++)
            {
                for (var i = 0; run > 0 && (i == 0 || (i < 8 && result.Status is RunStatus.NeedsMoreRoom or RunStatus.NeedsMoreRounds)); i++) result = device.Run(program, given, result.Next ?? new() { Memory = memory });
                Assert.True(result.Status == RunStatus.Done, $"{device.Name}: {result.Status} {result.Problem}");
                for (var table = 0; table < expected.Length; table++)
                    for (var column = 0; column < expected[table].Length; column++)
                        Same(expected[table][column], result.Facts[table]![column], $"{device.Name}, table {table}, column {column}, run {run}");
                if (bytes is not null) Same(bytes, result.Written["bytes"], device.Name);
            }
        }

        static void Same(Array expected, Array actual, string where)
        {
            var equal = (expected, actual) switch
            {
                (int[] a, int[] b) => a.AsSpan().SequenceEqual(b),
                (long[] a, long[] b) => a.AsSpan().SequenceEqual(b),
                (byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b),
                _ => false,
            };
            if (equal) return;
            var at = Enumerable.Range(0, Math.Min(expected.Length, actual.Length)).FirstOrDefault(i => !Equals(expected.GetValue(i), actual.GetValue(i)), -1);
            Assert.Fail($"{where}: {expected.Length} rows expected and {actual.Length} given"
                + (at < 0 ? "" : $". Row {at} is {actual.GetValue(at)}, not {expected.GetValue(at)}"));
        }
    }

    /// <summary>
    /// Commands that have nothing to do if a condition does not hold are one branch on CUDA. Whether it is taken or not, those after it find what they
    /// would have found without that: the row counts are zero, and columns that nobody made have no rows.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1000, 0)]
    [InlineData(1000, 3)]
    [InlineData(70_000, 0)]
    [InlineData(70_000, 1)]
    public void Skipped(int rows, int condition)
    {
        var random = new Random(rows + condition);
        var (keys, flags) = (Numbers(random, rows, 0, 1000), Numbers(random, rows, 0, 2));
        var test = new Bench();
        var (table, wide) = (test.Input(keys, flags), test.Input(Numbers(random, condition, 0, 9)));
        var (some, kept, total, all) = (test.Count(), test.Count(), test.Count(), test.Count());
        var columns = Enumerable.Range(0, 12).Select(_ => test.Column()).ToArray();
        var either = new Either(table.Rows, wide.Rows, some);
        Command[] body =
        [
            new Keep(table.Columns[1], some, kept, columns[0]),
            new Take(columns[0], kept, [table.Columns[0]], [columns[1]]),
            new Sort([columns[1]], kept, columns[2]),
            new Take(columns[2], kept, [columns[1]], [columns[3]]),
            new Scatter(columns[0], columns[3], kept, some, columns[4], -1),
            new Concat([kept, some], [[columns[3]], [columns[4]]], total, [columns[5]]),
            new Sort([columns[5]], total, columns[6]),
            new Take(columns[6], total, [columns[5]], [columns[7]]),
        ];

        // One command between them has nothing to do with them, and one after them needs what they make.
        Command[] commands =
        [
            either, .. body[..3], new Sort([table.Columns[0]], table.Rows, columns[8]), .. body[3..], new Take(columns[8], table.Rows, [table.Columns[0]], [columns[9]]),
            new Concat([table.Rows, total], [[columns[9]], [columns[7]]], all, [columns[10]]),
        ];
        test.Output(all, columns[10]);
        test.Output(kept, columns[3]);

        var skip = Assert.Single(Skip.FoundIn(commands, [table.Rows, wide.Rows]).OfType<Skip>());
        Assert.Equal(new Skip(some, body).Body, skip.Body);
        Assert.Equal([kept, total], skip.Made.Order());

        int[] sorted = condition == 0 ? [] : [.. keys.Where((_, i) => flags[i] != 0).Order()];
        var next = 0;
        int[] scattered = condition == 0 ? [] : [.. flags.Select(f => f != 0 ? sorted[next++] : -1)];
        test.Check(commands, [[(int[])[.. keys.Order(), .. sorted.Concat(scattered).OrderBy(v => (uint)v)]], [sorted]]);
    }

    static int[] Numbers(Random random, int size, int from, int to) => [.. Enumerable.Range(0, size).Select(_ => random.Next(from, to))];

    static int[] Sorted(int rows, params int[][] words) => [.. Enumerable.Range(0, rows).Order(Comparer<int>.Create((a, b) =>
    {
        foreach (var word in words)
            if (word[a] != word[b])
                return ((uint)word[a]).CompareTo((uint)word[b]);
        return a.CompareTo(b);
    }))];

    [Theory, MemberData(nameof(Sizes))]
    public void Keep(int size)
    {
        foreach (var most in (int[])[1, 2, 3, 40, 1000])
        {
            var bench = new Bench();
            var flags = Numbers(new(size), size, 0, most).Select(n => n == 0 ? 1 : 0).ToArray();
            var (rows, table) = bench.Input(flags);
            var (kept, index) = (bench.Count(), bench.Column());
            bench.Output(kept, index);
            bench.Check([new Keep(table[0], rows, kept, index)], [[Enumerable.Range(0, size).Where(i => flags[i] != 0).ToArray()]]);
        }
    }

    /// <summary>
    /// A place on a card begins at a multiple of four words, but a column says the length that was asked for, which tables take as how
    /// many entries they have. Lengths just below, at and above such a multiple.
    /// </summary>
    [Theory, InlineData(1), InlineData(3), InlineData(4), InlineData(5), InlineData(1022), InlineData(1023), InlineData(1024), InlineData(1025), InlineData(1026)]
    [Trait("Needs", "Cards")]
    public void Columns_say_the_length_asked_for(int size) => Devices.WithOwn(library =>
    {
        foreach (var card in library?.Devices.Cast<Canopy.WebGpu.GpuDevice>() ?? [])
        {
            var bench = new Bench();
            var (rows, table) = bench.Input(Enumerable.Repeat(1, size).ToArray());
            var (kept, index) = (bench.Count(), bench.Column());
            bench.Output(kept, index);
            bench.Check([new Keep(table[0], rows, kept, index)], [[Enumerable.Range(0, size).ToArray()]], devices: [card]);
            Assert.Equal(size, card.OutputSizes[index]);
        }
    });

    /// <summary>Bits of which hardly any, some, most or all are set.</summary>
    [Theory, MemberData(nameof(Sizes))]
    [Trait("Takes", "Long")]
    public void Unpack(int size)
    {
        foreach (var share in (double[])[0, 0.001, 0.05, 0.3, 0.9, 1])
        {
            var random = new Random(size);
            var bench = new Bench();
            var bits = new int[size];
            for (var i = 0; i < size; i++)
                for (var bit = 0; bit < 32; bit++) bits[i] |= random.NextDouble() < share ? 1 << bit : 0;
            var (words, table) = bench.Input(bits);
            var (kept, index) = (bench.Count(), bench.Column());
            bench.Output(kept, index);
            bench.Check([new Unpack(table[0], words, kept, index)], [[Enumerable.Range(0, 32 * size).Where(i => (bits[i >> 5] >> i & 1) != 0).ToArray()]], devices: Devices.For(32 * size));
        }
    }

    [Theory, MemberData(nameof(Sizes))]
    public void Expand(int size)
    {
        var bench = new Bench();
        var random = new Random(size);
        int[] starts = Numbers(random, size, 0, 1000), sizes = Numbers(random, size, -4, 6).Select(n => Math.Max(n, 0)).ToArray();
        var (rows, table) = bench.Input(starts, sizes);
        var (expanded, owner, row) = (bench.Count(), bench.Column(), bench.Column());
        bench.Output(expanded, owner, row);
        var all = Enumerable.Range(0, size).SelectMany(i => Enumerable.Range(0, sizes[i]).Select(j => (i, starts[i] + j))).ToList();
        bench.Check(
            [new Expand(table[0], table[1], rows, expanded, owner, row)], [[all.Select(p => p.i).ToArray(), all.Select(p => p.Item2).ToArray()]]);
    }

    /// <summary>Graphics cards sort long inputs by digits. Here they do it at every size.</summary>
    [Fact]
    public void Sort_by_digits() => Devices.WithOwn(library =>
    {
        foreach (var card in library?.Devices.Cast<Canopy.WebGpu.GpuDevice>() ?? []) card.DigitsFrom = 0;
        foreach (var size in ((IEnumerable<object[]>)Sizes).Select(s => (int)s[0]).Append(300_000)) SortOn(size, Devices.On(library));
    });

    /// <summary>
    /// Cards with large enough subgroups sort by a digit in one pass. Here they do it at every size, with a heap seen through several
    /// bindings that holds whatever a run before may have left.
    /// </summary>
    /// <param name="sweptRows">Up to how many rows, as a power of two, nothing is cleared between the passes.</param>
    [Theory, InlineData(nameof(HeapLeft.Ones), 28), InlineData(nameof(HeapLeft.One), 28), InlineData(nameof(HeapLeft.Random), 28), InlineData(nameof(HeapLeft.Random), 0)]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void Sort_in_one_sweep(string left, int sweptRows) => Devices.WithOwn(library =>
    {
        if (library is null) return;
        foreach (var card in library.Devices.Cast<Canopy.WebGpu.GpuDevice>())
        {
            (card.DigitsFrom, card.WindowBits, card.Left) = (0, 20, Enum.Parse<HeapLeft>(left));
            card.Bounds = card.Bounds with { SweptRowsInAPass = sweptRows };
        }

        foreach (var size in (int[])[1, 2, 3, 63, 255, 256, 4095, 4096, 4097, 8192, 8193, 100_000])
            SortOn(size, Devices.On(library).Where(d => d.Backend == Backend.WebGpu));

        // Keys that are one column, some of whose digits are the same for all rows: the lowest, a middle one, and all but one.
        foreach (var size in (int[])[300, 4097, 100_000])
            foreach (var (times, range) in (ReadOnlySpan<(int, int)>)[(1 << 16, 1000), (256, 3), (1, 200), (1 << 24, 100)])
            {
                var random = new Random(size);
                var bench = new Bench();
                int[] word = [.. Numbers(random, size, 0, range).Select(n => n * times - 5)];
                var (rows, table) = bench.Input(word);
                var orders = new[] { bench.Column(), bench.Column() };
                foreach (var order in orders) bench.Output(rows, order);
                bench.Check(
                    [new Sort(table, rows, orders[0]), new Sort(table, rows, orders[1], [int.MinValue])], [[Sorted(size, [word])], [Sorted(size, [.. word.Select(n => n ^ int.MinValue)])]],
                    devices: Devices.On(library).Where(d => d.Backend == Backend.WebGpu));
            }
    });

    [Theory, MemberData(nameof(Sizes)), InlineData(3), InlineData(256), InlineData(300), InlineData(3071), InlineData(3072), InlineData(3073), InlineData(5000), InlineData(1_000_000)]
    [Trait("Takes", "Long")]
    public void Sort(int size) => SortOn(size, null);

    static void SortOn(int size, IEnumerable<Device>? devices)
    {
        var random = new Random(size);
        // Each pair is what a word is between. Together they need less than 32 bits, exactly so many, or more, and some words none at all.
        int[][] shapes =
        [
            [int.MinValue, int.MaxValue], [0, 2, -3, 3], [5, 6], [0, 300, 0, 2, int.MinValue, int.MaxValue], [0, 3, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue],
            [100_000, 101_000, 7, 8, -500, 500, 0, 1000], [0, 1 << 16, -5, (1 << 16) - 5], [0, 1 << 20, 0, 1 << 20, 0, 1 << 20, 3, 4],
        ];
        foreach (var (shape, isSorted) in shapes.Select(s => (s, false)).Append((shapes[1], true)).Append((shapes[4], true)))
            foreach (var way in (int[])[0, 1, 2])
            {
                // As they are, with some bits turned around, or that and the first two as halves of one column.
                if (way == 2 && shape.Length < 4) continue;
                var bench = new Bench();
                int[][] words = [.. shape.Chunk(2).Select(r => Numbers(random, size, r[0], r[1]))];
                int[]? turns = way > 0 ? [.. words.Select(_ => ((int[])[0, int.MinValue, -1, int.MaxValue])[random.Next(4)])] : null;
                int[][] Turned() => [.. words.Select((w, i) => turns is null ? w : [.. w.Select(n => n ^ turns[i])])];
                if (isSorted && Sorted(size, Turned()) is var sorted) words = [.. words.Select(w => sorted.Select(i => w[i]).ToArray())];
                var (rows, table) = way == 2 ? bench.Input([words[0].Zip(words[1], (high, low) => (long)high << 32 | (uint)low).ToArray(), .. words[2..]]) : bench.Input(words);
                int[]? halves = way == 2 ? [2, 1, .. words[2..].Select(_ => 0)] : null;
                var order = bench.Column();
                bench.Output(rows, order);
                bench.Check([new Sort(way == 2 ? [table[0], .. table] : table, rows, order, turns, halves)], [[Sorted(size, Turned())]], devices: devices);
            }
    }

    /// <summary>Several sorts that need nothing from each other, of few rows and of many, in every round of a loop, and by more words than a key has bits.</summary>
    [Theory, InlineData(3), InlineData(100), InlineData(4000)]
    public void Sorts_in_a_loop(int size)
    {
        var random = new Random(size);
        var bench = new Bench();
        int[][] few = [Numbers(random, size, -9, 9), Numbers(random, size, 0, 1 << 30)], many = [Numbers(random, 3 * size, 0, 70), Numbers(random, 3 * size, -9, 9)];
        int[][] wide = [.. Enumerable.Range(0, 70).Select(i => Numbers(random, size, 0, i < 60 ? 2 : 100))];
        var ((rows, one), (more, other), (last, all)) = (bench.Input(few), bench.Input(many), bench.Input(wide));
        int[] orders = [bench.Column(), bench.Column(), bench.Column()], kept = [bench.Column(), bench.Column(), bench.Column()];
        bench.Output(rows, kept[0]);
        bench.Output(more, kept[1]);
        bench.Output(last, kept[2]);
        bench.Check(
            [
                .. kept.Zip((int[])[rows, more, last], (k, r) => new Scatter(Schedule.RowNumber, Schedule.RowNumber, r, r, k, 0)),
                new Loop(3, Rounds.Waits, [new Sort(one, rows, orders[0]), new Sort(other, more, orders[1]), new Sort(all, last, orders[2]), new Carry(orders, kept, [], [])]),
            ],
            [[Sorted(size, few)], [Sorted(3 * size, many)], [Sorted(size, wide)]]);
    }

    /// <summary>
    /// More rows than the caches of the processor hold, for which it sorts in other ways: numbers that are spread evenly, some of which
    /// nearly all begin with the same bits, few different ones, and so many bits that the row does not fit beside them, also where many rows or all but one
    /// are equal in what does.
    /// </summary>
    [Theory, InlineData("even"), InlineData("two words"), InlineData("uneven"), InlineData("few"), InlineData("long"), InlineData("alike"), InlineData("one apart")]
    public void Sort_beyond_the_caches(string shape)
    {
        var size = 1 << 20;
        while (!Canopy.Cpu.Sorting.IsFar(size)) size += size / 2;
        var random = new Random(size);
        int[][] words = shape switch
        {
            "even" => [Numbers(random, size, int.MinValue, int.MaxValue)],
            "two words" => [Numbers(random, size, 0, 200), Numbers(random, size, int.MinValue, int.MaxValue)],
            "uneven" => [[.. Numbers(random, size, 0, 1 << 20).Select((n, i) => i % 1000 == 0 ? n << 11 : n)]],
            "few" => [Numbers(random, size, 5, 90_000)],
            "alike" => [Alike(random, size, 20), Alike(random, size, 1000)],
            "one apart" => [Apart(size), Numbers(random, size, int.MinValue, int.MaxValue)],
            _ => [Numbers(random, size, int.MinValue, int.MaxValue), Numbers(random, size, int.MinValue, int.MaxValue)],
        };
        var bench = new Bench();
        var (rows, table) = bench.Input(words);
        var order = bench.Column();
        bench.Output(rows, order);
        var schedule = bench.Schedule(new Sort(table, rows, order));
        foreach (var device in (Device[])[Device.SingleCore, Device.Cores])
        {
            var sorted = (int[])bench.Run(schedule, device).Facts[0]![0];
            Assert.Equal(size, sorted.Length);

            // If each row comes after the one before it, all rows are there.
            for (var i = 1; i < size; i++)
            {
                var (a, b, before) = (sorted[i - 1], sorted[i], 0);
                foreach (var word in words)
                    if (before == 0)
                        before = ((uint)word[a]).CompareTo((uint)word[b]);
                if (before > 0 || (before == 0 && a >= b)) Assert.Fail($"{device.Name}: row {b} comes after row {a}");
            }
        }
    }

    /// <summary>
    /// Groups by the first of the words that rows were sorted by, also where rows were in order before, and where two words have too many bits for the place
    /// of a row beside them, and many rows are equal in all that has room there.
    /// </summary>
    [Theory, MemberData(nameof(Sizes))]
    public void Groups_after_a_sort(int size)
    {
        var random = new Random(size);
        foreach (var isSorted in (bool[])[false, true])
            foreach (var shape in (string[])["small", "large", "alike", "one apart"])
            {
                var bench = new Bench();
                var most = shape == "small" ? 4 : int.MaxValue;
                int[][] words = shape switch
                {
                    "alike" => [Alike(random, size, 5), Alike(random, size, 9)],
                    "one apart" => [Apart(size), Numbers(random, size, int.MinValue, int.MaxValue)],
                    _ => [Numbers(random, size, -2, 3), Numbers(random, size, 0, most), Numbers(random, size, 0, most)],
                };
                if (isSorted && Sorted(size, words) is var sorted) words = [.. words.Select(w => sorted.Select(i => w[i]).ToArray())];
                var (rows, table) = bench.Input(words);
                var order = bench.Column();
                var expected = Sorted(size, words);
                bench.Output(rows, order);
                var (commands, results) = (new List<Command> { new Sort(table, rows, order) }, new List<Array[]> { new Array[] { expected } });
                for (var count = 1; count <= words.Length; count++)
                {
                    var (groups, start, first) = (bench.Count(), bench.Column(), bench.Column());
                    bench.Output(groups, first);
                    commands.AddRange([new Divide(table[..count], order, rows, groups, start), new Pick(order, start, groups, false, first)]);
                    results.Add([expected.Where((row, i) => i == 0 || words[..count].Any(w => w[row] != w[expected[i - 1]])).ToArray()]);
                }

                bench.Check([.. commands], [.. results]);
            }
    }

    /// <summary>A few different numbers that are far from each other.</summary>
    static int[] Alike(Random random, int size, int different)
    {
        int[] all = [int.MinValue, int.MaxValue, .. Numbers(random, different, int.MinValue, int.MaxValue)];
        return [.. Numbers(random, size, 0, all.Length).Select(i => all[i])];
    }

    /// <summary>All the same but for one.</summary>
    static int[] Apart(int size) => [.. Enumerable.Range(0, size).Select(i => i == size / 3 ? int.MaxValue : 0)];

    /// <summary>Rows by keys that are places, also where most rows have one key, and where some keys are no places.</summary>
    [Theory, MemberData(nameof(Sizes)), InlineData(1_000_000)]
    public void Lists(int size)
    {
        var random = new Random(size);
        foreach (var word in Keys(random, size))
            foreach (var places in (int[])[1, Math.Max(size / 3, 2)])
                foreach (var isNumbered in (bool[])[false, true])
                {
                    var bench = new Bench();
                    var keys = word.Select(k => random.Next(20) == 0 ? -1 : k).ToArray();
                    var values = Numbers(random, size, 0, 1 << 20);
                    var (rows, table) = bench.Input(keys, values);
                    var (count, _) = bench.Input(new int[places]);
                    int start = bench.Column(), members = bench.Column(), own = bench.Column(), order = bench.Column(), sorted = bench.Column(), place = bench.Column(), begin = bench.Column(), taken = bench.Column();

                    // Cards put the rows of a key in any order, so each is compared once the lists are sorted.
                    var (kept, index, flags) = (bench.Count(), bench.Column(), keys.Select(k => (uint)k < (uint)places ? 1 : 0).ToArray());
                    var (all, given) = bench.Input(flags);
                    var expected = Enumerable.Range(0, size).Where(i => flags[i] != 0).OrderBy(i => keys[i]).ThenBy(i => isNumbered ? i : values[i]).ToList();
                    bench.Output(kept, own, sorted);
                    var starts = new int[places + 1];
                    foreach (var i in expected) starts[keys[i] + 1]++;
                    for (var i = 0; i < places; i++) starts[i + 1] += starts[i];
                    bench.Output(count, begin);
                    bench.Check(
                        [
                            new Gather(table[0], isNumbered ? Schedule.RowNumber : table[1], rows, count, start, members),
                            new Keep(given[0], all, kept, index),
                            new Take(index, kept, [table[0]], [taken]), new Sort([taken], kept, order), new Take(order, kept, [taken], [own]),
                            new Sort([own, members], kept, place), new Take(place, kept, [members], [sorted]),
                            new Scatter(Schedule.RowNumber, start, count, count, begin, 0),
                        ],
                        [[expected.Select(i => keys[i]).ToArray(), expected.Select(i => isNumbered ? i : values[i]).ToArray()], [starts[..places]]]);
                }
    }

    [Theory, MemberData(nameof(Sizes)), InlineData(1_000_000)]
    public void Groups(int size)
    {
        var random = new Random(size);
        foreach (var word in Keys(random, size))
        {
            var bench = new Bench();
            var values = Enumerable.Range(0, size).Select(_ => random.NextInt64(long.MinValue, long.MaxValue)).ToArray();
            var order = Sorted(size, word);
            var (rows, table) = bench.Input(word, order, values);
            var (groups, ends) = (bench.Count(), bench.Count());
            int start = bench.Column(), first = bench.Column(), last = bench.Column(), total = bench.Column('w'), before = bench.Column('w');
            bench.Output(groups, first, last, total);
            bench.Output(rows, before);
            var found = order.GroupBy(i => word[i]).ToList();
            var sums = new long[size];
            for (var i = 1; i < size; i++) sums[i] = unchecked(sums[i - 1] + values[i - 1]);
            bench.Check(
                [
                    new Divide([table[0]], table[1], rows, groups, start),
                    new Pick(table[1], start, groups, false, first),
                    new Pick(table[1], start, groups, true, last),
                    new GroupTotal(table[2], table[1], rows, start, groups, total),
                    new Canopy.Parallel.RunningTotal(table[2], rows, before),
                ],
                [
                    [found.Select(g => g.First()).ToArray(), found.Select(g => g.Last()).ToArray(), found.Select(g => g.Aggregate(0L, (s, i) => unchecked(s + values[i]))).ToArray()],
                    [sums],
                ]);
        }
    }

    /// <summary>Rows whose order nobody asks for are grouped with a table where the groups are few, and the groups come out in the order of their keys.</summary>
    [Theory, InlineData(5000), InlineData(5031), InlineData(100_000), InlineData(1_000_000), InlineData(1_000_017)]
    public void Groups_without_an_order(int size)
    {
        var random = new Random(size);
        foreach (var distinct in new[] { 1, 7, 2000, 20_000, size })
        foreach (var isSparse in new[] { false, true })
        {
            var names = Enumerable.Range(0, distinct).Select(i => isSparse ? random.Next(int.MinValue, int.MaxValue) : i).ToArray();
            var word = Enumerable.Range(0, size).Select(_ => names[random.Next(distinct)]).ToArray();
            var second = isSparse && distinct == 7 ? Numbers(random, size, -3, 3) : null;
            var values = Enumerable.Range(0, size).Select(_ => random.NextInt64(long.MinValue, long.MaxValue)).ToArray();
            var ranks = Numbers(random, size, -5, 5);
            var bench = new Bench();
            var (rows, table) = second is null ? bench.Input(word, values, ranks) : bench.Input(word, values, ranks, second);
            var words = second is null ? new[] { table[0] } : [table[0], table[3]];
            var groups = bench.Count();
            int order = bench.Column(), start = bench.Column(), first = bench.Column(), best = bench.Column(), last = bench.Column(), total = bench.Column('w');
            bench.Output(groups, first, best, last, total);
            // Groups are in the order of numbers without a sign, of those with one, or of those the other way around.
            var turn = size % 3 == 0 ? 0 : size % 3 == 1 ? int.MinValue : int.MaxValue;
            int[]? turns = turn != 0 ? [.. words.Select(_ => turn)] : null;
            int[] Turned(int[] numbers) => [.. numbers.Select(n => n ^ turn)];
            var sorted = second is null ? Sorted(size, Turned(word)) : Sorted(size, Turned(word), Turned(second));
            var found = sorted.GroupBy(i => (word[i], second?[i] ?? 0)).ToList();
            bench.Check(
                [
                    new Sort(words, rows, order, turns),
                    new Divide(words, order, rows, groups, start),
                    new Pick(order, start, groups, false, first),
                    new PickBest([table[2]], order, rows, start, groups, false, best),
                    new PickBest([table[2]], order, rows, start, groups, true, last),
                    new GroupTotal(table[1], order, rows, start, groups, total),
                ],
                [
                    [
                        found.Select(g => g.First()).ToArray(),
                        found.Select(g => g.OrderBy(i => (uint)ranks[i]).ThenBy(i => i).First()).ToArray(),
                        found.Select(g => g.OrderByDescending(i => (uint)ranks[i]).ThenByDescending(i => i).First()).ToArray(),
                        found.Select(g => g.Aggregate(0L, (s, i) => unchecked(s + values[i]))).ToArray(),
                    ],
                ]);
        }
    }

    /// <summary>What a key is in tables of different shapes: all the same, few, many, and one that most rows have.</summary>
    static IEnumerable<int[]> Keys(Random random, int size) =>
        [new int[size], Numbers(random, size, 0, 3), Numbers(random, size, 0, Math.Max(size / 2, 1)), [.. Numbers(random, size, 0, Math.Max(size / 50, 2)).Select(k => random.Next(10) == 0 ? k : 1)]];

    /// <summary>The best rows of groups by one word or several, where few values make many rows equal, or none are.</summary>
    [Theory, MemberData(nameof(Sizes)), InlineData(1_000_000)]
    [Trait("Takes", "Long")]
    public void Best_of_groups(int size)
    {
        var random = new Random(size);
        foreach (var word in Keys(random, size))
            foreach (var isSorted in (bool[])[false, true])
            {
                var bench = new Bench();
                int[][] values = [Numbers(random, size, int.MinValue, int.MaxValue), Numbers(random, size, -1, 2), Numbers(random, size, 0, 3), Numbers(random, size, 5, 7)];
                var key = isSorted ? word.Order().ToArray() : word;
                var order = Sorted(size, key);
                var (rows, table) = bench.Input([key, order, .. values]);
                var (groups, start) = (bench.Count(), bench.Column());
                var starts = Enumerable.Range(0, size).Where(i => i == 0 || key[order[i]] != key[order[i - 1]]).Append(size).ToArray();
                var by = isSorted ? Schedule.RowNumber : table[1];
                var (commands, results) = (new List<Command> { new Divide([table[0]], by, rows, groups, start) }, new List<int[]>());
                foreach (var words in (int[][])[[0], [1], [1, 0], [1, 2, 3], [1, 2, 3, 0]])
                    foreach (var last in (bool[])[false, true])
                    {
                        commands.Add(new PickBest([.. words.Select(w => table[2 + w])], by, rows, start, groups, last, bench.Column()));
                        var best = new int[starts.Length - 1];
                        for (var group = 0; group < best.Length; group++)
                        {
                            best[group] = order[starts[group]];
                            for (var i = starts[group] + 1; i < starts[group + 1]; i++)
                                if (Compare(words, order[i], best[group]) is var sign && (last ? sign > 0 : sign < 0))
                                    best[group] = order[i];
                        }

                        results.Add(best);
                    }

                bench.Output(groups, [.. commands.OfType<PickBest>().Select(c => c.Row)]);
                bench.Check([.. commands], [[.. results]]);

                int Compare(int[] words, int a, int b) => words.Select(w => ((uint)values[w][a]).CompareTo((uint)values[w][b])).FirstOrDefault(c => c != 0, a.CompareTo(b));
            }
    }

    /// <summary>
    /// So many rows that cards may group them by a hash table, which is given up if a sample was wrong about how many groups there are. What the totals
    /// are of is computed after the rows are sorted, and the rows of groups are looked up before their best ones are found. WebGPU only sorts them, which
    /// other tests cover, and some of its cards cannot have so much memory at once.
    /// </summary>
    [Theory]
    [InlineData(100, 0)]
    [InlineData(40_000, 0)]
    [InlineData(500_000, 0)]
    [InlineData(1_000, 2_500_000)]
    [InlineData(4_000_000, 0)]
    [Trait("Takes", "Long")]
    public void Groups_of_many_rows(int groups, int alone)
    {
        ManyGroups((1 << 22) + 1, groups, alone, library => Devices.On(library).Where(d => d is not Canopy.WebGpu.GpuDevice), 1L << 30);

        // Some cards of WebGPU give no buffer of the size that so many rows need. Their table is used from far fewer rows on.
        ManyGroups((1 << 19) + 1, groups, alone / 8, library =>
        {
            var cards = Devices.On(library).OfType<Canopy.WebGpu.GpuDevice>().ToList();
            foreach (var card in cards) card.Bounds = card.Bounds with { HashRows = 1u << 17 };
            return cards;
        }, 1L << 27);
    }

    static void ManyGroups(int size, int groups, int alone, Func<Canopy.WebGpu.WebGpuLibrary?, IEnumerable<Device>> on, long memory)
    {
        var random = new Random(groups);
        int[] low = new int[size], high = new int[size], value = Numbers(random, size, int.MinValue, int.MaxValue);
        for (var i = 0; i < size; i++)
        {
            // Some groups may have many rows, and all the others one, at the end where a few looks do not tell.
            var group = i < size - alone ? random.Next(groups) : groups + i;
            (low[i], high[i]) = (group * 7919, group % 3);
        }

        var bench = new Bench();
        var (rows, table) = bench.Input(high, low, value);
        var (count, order, start) = (bench.Count(), bench.Column(), bench.Column());
        int first = bench.Column(), last = bench.Column(), least = bench.Column(), before = bench.Column('w'), total = bench.Column('w'), key = bench.Column();
        bench.Output(count, first, key, least, last, total);
        var names = new Dictionary<(int, int), int>();
        var (firsts, leasts, lasts, totals) = (new List<int>(), new List<int>(), new List<int>(), new List<long>());
        for (var i = 0; i < size; i++)
        {
            if (names.TryAdd((high[i], low[i]), firsts.Count))
            {
                firsts.Add(i);
                leasts.Add(i);
                lasts.Add(i);
                totals.Add(i);
                continue;
            }

            var group = names[(high[i], low[i])];
            if ((uint)value[i] < (uint)value[leasts[group]]) leasts[group] = i;
            if ((uint)value[i] >= (uint)value[lasts[group]]) lasts[group] = i;
            totals[group] += i;
        }

        var sorted = names.OrderBy(n => n.Key.Item1).ThenBy(n => (uint)n.Key.Item2).Select(n => n.Value).ToArray();
        long[] ones = new long[size];
        Array.Fill(ones, 1);
        var (_, given) = bench.Input(ones);
        Devices.WithOwn(library =>
        {
            var devices = on(library).ToList();
            bench.Check(
            [
                new Sort([table[0], table[1]], rows, order), new Divide([table[0], table[1]], order, rows, count, start), new Pick(order, start, count, false, first),
                new Take(first, count, [table[1]], [key]), new PickBest([table[2]], order, rows, start, count, false, least),
                new Canopy.Parallel.RunningTotal(given[0], rows, before), new GroupTotal(before, order, rows, start, count, total),
                new PickBest([table[2]], order, rows, start, count, true, last),
            ],
            [[sorted.Select(g => firsts[g]).ToArray(), sorted.Select(g => low[firsts[g]]).ToArray(), sorted.Select(g => leasts[g]).ToArray(), sorted.Select(g => lasts[g]).ToArray(), sorted.Select(g => totals[g]).ToArray()]],
            devices: devices, memory: memory);

            // Far fewer groups than rows go by the table, and far more do not, on every card that has the table for so many rows.
            foreach (var card in devices.OfType<Canopy.WebGpu.GpuDevice>().Where(c => c.Bounds.HashRows == 1u << 17 && alone == 0))
                Assert.Equal(groups <= size / 8 ? size : 0, card.RowsByTable);
        });
    }

    [Theory, MemberData(nameof(Sizes))]
    public void Moves(int size)
    {
        var random = new Random(size);
        var bench = new Bench();
        var index = Enumerable.Range(0, size).ToArray();
        random.Shuffle(index);
        var small = Numbers(random, size, int.MinValue, int.MaxValue);
        var large = small.Select(n => n * 5_000_000_019L).ToArray();
        var (rows, table) = bench.Input(index, small, large);
        var (few, other) = bench.Input((int[])[7, 8], (long[])[9L, -10L]);
        int taken = bench.Column(), wide = bench.Column('w'), all = bench.Column(), allWide = bench.Column('w'), scattered = bench.Column(), filled = bench.Column();
        var total = bench.Count();
        bench.Output(rows, taken, wide, scattered);
        bench.Output(total, all, allWide, filled);
        var numbers = new int[size];
        for (var i = 0; i < size; i++) numbers[index[i]] = i;
        bench.Check(
            [
                new Take(table[0], rows, [table[1], table[2]], [taken, wide]),
                new Concat([rows, few, rows], [[table[1], table[2]], other, [table[1], table[2]]], total, [all, allWide]),
                new Scatter(table[0], Schedule.RowNumber, rows, rows, scattered, -1),
                new Scatter(table[0], table[1], rows, total, filled, -5),
            ],
            [
                [index.Select(i => small[i]).ToArray(), index.Select(i => large[i]).ToArray(), numbers],
                [
                    (int[])[.. small, 7, 8, .. small], (long[])[.. large, 9, -10, .. large],
                    (int[])[.. numbers.Select(i => small[i]), .. Enumerable.Repeat(-5, size + 2)],
                ],
            ]);
    }

    [Theory, MemberData(nameof(Sizes))]
    public void Places(int size)
    {
        var random = new Random(size);
        var bench = new Bench();
        var index = Enumerable.Range(0, size).ToArray();
        random.Shuffle(index);
        var small = Numbers(random, size, int.MinValue, int.MaxValue);
        var large = small.Select(n => n * 5_000_000_019L).ToArray();
        var (rows, table) = bench.Input(index, small, large);
        int own = bench.Column(), numbered = bench.Column(), wide = bench.Column('w'), inverse = bench.Column();
        bench.Output(rows, own, numbered, wide, inverse);
        var (numbers, moved) = (new int[size], new long[size]);
        for (var i = 0; i < size; i++) (numbers[index[i]], moved[index[i]]) = (i, large[i]);
        bench.Check(
            [
                new Scatter(Schedule.RowNumber, table[1], rows, rows, own, 0),
                new Scatter(Schedule.RowNumber, Schedule.RowNumber, rows, rows, numbered, 0),
                new Scatter(table[0], table[2], rows, rows, wide, 0),
                new Scatter(table[0], Schedule.RowNumber, rows, rows, inverse, -1),
            ],
            [[small, Enumerable.Range(0, size).ToArray(), moved, numbers]]);
    }

    /// <summary>Places that are in order already, that all lie far from the first one, and that are all in one stretch but for one.</summary>
    [Theory, MemberData(nameof(Sizes))]
    [Trait("Takes", "Long")]
    public void Places_in_a_part(int size)
    {
        var random = new Random(size);
        var bench = new Bench();
        var shuffled = Enumerable.Range(size, size).ToArray();
        random.Shuffle(shuffled);
        var inOrder = Enumerable.Range(0, size).Select(i => 2 * i + 1).ToArray();
        var apart = shuffled.Select((p, i) => i == size / 2 ? 0 : p).ToArray();
        var words = Numbers(random, size, int.MinValue, int.MaxValue);
        var large = words.Select(n => n * 5_000_000_019L).ToArray();
        var (rows, table) = bench.Input(shuffled, inOrder, apart, words, large);
        int far = bench.Column(), ordered = bench.Column('w'), one = bench.Column();
        var both = bench.Count();
        int first = bench.Column(), second = bench.Column();
        bench.Output(both, first, second, far, ordered, one);
        var (farThere, orderedThere, oneThere) = (Enumerable.Repeat(-1, 2 * size).ToArray(), new long[2 * size], Enumerable.Repeat(-1, 2 * size).ToArray());
        for (var i = 0; i < size; i++) (farThere[shuffled[i]], orderedThere[inOrder[i]], oneThere[apart[i]]) = (words[i], large[i], i);
        Command[] commands =
        [
            new Concat([rows, rows], [[table[3], table[0]], [table[3], table[0]]], both, [first, second]),
            new Scatter(table[0], table[3], rows, both, far, -1),
            new Scatter(table[1], table[4], rows, both, ordered, 0),
            new Scatter(table[2], Schedule.RowNumber, rows, both, one, -1),
        ];
        Array[][] expected = [[(int[])[.. words, .. words], (int[])[.. shuffled, .. shuffled], farThere, orderedThere, oneThere]];
        bench.Check(commands, expected);

        // Cards put many rows together by where they go first. Here they do that with few too.
        Devices.WithOwn(library =>
        {
            foreach (var card in Devices.On(library))
            {
                if (card is Canopy.WebGpu.GpuDevice gpu) gpu.Bounds = gpu.Bounds with { FarFrom = 0 };
                if (card is Canopy.Cuda.CudaDevice cuda) cuda.Bounds = Canopy.Cuda.CudaBounds.Usual with { FarRows = 0 };
            }

            bench.Check(commands, expected, devices: Devices.On(library).Where(d => d.Backend != Backend.Cpu));
        });
    }

    /// <summary>Lists of rows, more of them than the caches hold too, by one core and by several, with most rows in one list or in lists of their own.</summary>
    [Theory, InlineData(10), InlineData(100_000), InlineData(3_000_000)]
    public void Puts_rows_into_lists(int size)
    {
        var random = new Random(size);
        foreach (var isUneven in (bool[])[false, true])
        {
            var words = Numbers(random, size, int.MinValue, int.MaxValue);
            if (isUneven) words = [.. words.Select(w => w % 4 == 0 ? w : 7)];
            var left = Numbers(random, size, -1, 9);
            var index = new KeyIndex(0, 0, 0, size, KeyIndex.IntsFor(1));
            var expected = Enumerable.Range(0, size).Where(i => left[i] >= 0).OrderBy(i => index.Place(words[i])).ToArray();
            foreach (var workers in (Workers[])[new(1, int.MaxValue), new(4, 1 << 12)])
            {
                var starts = new int[size + 1];
                var members = Canopy.Cpu.Lists.Make(new ByWord(index, left, words), size, size, starts, count => new int[2 * count], workers, new());
                Assert.True(expected.SequenceEqual(Enumerable.Range(0, expected.Length).Select(at => index.Row(members, at))));
                Assert.True(Enumerable.Range(0, expected.Length).All(at => index.Has(members, at, words[expected[at]])));
                Assert.Equal((0, expected.Length), (starts[0], starts[size]));
                for (var at = 0; at < expected.Length; at++)
                    if (index.Place(words[expected[at]]) is var place && (at < starts[place] || at >= starts[place + 1])) Assert.Fail($"Row {expected[at]} is not at its place.");
            }
        }
    }

    /// <summary>
    /// Several commands that each sort many rows on the way and may run at the same time: lists that are long, which are put in order by sorting all rows, and places in any order.
    /// A card has room for what the tiles of one sort at a time say to each other. A run has little more memory than its tables need, and so the least room for that. With three small lists
    /// before it, one that sorts was the fourth beside others on CUDA, whose part of that room was the last and much too small for it.
    /// The cases with the most rows are for CUDA alone, because small cards cannot hold them.
    /// </summary>
    [Theory]
    [InlineData(5_000_000, 0, 2, 0)]
    [InlineData(5_000_000, 0, 1, 2)]
    [InlineData(5_000_000, 0, 5, 2)]
    [InlineData(12_000_000, 3, 1, 0)]
    [Trait("Needs", "Cards")]
    public void Several_that_sort_on_the_way_run_side_by_side(int size, int small, int lists, int scattered)
    {
        const int Places = 1000;
        var random = new Random(5);
        var bench = new Bench();
        int[][] keys = [.. Enumerable.Range(0, Math.Max(lists, scattered)).Select(k => Numbers(random, size, 0, Places).Select(n => n % 4 == 0 ? n : k).ToArray())];
        var shuffled = Enumerable.Range(0, size).ToArray();
        random.Shuffle(shuffled);
        var (rows, table) = scattered > 0 ? bench.Input([.. keys, shuffled]) : bench.Input([.. keys]);
        var (places, _) = bench.Input(new int[Places]);
        int[][] fewKeys = [.. Enumerable.Range(0, Math.Max(small, 1)).Select(_ => Numbers(random, Places, 0, Places))];
        var (fewRows, few) = bench.Input([.. fewKeys]);
        int[] fewStarts = [.. Enumerable.Range(0, small).Select(_ => bench.Column())], fewMembers = [.. Enumerable.Range(0, small).Select(_ => bench.Column())];
        int[] starts = [.. Enumerable.Range(0, lists).Select(_ => bench.Column())], members = [.. Enumerable.Range(0, lists).Select(_ => bench.Column())];
        int[] results = [.. Enumerable.Range(0, scattered).Select(_ => bench.Column())];
        bench.Output(rows, [.. members, .. results]);
        if (small > 0) bench.Output(fewRows, fewMembers);
        Array Scattered(int[] key)
        {
            var there = new int[size];
            for (var i = 0; i < size; i++) there[shuffled[i]] = key[i];
            return there;
        }

        // By counting, because to sort so many rows here would take longer than the test.
        static Array InOrder(int[] key)
        {
            var next = new int[Places + 1];
            foreach (var k in key) next[k + 1]++;
            for (var k = 0; k < Places; k++) next[k + 1] += next[k];
            var order = new int[key.Length];
            for (var i = 0; i < key.Length; i++) order[next[key[i]]++] = i;
            return order;
        }

        Array[] expected = [.. keys.Take(lists).Select(InOrder), .. keys.Take(scattered).Select(Scattered)];
        Array[][] all = small > 0 ? [expected, [.. fewKeys.Select(InOrder)]] : [expected];

        // On cards of its own, because the room for what tiles say stays as large as any program before has needed it.
        Devices.WithOwn(library => bench.Check(
            [
                .. fewMembers.Select((m, k) => new Gather(few[k], Schedule.RowNumber, fewRows, places, fewStarts[k], m, true)),
                .. members.Select((m, k) => new Gather(table[k], Schedule.RowNumber, rows, places, starts[k], m, true)),
                .. results.Select((r, k) => new Scatter(table[^1], table[k], rows, rows, r, null, true)),
            ],
            all, devices: Devices.On(library).Where(d => small > 0 || lists > 3 ? d.Backend == Backend.Cuda : d.Backend != Backend.Cpu), memory: 3L << 30, again: 4));
    }

    /// <summary>Each round doubles how far the links lead. The last loop has nothing to do from the start.</summary>
    [Theory, MemberData(nameof(Sizes))]
    public void Loop(int size)
    {
        foreach (var limit in (int[])[1, 2, 5])
        {
            var bench = new Bench();
            var links = Numbers(new(size), size, 0, Math.Max(size, 1));
            var (rows, table) = bench.Input(links);
            int link = bench.Column(), next = bench.Column(), numbers = bench.Column(), other = bench.Column();
            int none = bench.Count(), rounds = bench.Count();
            bench.Output(rows, link);
            bench.Output(rounds, numbers);
            var expected = links;
            for (var i = 0; i < limit; i++) expected = [.. expected.Select(l => expected[l])];
            bench.Check(
                [
                    new Scatter(Schedule.RowNumber, table[0], rows, rows, link, 0),
                    new Loop(limit, Rounds.Waits, [new Take(link, rows, [link], [next]), new Tally(rounds, Schedule.One), new Carry([next], [link], [], [])]),
                    new Loop(0, Rounds.Waits, [new Break([none]), new Take(link, rows, [link], [other]), new Tally(rounds, Schedule.One), new Carry([other], [link], [], [])]),
                    new Scatter(Schedule.RowNumber, Schedule.RowNumber, rounds, rounds, numbers, 0),
                ],
                [[expected], [Enumerable.Range(0, limit).ToArray()]]);
        }
    }

    [Theory, MemberData(nameof(Sizes))]
    public void WriteBytes(int size)
    {
        var random = new Random(size);
        var bench = new Bench();
        var input = new byte[size + 13];
        random.NextBytes(input);
        int[] lengths = new int[size * 3], first = new int[size * 3], second = new int[size * 3], third = new int[size * 3];
        var expected = new List<byte>();
        // Past a row of workgroups it is the number of rows and pieces that counts. Most of those pieces are empty, so that the bytes take
        // little of a card's memory, and pieces of every kind and length are among the rest.
        var isPastADispatch = size > 1 << 20;
        for (var i = 0; i < lengths.Length; i++)
        {
            var isEmpty = isPastADispatch && random.Next(8) != 0;
            if (random.Next(3) == 0)
            {
                (lengths[i], third[i]) = (isEmpty ? 0 : random.Next(4) == 0 ? random.Next(Math.Min(size, 200) + 13) : random.Next(7), -1);
                first[i] = random.Next(input.Length - lengths[i] + 1);
                expected.AddRange(input.AsSpan(first[i], lengths[i]));
                continue;
            }

            (lengths[i], first[i], second[i], third[i]) = (isEmpty ? 0 : random.Next(13), random.Next(), random.Next(), random.Next());
            expected.AddRange(((int[])[first[i], second[i], third[i]]).SelectMany(BitConverter.GetBytes).Take(lengths[i]));
        }

        var (_, table) = bench.Input(lengths, first, second, third);
        var (rows, _) = bench.Input(new int[size]);
        var bytes = bench.Bytes(input);
        var (length, output) = (bench.Count(), bench.Column('b'));
        bench.Writes(length, output);
        // So many pieces need more than a card gives a program without facts.
        bench.Check([new WriteBytes(rows, 3, table[0], table[1], table[2], table[3], bytes, length, output)], [], [.. expected], memory: isPastADispatch ? 200 << 20 : null);
    }

    /// <summary>
    /// Pieces of very different lengths: thousands without bytes between two that have some, ranges longer than what one warp or
    /// workgroup writes, and all of that together, from and to any place in a word.
    /// </summary>
    [Theory]
    [InlineData(1, 0, 70_001)]
    [InlineData(3000, 2999, 3)]
    [InlineData(20_000, 1500, 9)]
    [InlineData(500, 3, 5000)]
    [InlineData(9000, 40, 700)]
    [InlineData(70_000, 0, 3)]
    public void WriteBytes_of_any_length(int size, int empty, int most)
    {
        var random = new Random(size);
        var bench = new Bench();
        var input = new byte[most + 1000];
        random.NextBytes(input);
        int[] lengths = new int[size], first = new int[size], second = new int[size], third = new int[size];
        var expected = new List<byte>();
        for (var i = 0; i < size; i++)
        {
            var isEmpty = i % (empty + 1) != 0;
            var isRange = random.Next(2) == 0;
            (first[i], second[i], third[i]) = (isRange ? random.Next(1000) : random.Next(), random.Next(), isRange ? -1 : random.Next());
            lengths[i] = isEmpty ? 0 : isRange ? size == 1 ? most : random.Next(most + 1) : random.Next(13);
            expected.AddRange(isRange ? input.AsSpan(first[i], lengths[i]) : ((int[])[first[i], second[i], third[i]]).SelectMany(BitConverter.GetBytes).Take(lengths[i]).ToArray());
        }

        var (rows, table) = bench.Input(lengths, first, second, third);
        var bytes = bench.Bytes(input);
        var (length, output) = (bench.Count(), bench.Column('b'));
        bench.Writes(length, output);
        bench.Check([new WriteBytes(rows, 1, table[0], table[1], table[2], table[3], bytes, length, output)], [], [.. expected]);
    }

    /// <summary>
    /// Commands that need nothing from each other run at the same time, each with as many blocks as its rows need, and are left out
    /// without rows. Here each round has about half of the rows of the one before it, until there are none, and then all of them again.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(700)]
    [InlineData(100_000)]
    public void Commands_beside_each_other(int size)
    {
        const int Rounds = 25;
        var bench = new Bench();
        var random = new Random(size);
        int[] flags = Numbers(random, size, 0, 2), others = Numbers(random, size, 0, 2), word = Numbers(random, size, 0, 50), counts = Numbers(random, size, 0, 4);
        flags[0] = 0;
        var (rows, table) = bench.Input(flags, word, counts, others);
        int now = bench.Count(), kept = bench.Count(), counted = bench.Count(), expanded = bench.Count(), groups = bench.Count();
        int index = bench.Column(), second = bench.Column(), owner = bench.Column(), row = bench.Column(), order = bench.Column(), start = bench.Column();
        int[] all = [bench.Count(), bench.Count(), bench.Count(), bench.Count()], numbers = [.. all.Select(_ => bench.Column())];
        for (var i = 0; i < all.Length; i++) bench.Output(all[i], numbers[i]);
        var loop = new Loop(
            Rounds, Canopy.Parallel.Rounds.Waits,
            [
                new Keep(table[0], now, kept, index), new Keep(table[3], now, counted, second), new Expand(table[1], table[2], now, expanded, owner, row), new Sort([table[1]], now, order),
                new Divide([table[1]], order, now, groups, start),
                new Tally(all[0], kept), new Tally(all[1], counted), new Tally(all[2], expanded), new Tally(all[3], groups), new Carry([], [], [kept], [now]),
            ]);
        var expected = new int[all.Length];
        for (var time = 0; time < 2; time++)
            for (var (round, some) = (0, size); round < Rounds; round++, some = flags.Take(some).Sum())
            {
                expected[0] += flags.Take(some).Sum();
                expected[1] += others.Take(some).Sum();
                expected[2] += counts.Take(some).Sum();
                expected[3] += word.Take(some).Distinct().Count();
            }

        bench.Check(
            [new Tally(now, rows), loop, new Tally(now, rows), loop, .. all.Select((count, i) => new Scatter(Schedule.RowNumber, Schedule.RowNumber, count, count, numbers[i], 0))],
            [.. expected.Select(e => new Array[] { Enumerable.Range(0, e).ToArray() })]);
    }

    /// <summary>
    /// Commands with few rows in programs with so many columns that the list of what has a place is not kept near by, but in the card's
    /// memory. The commands that a preparation carries out itself must find their own columns then too.
    /// </summary>
    [Theory]
    [InlineData(5, 0)]
    [InlineData(5, 300)]
    [InlineData(5, 1200)]
    [InlineData(200, 1200)]
    [InlineData(3000, 1200)]
    public void Few_rows_among_many_columns(int size, int unused)
    {
        var random = new Random(size);
        var bench = new Bench();
        for (var i = 0; i < unused; i++) bench.Column();
        int[] starts = Numbers(random, size, 0, 1000), sizes = Numbers(random, size, 0, 4), flags = Numbers(random, size, 0, 2), index = [.. Enumerable.Range(0, size).Reverse()];
        var (rows, table) = bench.Input(starts, sizes, flags, index);
        int expanded = bench.Count(), kept = bench.Count(), total = bench.Count();
        int owner = bench.Column(), row = bench.Column(), found = bench.Column(), taken = bench.Column(), both = bench.Column(), scattered = bench.Column(), again = bench.Column();
        bench.Output(expanded, owner, row, again);
        bench.Output(kept, found);
        bench.Output(rows, taken, scattered);
        bench.Output(total, both);
        var all = Enumerable.Range(0, size).SelectMany(i => Enumerable.Range(0, sizes[i]).Select(j => (Owner: i, Row: starts[i] + j))).ToList();
        bench.Check(
            [
                new Expand(table[0], table[1], rows, expanded, owner, row), new Keep(table[2], rows, kept, found), new Take(table[3], rows, [table[0]], [taken]),
                new Take(owner, expanded, [taken], [again]), new Concat([rows, expanded], [[table[1]], [row]], total, [both]), new Scatter(table[3], table[0], rows, rows, scattered, 7),
            ],
            [
                [all.Select(p => p.Owner).ToArray(), all.Select(p => p.Row).ToArray(), all.Select(p => starts[index[p.Owner]]).ToArray()], [Enumerable.Range(0, size).Where(i => flags[i] != 0).ToArray()],
                [index.Select(i => starts[i]).ToArray(), index.Select(i => starts[i]).ToArray()], [(int[])[.. sizes, .. all.Select(p => p.Row)]],
            ]);
    }

    /// <summary>
    /// Whoever looks for a key in a table without rows still looks in the first place, which must be empty whatever was in that memory before.
    /// </summary>
    [Fact]
    public void Tables_without_rows_have_an_empty_place()
    {
        foreach (var isFirst in (bool[])[true, false])
        {
            var bench = new Bench();
            var (rows, table) = bench.Input(Enumerable.Repeat(396, isFirst ? 20_000 : 0).ToArray());
            var (two, _) = bench.Input(new int[2]);
            int start = bench.Column(), members = bench.Column(), copy = bench.Column(), again = bench.Column();
            if (isFirst)
            {
                // Leaves something in the memory that the second one gets.
                bench.Output(rows, copy, again);
                bench.Check([new Take(table[0], rows, [table[0], table[0]], [copy, again])], [[Enumerable.Repeat(396, 20_000).ToArray(), Enumerable.Repeat(396, 20_000).ToArray()]]);
                continue;
            }

            bench.Output(two, start);
            bench.Check([new Gather(table[0], Schedule.RowNumber, rows, rows, start, members)], [[new int[2]]]);
        }
    }

    /// <summary>
    /// Kernels on CUDA that look at each address first say where one is wrong, and the card goes on to work. A few rows are taken by a
    /// preparation, more by a kernel of their own.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(3000)]
    public void Wrong_addresses_are_found(int size)
    {
        if (Environment.GetEnvironmentVariable("CANOPY_CARDS") == "no") return;
        using var driver = CudaDriver.Open(isChecked: true);
        foreach (var isWrong in (bool[])[false, true, false])
        {
            var bench = new Bench();
            int[] values = [.. Enumerable.Range(0, size)], index = [.. values];
            if (isWrong) index[size / 2] = 1 << 28;
            var (rows, table) = bench.Input(values, index);
            var taken = bench.Column();
            bench.Output(rows, taken);
            foreach (var device in driver.Devices)
            {
                var result = bench.Run(device, new Take(table[1], rows, [table[0]], [taken]));
                if (isWrong) Assert.True(result.Status == RunStatus.DeviceLost && result.Problem!.Contains("outside of what the run has"), $"{result.Status} {result.Problem}");
                else Assert.True(result.Status == RunStatus.Done && result.Facts[0]![0] is int[] facts && facts.SequenceEqual(values), $"{result.Status} {result.Problem}");
            }
        }
    }

    /// <summary>
    /// A preparation has as much as there is room for near by. Each step and each launch is in one of them, once and in order, whether the steps
    /// have to be divided for the numbers they name, the launches for the room they take, or both.
    /// </summary>
    [Fact]
    public void Preparations_are_divided_into_what_fits()
    {
        const int Fixed = 16, Beginning = 9, InLaunch = 9, Ending = 5;
        var steps = Enumerable.Range(0, 96).SelectMany(i => new uint[] { (uint)Step.GrowExactly, (uint)(10_000 + 8 * i), (uint)(10_002 + 8 * i), (uint)(10_004 + 8 * i), (uint)i, (uint)(10_005 + 8 * i) }).ToList();
        for (var count = 1; count <= 400; count++)
        {
            var launches = Enumerable.Range(0, count).Select(j => new Launch(100 + 3 * j, j, j, 1, 101 + 3 * j, 102 + 3 * j) { Command = CudaCommands.Fill, Numbers = [100 + 3 * j] }).ToList();
            var scripts = CudaPreparing.Compile(steps, launches, 80, 40..80, 100, true, false).ToList();
            var (stepsFound, launched) = (new List<uint>(), new List<(uint Rows, uint Rule)>());
            foreach (var script in scripts)
            {
                var (words, named, groups, many) = ((int)script[0], (int)script[1], (int)script[3], (int)script[4]);
                Assert.Equal(script.Length, words);
                Assert.True(words <= 3584 && Fixed + named <= 1024, $"{count} launches: {words} words, {named} numbers");
                uint Number(uint near) => near < Fixed ? near : script[Beginning + near - Fixed];
                foreach (var group in script.Skip(Beginning + named).Take(groups))
                    for (var k = 0; k < (group >> 16 & 0x7fff); k++)
                    {
                        var at = (int)(group & 0xffff) + 6 * k;
                        stepsFound.AddRange([script[at], Number(script[at + 1]), Number(script[at + 2]), Number(script[at + 3]), script[at + 4], Number(script[at + 5])]);
                    }

                var (end, few) = (words - Ending, (int)script[words - Ending + 1]);
                if (scripts.Count(s => s[4] != 0) > 1) Assert.Equal(0, few);
                for (var i = 0; i < many; i++)
                {
                    var record = end - few - InLaunch * (many - i);
                    launched.Add((Number(script[record]), script[record + 1]));
                }
            }

            Assert.Equal(steps, stepsFound);
            Assert.Equal(launches.Select(l => ((uint)l.Rows, (uint)l.Rule)), launched);
        }
    }

    /// <summary>
    /// What a small command on CUDA works with is fetched by number, and some of its numbers are values that only look like the place of a
    /// column. The address and the bytes of each column stay together all the same.
    /// </summary>
    [Fact]
    public void Columns_of_small_commands_keep_their_sizes()
    {
        const int FirstSlot = 40, End = 100;
        for (var value = 0; value < End; value++)
        {
            Launch Of(string command, params int[] numbers) => new(20, 0, 0, 256) { Command = command, Numbers = numbers };
            var script = Assert.Single(CudaPreparing.Compile([], [Of(CudaCommands.Fill, 20, 50, value, 4), Of(CudaGrowing.Rehash, 21, 60, 1, 70)], 80, FirstSlot..80, End, true, false));
            foreach (var slot in (int[])[50, 60, 70])
            {
                var at = CudaPreparing.FetchedFor(script, slot);
                Assert.True(at >= 0 && script[at] == slot && script[at + 1] == slot + 1, $"value {value}, column at {slot}");
            }
        }
    }

    /// <summary>
    /// Programs that take turns on one device, with inputs that grow and shrink. What a device keeps for all programs is larger and smaller
    /// from run to run then, while each program has what it was prepared with before.
    /// </summary>
    [Fact]
    public void Programs_take_turns_with_more_and_less_memory() => Devices.WithOwn(library =>
    {
        var prepared = new Dictionary<int, ParallelProgram>();
        int[] sizes = [3_000_000, 700, 1_200_000, 3_000_000, 600_000, 1, 2_000_000, 150_000, 3_000_000, 1_200_000, 45_000, 850_000];
        foreach (var device in Devices.On(library).Where(d => d.Backend != Backend.Cpu))
            for (var turn = 0; turn < 3; turn++)
                for (var i = 0; i < sizes.Length; i++)
                    foreach (var which in (int[])[(i + turn) % 3, 0])
                    {
                        var size = sizes[(i + 5 * turn) % sizes.Length];
                        var bench = new Bench();
                        int[] flags = new int[size], others = new int[size];
                        for (var row = 0; row < size; row++) (flags[row], others[row]) = (row % 7 == 0 ? 1 : 0, row % 5 == 0 ? 1 : 0);
                        var (rows, table) = bench.Input(flags, others);
                        var (first, second) = (bench.Count(), bench.Count());
                        int one = bench.Column(), two = bench.Column(), order = bench.Column(), start = bench.Column();
                        var groups = bench.Count();
                        bench.Output(first, one);
                        bench.Output(second, two);
                        Command[] both = [new Keep(table[0], rows, first, one), new Keep(table[1], rows, second, two)];
                        Command[] commands = which switch
                        {
                            0 => both,
                            1 => [.. both, new Sort([table[1], table[0]], rows, order), new Divide([table[1]], order, rows, groups, start)],
                            _ => [.. both, new Divide([table[0]], Schedule.RowNumber, rows, groups, start)],
                        };
                        if (!prepared.TryGetValue(which, out var program))
                        {
                            var schedule = bench.Schedule(commands);
                            prepared[which] = program = new(schedule, _ => { }, [], [], schedule, [], schedule);
                        }

                        bench.CheckOn(device, program, [[Enumerable.Range(0, (size + 6) / 7).Select(n => 7 * n).ToArray()], [Enumerable.Range(0, (size + 4) / 5).Select(n => 5 * n).ToArray()]], memory: 1L << 28);
                    }
    });

    /// <summary>More rows than one dimension of workgroups holds, which is 2,097,152, and than two levels of totals hold.</summary>
    [Theory]
    [InlineData(2_097_151)]
    [InlineData(2_097_153)]
    public void Large(int size)
    {
        var bench = new Bench();
        var word = new int[size];
        for (var i = 0; i < size; i++) word[i] = (int)(i * 2654435761L % 1000);
        var flags = Array.ConvertAll(word, w => w < 10 ? 1 : 0);
        var (rows, table) = bench.Input(word, flags);
        var (kept, groups) = (bench.Count(), bench.Count());
        int index = bench.Column(), keptWord = bench.Column(), order = bench.Column(), start = bench.Column(), first = bench.Column(), last = bench.Column();
        bench.Output(kept, index);
        bench.Output(groups, first, last);
        var (firsts, lasts) = (new int[1000], new int[1000]);
        Array.Fill(firsts, -1);
        var expected = new List<int>();
        for (var i = 0; i < size; i++)
        {
            if (flags[i] != 0) expected.Add(i);
            if (firsts[word[i]] < 0) firsts[word[i]] = i;
            lasts[word[i]] = i;
        }

        Devices.WithOwn(library => bench.Check(
            [
                new Keep(table[1], rows, kept, index), new Sort([table[0]], rows, order), new Divide([table[0]], order, rows, groups, start),
                new Pick(order, start, groups, false, first), new Pick(order, start, groups, true, last),
            ],
            [[expected.ToArray()], [firsts, lasts]], devices: Devices.On(library)));
    }

    public static TheoryData<int, GrownCombine, int, bool> Growths
    {
        get
        {
            var data = new TheoryData<int, GrownCombine, int, bool>();
            foreach (var size in (int[])[0, 1, 3, 63, 64, 65, 500, 1025, 5000, 100_000, 700_000])
                foreach (var (combine, keys, isAboutRow) in ((GrownCombine, int, bool)[])[
                    (GrownCombine.None, 1, false), (GrownCombine.None, 2, false), (GrownCombine.None, 3, false), (GrownCombine.Smallest, 1, false), (GrownCombine.Largest, 2, false),
                    (GrownCombine.Smallest, 1, true), (GrownCombine.Union, 1, true)])
                    data.Add(size, combine, keys, isAboutRow);
            return data;
        }
    }

    /// <summary>
    /// A fact that gets longer in several rounds, some with many candidates that are there twice and some with few. Whatever finds its rows
    /// must grow with it. Only processors: a graphics card has a table of its own shape.
    /// </summary>
    [Theory, MemberData(nameof(Growths))]
    public void Grows(int size, GrownCombine combine, int keys, bool isAboutRow)
    {
        const int Round = 4;
        var random = new Random(size + keys);
        var (bench, places, values) = (new Bench(), Math.Max(size, 1), combine is GrownCombine.None ? 0 : 1);
        var (about, _) = bench.Input(new int[places]);
        int known = bench.Count(), added = bench.Count(), changed = bench.Count(), listed = bench.Count();
        int[] table = [.. Enumerable.Range(0, keys + values).Select(_ => bench.Column())];
        int If(bool isNeeded) => isNeeded ? bench.Column() : -1;
        var isSet = combine == GrownCombine.Union;
        int index = If(isAboutRow && !isSet), first = If(isAboutRow && isSet), count = If(isAboutRow && isSet), next = If(isAboutRow && isSet);
        int isNew = bench.Column(), isChanged = If(isAboutRow);
        var (commands, facts, last) = (new List<Command>(), new Dictionary<(int, int, int), uint>(), new HashSet<(int, int, int)>());
        for (var round = 0; round < Round; round++)
        {
            // Rounds with few candidates come after those with many. A key has zeros where it has fewer words.
            var rows = round % 2 == 0 ? size : Math.Min(size, 40);
            int[][] words = [.. Enumerable.Range(0, keys).Select(w => Numbers(random, rows, isAboutRow ? 0 : -places / 2, isAboutRow ? places : w == 0 ? places / 2 + 1 : 3)), .. values == 0 ? [] : new[] { Numbers(random, rows, isSet ? 0 : int.MinValue, isSet ? 3 : int.MaxValue) }];
            last.Clear();
            var given = Enumerable.Range(0, rows).GroupBy(i => (words[0][i], isSet || keys > 1 ? words[1][i] : 0, keys > 2 ? words[2][i] : 0), i => values == 0 || isSet ? 0u : (uint)words[keys][i]);
            foreach (var group in given)
            {
                var best = combine == GrownCombine.Largest ? group.Max() : group.Min();
                if (facts.TryGetValue(group.Key, out var held) && (combine == GrownCombine.Largest ? best <= held : best >= held)) continue;
                facts[group.Key] = best;
                last.Add(group.Key);
            }

            var (candidates, from) = bench.Input(words);
            commands.Add(new Merge(
                0, keys, values, combine, 0, 0, isAboutRow ? about : -1, candidates, from, from, known, table, index, first, count, next, added, isNew, isAboutRow ? changed : 0, isChanged, "two values", "", -1, [], -1));
        }

        // Which place a fact has means nothing, so they are compared in order.
        int[] Sorts(int rows, int[] of)
        {
            var (order, to) = (bench.Column(), of.Select(_ => bench.Column()).ToArray());
            commands.AddRange([new Sort(of, rows, order), new Take(order, rows, of, to)]);
            return to;
        }

        var ofNew = table.Select(_ => bench.Column()).ToArray();
        commands.Add(new Take(isNew, added, table, ofNew));
        bench.Output(known, Sorts(known, table));
        bench.Output(added, Sorts(added, ofNew));
        Array[] Expected(IEnumerable<(int, int, int)> of)
        {
            var all = of.Select(key => (int[])[.. ((int[])[key.Item1, key.Item2, key.Item3])[..(isSet ? 2 : keys)], .. values == 0 || isSet ? [] : new[] { (int)facts[key] }]).ToArray();
            int[][] words = [.. Enumerable.Range(0, keys + values).Select(w => all.Select(row => row[w]).ToArray())];
            var order = Sorted(all.Length, words);
            return [.. words.Select(w => order.Select(i => w[i]).ToArray())];
        }

        bench.Check(
            [.. commands], [Expected(facts.Keys), Expected(last)],
            devices: [.. size < 1000 ? Devices.References : [], Device.SingleCore, Device.Cores, new Canopy.Cpu.CpuDevice(new(4, Grain: 3))]);
    }

    /// <summary>
    /// So many rows that their totals need one more level. One column of them takes half of what every graphics card
    /// provides, so this is the only test that asks for more than that.
    /// </summary>
    [Fact]
    public void Largest()
    {
        const int Size = 16_777_217;
        var bench = new Bench();
        var flags = new int[Size];
        for (var i = 0; i < Size; i += 101) flags[i] = 1;
        flags[^1] = 1;
        var (rows, table) = bench.Input(flags);
        var (kept, index) = (bench.Count(), bench.Column());
        bench.Output(kept, index);
        Devices.WithOwn(library => bench.Check(
            [new Keep(table[0], rows, kept, index)],
            [[Enumerable.Range(0, Size).Where(i => flags[i] != 0).ToArray()]], devices: Devices.On(library), memory: 144 << 20));
    }
}
