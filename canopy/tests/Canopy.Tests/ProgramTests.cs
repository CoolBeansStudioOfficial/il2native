using System.Reflection;
using System.Runtime.Loader;
using Canopy;
using Canopy.Cpu;
using Canopy.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CanopyTests;

public class ProgramTests
{
    const string Library = """
        namespace Shared;
        [Table] public readonly partial record struct Node(Ref<Node>? Parent, Range<Leaf> Leaves, int Size);
        [Table] public readonly partial record struct Leaf(Ref<Node> Owner, bool Marked);
        [Fact(Combine.Any)] public readonly partial record struct Seen(Ref<Leaf> Leaf);
        [Fact(Combine.Any)] public readonly partial record struct Big(Ref<Node> Node);

        [Stage(Reads = [typeof(Node), typeof(Leaf)])]
        public static class Find
        {
            [Rule] static Facts<Big> Large(Table<Node> nodes) => from node in nodes.Rows where Twice(node.Size) > 9 select new Big(node);
            static int Twice(int size) => size * 2;
            public static Write Entry(Ref<Node> node, int extra) => Write.Byte((byte)Twice(node.Size)) + (extra > 1 ? Write.Unsigned((ulong)extra) : Write.Nothing);
            public static Write Story(Ref<Node> node, int part) => part switch
            {
                0 => Write.Text("nothing"),
                1 => Write.Text("one ") + Entry(node, part + node.Size),
                2 => (node.Big ? Write.Text("big ") : Write.Text("small ")) + Tail(node, part, part * node.Size),
                _ => Tail(node, node.Size, 7) + Write.Text(" and more"),
            };
            static Write Tail(Ref<Node> node, int a, int b) => (a > 1 ? Write.Signed(a - b) : a > b ? Write.Unsigned((ulong)(uint)a) : Write.Byte(1)) + (b > 9 ? Write.UInt32((uint)(a * b)) : b > 7 ? Write.Byte(2) : Write.Byte((byte)Twice(node.Size)));
            [Rule] static Bytes Told(Table<Node> nodes) => (from node in nodes.Rows orderby node select node).WriteBytes(node => Story(node, 1));
            [Rule] static Bytes All(Table<Node> nodes) => (from node in nodes.Rows orderby node select node).WriteBytes(node => Entry(node, 300));
            [Rule] static Facts<Seen> After(Table<Leaf> leaves) =>
                from step in leaves.SolveSequence(false, (Leaf leaf, bool was) => was || leaf.Marked) where step.Before select new Seen(step.Row);
        }
        """;

    const string Consumer = """
        using Shared;
        [Fact(Combine.Sum)] public readonly partial record struct Count(Ref<Node> Node, int Leaves);
        [Stage(Reads = [typeof(Node), typeof(Leaf), typeof(Seen), typeof(Big)])]
        public static class Tally
        {
            [Rule] static Bytes Entries(Table<Seen> seen) => (from s in seen orderby s.Leaf select s.Leaf.Owner).WriteBytes(node => Write.Byte((byte)Find.Entry(node, 1).Size) + Find.Entry(node, 1));
            [Rule] static Bytes Stories(Table<Node> nodes) => (from node in nodes.Rows orderby node select node).WriteBytes(node => Write.Byte((byte)Find.Story(node, 2).Size) + Find.Story(node, 2));
            [Rule] static Facts<Count> Counts(Table<Seen> seen) => from s in seen where s.Leaf.Owner.Big select new Count(s.Leaf.Owner, 1);
        }
        [Pipeline(Inputs = [typeof(Node), typeof(Leaf)], Stages = [typeof(Find), typeof(Tally)], Outputs = [typeof(Count)])]
        public static partial class Whole;
        public static class Host
        {
            public static object Run()
            {
                var input = new Whole.Input();
                foreach (var size in (int[])[7, 1, 9])
                {
                    var node = input.Node.Reserve(1)[0];
                    var leaves = input.Leaf.AddRange(new(node, false), new(node, true), new(node, false), new(node, false));
                    input.Node[node] = new(null, leaves, size);
                }
                return Whole.Run(input, Device.Scalar, new RunOptions { Capture = true });
            }
        }
        """;

    [Fact]
    public void A_project_builds_on_a_rule_library_without_its_source()
    {
        var (library, errors) = Build.Compile(Library, "SharedRules");
        Assert.Empty(errors);
        var image = Build.Emit(library);
        var (consumer, problems) = Build.Compile(Consumer, "Consumer", MetadataReference.CreateFromImage(image));
        Assert.Empty(problems);

        var context = new AssemblyLoadContext("library", isCollectible: true);
        var shared = context.LoadFromStream(new MemoryStream(image));
        context.Resolving += (_, name) => name.Name == "SharedRules" ? shared : null;
        dynamic result = context.LoadFromStream(new MemoryStream(Build.Emit(consumer))).GetType("Host")!.GetMethod("Run")!.Invoke(null, null)!;

        Assert.Equal(RunStatus.Done, (RunStatus)result.Status);
        var counts = ((System.Collections.IEnumerable)result.Output.Count).Cast<object>().Select(c => c.ToString());
        Assert.Equal([14, 0xAC, 2, 2, 0xAC, 2, 18, 0xAC, 2], ((ReadOnlyMemory<byte>)result.Output.All).ToArray());
        Assert.Equal([1, 14, 1, 14, 1, 2, 1, 2, 1, 18, 1, 18], ((ReadOnlyMemory<byte>)result.Output.Entries).ToArray());
        Assert.Equal([9, .. "big "u8, 0x74, 28, 0, 0, 0, 8, .. "small "u8, 0, 2, 9, .. "big "u8, 0x70, 36, 0, 0, 0], ((ReadOnlyMemory<byte>)result.Output.Stories).ToArray());
        Assert.Equal(["Count { Node = Node#0, Leaves = 2 }", "Count { Node = Node#2, Leaves = 2 }"], counts);
    }

    /// <summary>
    /// One rule here makes something of nearly every row of a sequence, one of very few, one writes several pieces for some, and in between
    /// their numbers change from run to run of the same program.
    /// </summary>
    [Fact]
    public void Sequences_with_any_number_of_results_agree()
    {
        var program = Build.Load("""
            using Canopy;
            public enum Mood { Calm, Loud, Wild }
            [Table] public readonly partial record struct Sound(int Level, int At);
            [Fact(Combine.Any)] public readonly partial record struct Heard(Ref<Sound> Sound, int Level);
            [Fact(Combine.Any)] public readonly partial record struct Peak(Ref<Sound> Sound, int At, long Twice);
            static class Rules
            {
                static Mood Next(Sound s, Mood was) => s.Level > 90 ? Mood.Wild : s.Level > 50 ? Mood.Loud : s.Level < 3 ? Mood.Calm : was;
                [Rule] static Facts<Heard> Hears(Table<Sound> all) => from s in all.SolveSequence(Mood.Calm, (Sound s, Mood was) => Next(s, was)) where s.Before != Mood.Calm select new Heard(s.Row, s.Row.Level);
                [Rule] static Facts<Peak> Peaks(Table<Sound> all) => from s in all.SolveSequence(Mood.Calm, (Sound s, Mood was) => Next(s, was)) where s.Before == Mood.Wild && s.After == Mood.Calm select new Peak(s.Row, s.Row.At, s.Row.At * 2L);
                [Rule] static Bytes Notes(Table<Sound> all) => (from s in all.SolveSequence(Mood.Calm, (Sound s, Mood was) => Next(s, was)) where s.After == Mood.Loud orderby s.Row select s.Row).WriteBytes(r => Write.Byte((byte)r.Level) + Write.Unsigned((ulong)r.At) + Write.Text("!"));
            }
            [Stage(Reads = [typeof(Sound)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(Sound)], Stages = [typeof(S)], Outputs = [typeof(Heard), typeof(Peak)])] public static partial class Sounds;
            public static class Host
            {
                public static object Fill(int rows, int least)
                {
                    var (input, random) = (new Sounds.Input(), new System.Random(rows));
                    for (var i = 0; i < rows; i++) input.Sound.Add(new(random.Next(least, 100), i));
                    return input;
                }
            }
            """);
        var type = program.GetType("Sounds")!;
        var inputs = new (int Rows, int Least)[] { (30_000, 0), (30_000, 3), (30_000, 45), (5000, 0), (4000, 40), (100_000, 2), (1, 0), (100_000, 95) }
            .Select(s => program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [s.Rows, s.Least])!).Select(i => (Input: i, Expected: Agreement.Run(type, i, Device.Scalar))).ToList();
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library))
                foreach (var (input, expected) in inputs)
                    Agreement.Same(type, expected, Agreement.Run(type, input, device), device.Name);
        });
    }

    /// <summary>
    /// A state whose next value needs one small column of the row alone is found by a table on the CPU (see Rules/Machines.cs), by a register
    /// that moves every state on at once. Rows over several parts, whose states meet early, late or never, give what one row after another does.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Machines_that_a_table_drives_agree()
    {
        var program = Build.Load("""
            using Canopy;
            public enum Class { Other, Comma, Quote, Line, Return }
            public enum At : byte { RowStart, FieldStart, Unquoted, Quoted, QuoteSeen, Returned }
            [Table] public readonly partial record struct Letter(Class Kind);
            [Fact(Combine.Any)] public readonly partial record struct RowEnd(Ref<Letter> At, bool Quoted);
            [Fact(Combine.Any)] public readonly partial record struct Odd(Ref<Letter> At);
            static class Rules
            {
                static At Next(Class c, At s) => s switch
                {
                    At.Quoted => c == Class.Quote ? At.QuoteSeen : At.Quoted,
                    At.QuoteSeen => c switch { Class.Quote => At.Quoted, Class.Comma => At.FieldStart, Class.Line => At.RowStart, Class.Return => At.Returned, _ => At.Unquoted },
                    _ => c switch { Class.Comma => At.FieldStart, Class.Line => At.RowStart, Class.Return => At.Returned, Class.Quote => s == At.Unquoted ? At.Unquoted : At.Quoted, _ => At.Unquoted },
                };

                [Rule] static Facts<RowEnd> Ends(Table<Letter> all) => from s in all.SolveSequence(At.RowStart, (Letter l, At was) => Next(l.Kind, was)) where s.Row.Kind == Class.Line && s.Before != At.Quoted select new RowEnd(s.Row, s.After == At.RowStart);
                [Rule] static Facts<Odd> Quotes(Table<Letter> all) => from s in all.SolveSequence(false, (Letter l, bool odd) => l.Kind == Class.Quote ? !odd : odd) where s.Before && s.Row.Kind == Class.Comma select new Odd(s.Row);
            }
            [Stage(Reads = [typeof(Letter)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(Letter)], Stages = [typeof(S)], Outputs = [typeof(RowEnd), typeof(Odd)])] public static partial class Text;
            public static class Host
            {
                public static object Fill(int rows, int quotes)
                {
                    var (input, random) = (new Text.Input(), new System.Random(rows + quotes));
                    for (var i = 0; i < rows; i++) input.Letter.Add(new(random.Next(100) < quotes ? Class.Quote : (Class)(new[] { 0, 1, 3, 4 })[random.Next(4)]));
                    return input;
                }
            }
            """);
        var type = program.GetType("Text")!;
        var inputs = new (int Rows, int Quotes)[] { (0, 10), (1, 0), (7, 30), (1000, 10), (30_000, 0), (30_000, 1), (30_000, 30), (200_000, 1), (100_001, 90) }
            .Select(s => program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [s.Rows, s.Quotes])!).Select(i => (Input: i, Expected: Agreement.Run(type, i, Device.Scalar))).ToList();
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library))
                foreach (var (input, expected) in inputs)
                    Agreement.Same(type, expected, Agreement.Run(type, input, device), device.Name);
        });

        // The reference has no table: it finds the states in its own way.
        foreach (var device in Devices.References)
            foreach (var (input, expected) in inputs)
                Agreement.SameSolved(type, input, expected, device, device.Name);
    }

    /// <summary>
    /// A chain of many choices, each inside the one before. No back end branches at each: a WebGPU shader may not nest that deep.
    /// </summary>
    [Fact]
    public void A_long_chain_of_choices_runs_on_every_device()
    {
        var chain = string.Join("", Enumerable.Range(0, 200).Select(i => $"x == {i} ? {i * 7} : ")) + "x";
        var program = Build.Load($$"""
            using Canopy;
            [Table] public readonly partial record struct N(int Value);
            [Fact(Combine.Only)] public readonly partial record struct Got(Ref<N> N, int Is);
            static class Rules
            {
                static int Of(int x) => {{chain}};

                [Rule] static Facts<Got> All(Table<N> ns) => from n in ns.Rows select new Got(n, Of(n.Value));
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Got)])] public static partial class P;
            public static class Host
            {
                public static object Fill(int rows)
                {
                    var (input, random) = (new P.Input(), new System.Random(rows));
                    for (var i = 0; i < rows; i++) input.N.Add(new(random.Next(-5, 210)));
                    return input;
                }
            }
            """);
        var type = program.GetType("P")!;
        foreach (var rows in (int[])[0, 1, 1000])
        {
            var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(rows).Append(Device.Cores))
                Agreement.SameSolved(type, input, expected, device, $"{rows} rows, {device.Name}");
        }
    }

    /// <summary>
    /// A text of whole characters is read by a table as well: what the next state asks of a row are a few bools, also where a part of it that
    /// chooses a state asks nothing but the row. What the state is before a row and after it are both read.
    /// </summary>
    [Fact]
    public void Machines_that_read_characters_agree()
    {
        const string source = """
            using Canopy;
            public enum At : byte { RowStart, FieldStart, Unquoted, Quoted, QuoteSeen, Returned }
            [Table] public readonly partial record struct Letter(ushort C);
            [Fact(Combine.Any)] public readonly partial record struct RowEnd(Ref<Letter> At);
            [Fact(Combine.Only)] public readonly partial record struct Then(Ref<Letter> At, At Is);
            static class Rules
            {
                static bool IsLetter(ushort c) => c >= 'a' && c <= 'z';

                static At Outside(ushort c) => c == ',' ? At.FieldStart : c == '\n' ? At.RowStart : c == '\r' ? At.Returned : At.Unquoted;

                static At Next(ushort c, At s) =>
                    s == At.Quoted ? (c == '"' ? At.QuoteSeen : At.Quoted)
                    : c == '"' ? (s == At.Unquoted ? At.Unquoted : At.Quoted)
                    : IsLetter(c) ? At.Unquoted : Outside(c);

                [Rule] static Facts<RowEnd> Ends(Table<Letter> all) => from s in all.SolveSequence(At.RowStart, (Letter l, At was) => Next(l.C, was)) where s.Row.C == '\n' && s.Before != At.Quoted select new RowEnd(s.Row);
                [Rule] static Facts<Then> All(Table<Letter> all) => from s in all.SolveSequence(At.RowStart, (Letter l, At was) => Next(l.C, was)) select new Then(s.Row, s.After);
            }
            [Stage(Reads = [typeof(Letter)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(Letter)], Stages = [typeof(S)], Outputs = [typeof(RowEnd), typeof(Then)])] public static partial class Text;
            public static class Host
            {
                public static object Fill(int rows, int quotes)
                {
                    var (input, random) = (new Text.Input(), new System.Random(rows + quotes));
                    for (var i = 0; i < rows; i++) input.Letter.Add(new((ushort)(random.Next(100) < quotes ? '"' : ",\n\rab7\u4e2d"[random.Next(7)])));
                    return input;
                }
            }
            """;
        var along = Build.Compile(source).Compilation.SyntaxTrees.SelectMany(t => t.ToString().Split('\n')).Where(l => l.Contains("Parallel.Along(")).ToList();
        Assert.NotEmpty(along);
        Assert.All(along, line => Assert.DoesNotContain(", -1, -1, -1, -1) {", line));
        var program = Build.Load(source);
        var type = program.GetType("Text")!;
        foreach (var (rows, quotes) in (ValueTuple<int, int>[])[(0, 10), (1, 0), (2, 100), (50, 20), (3000, 10), (70_001, 0), (200_000, 1), (100_001, 60)])
        {
            var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows, quotes])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(rows).Append(Device.Cores).Append(new CpuDevice(new(16, 4096))).Append(new CpuDevice(new(5, 64) { Bounds = Canopy.Cpu.CpuBounds.Usual with { NearRows = 1 } })))
                Agreement.SameSolved(type, input, expected, device, $"{rows} rows, {quotes} quotes, {device.Name}");
        }
    }

    /// <summary>
    /// A machine of more than 16 states is found by a table too, by more shuffles a row. Here the states are turned round by one letter and
    /// halved by another, so that they stay apart over some stretches and meet over others.
    /// </summary>
    [Theory]
    [InlineData(17)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    [Trait("Takes", "Long")]
    public void Machines_of_many_states_that_a_table_drives_agree(int count)
    {
        var states = string.Join(", ", Enumerable.Range(0, count).Select(i => "S" + i));
        string Chain(Func<int, int> next) => string.Join("", Enumerable.Range(0, count - 1).Select(i => $"s == S.S{i} ? S.S{next(i)} : ")) + $"S.S{next(count - 1)}";
        var source = $$"""
            using Canopy;
            public enum S : byte { {{states}} }
            public enum Letter : byte { Stay, Turn, Halve }
            [Table] public readonly partial record struct N(Letter Kind);
            [Fact(Combine.Only)] public readonly partial record struct Got(Ref<N> N, S Is);
            static class Rules
            {
                static S Step(S s, Letter l) => l == Letter.Stay ? s : l == Letter.Turn ? {{Chain(i => (i + 1) % count)}} : {{Chain(i => i / 2)}};

                [Rule] static Facts<Got> Steps(Table<N> ns) => from s in ns.SolveSequence(S.S3, (N n, S was) => Step(was, n.Kind)) select new Got(s.Row, s.After);
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class Stepping;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Stepping)], Outputs = [typeof(Got)])] public static partial class P;
            public static class Host
            {
                public static object Fill(int rows, int halves)
                {
                    var (input, random) = (new P.Input(), new System.Random(rows + halves));
                    for (var i = 0; i < rows; i++) input.N.Add(new(random.Next(1000) < halves ? Letter.Halve : (Letter)random.Next(2)));
                    return input;
                }
            }
            """;
        var generated = Build.Compile(source).Compilation.SyntaxTrees.SelectMany(t => t.ToString().Split('\n')).Where(l => l.Contains("Parallel.Along(")).ToList();
        Assert.NotEmpty(generated);
        Assert.All(generated, line => Assert.DoesNotContain(", -1, -1, -1, -1)", line));
        var program = Build.Load(source);
        var type = program.GetType("P")!;
        foreach (var (rows, halves) in (ValueTuple<int, int>[])[(0, 0), (1, 0), (9, 0), (10_000, 0), (70_001, 1), (300_000, 100)])
        {
            var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows, halves])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(rows).Append(Device.Cores).Append(new CpuDevice(new(16, 4096))).Append(new CpuDevice(new(5, 64) { Bounds = Canopy.Cpu.CpuBounds.Usual with { NearRows = 1 } })))
                Agreement.SameSolved(type, input, expected, device, $"{rows} rows, {device.Name}");
        }
    }

    /// <summary>
    /// States whose next value sees the row through comparisons, on many rows. A step that only permutes them keeps all 32 apart for ever, so that each part would be gone
    /// over once for each, and one core goes over the rows alone. One that leads them together has parts gone over once for each that is left,
    /// with what is counted along the way. Both give what one row after another does.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void States_that_meet_or_stay_apart_agree_on_many_rows(bool isMeeting)
    {
        var states = string.Join(", ", Enumerable.Range(0, 32).Select(i => "S" + i));
        static string Chain(Func<int, int> next) => string.Join("", Enumerable.Range(0, 31).Select(i => $"s == S.S{i} ? S.S{next(i)} : ")) + $"S.S{next(31)}";
        var step = isMeeting
            ? $"turn == 0 ? {Chain(i => i / 2)} : turn == 1 ? s : {Chain(i => (i + 16) % 32)}"
            : $"turn == 0 ? s : turn == 1 ? {Chain(i => (i + 1) % 32)} : {Chain(i => (i + 2) % 32)}";
        var counted = isMeeting
            ? "[Rule] static Facts<Count> Counts(Table<N> ns) => from p in (from n in ns.Rows orderby n select n).RunningTotal(n => n.Weight) select new Count(p.Row, p.Before);"
            : "[Rule] static Facts<Count> Counts(Table<N> ns) => from n in ns.Rows select new Count(n, n.Weight);";
        var source = $$"""
            using Canopy;
            public enum S : byte { {{states}} }
            [Table] public readonly partial record struct N(int Turn, int Weight);
            [Fact(Combine.Only)] public readonly partial record struct Got(Ref<N> N, S Is);
            [Fact(Combine.Only)] public readonly partial record struct Count(Ref<N> N, long Before);
            static class Rules
            {
                static S Step(S s, int turn) => {{step}};

                [Rule] static Facts<Got> Steps(Table<N> ns) => from s in ns.SolveSequence(S.S3, (N n, S was) => Step(was, n.Turn + n.Weight)) select new Got(s.Row, s.After);
                {{counted}}
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class Stepping;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Stepping)], Outputs = [typeof(Got), typeof(Count)])] public static partial class P;
            public static class Host
            {
                public static object Fill(int rows)
                {
                    var (input, random) = (new P.Input(), new System.Random(rows));
                    for (var i = 0; i < rows; i++) input.N.Add(new(random.Next(2), random.Next(2)));
                    return input;
                }
            }
            """;
        // The step sees a row through what two comparisons say, so a table finds the state, for classes of rows that a kernel writes.
        var along = Build.Compile(source).Compilation.SyntaxTrees.SelectMany(t => t.ToString().Split('\n')).Single(l => l.Contains("Parallel.Along("));
        // With a running total beside them a table does not take the states, which is what keeps that way of dividing tested.
        if (isMeeting) Assert.Contains(", -1, -1, -1, -1) {", along);
        else Assert.DoesNotContain(", -1, -1, -1, -1) {", along);
        var program = Build.Load(source);
        var type = program.GetType("P")!;
        foreach (var rows in (int[])[1000, 70_000, 300_001])
        {
            var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(rows).Append(Device.Cores).Append(new CpuDevice(new(16, 4096))).Append(new CpuDevice(new(5, 64) { Bounds = Canopy.Cpu.CpuBounds.Usual with { NearRows = 1 } })))
                Agreement.SameSolved(type, input, expected, device, $"{rows} rows, {device.Name}");
        }
    }

    /// <summary>Every row has a result, and several say the same one value of another row, which threads of the processor claim together.</summary>
    [Fact]
    public void A_value_that_several_rows_say_agrees_beside_a_result_for_each()
    {
        var program = Build.Load("""
            using Canopy;
            [Table] public readonly partial record struct Group(int Size);
            [Table] public readonly partial record struct Member(Ref<Group> Of, int N);
            [Fact(Combine.Any)] public readonly partial record struct Twice(int N, Ref<Member> Member);
            [Fact(Combine.Only)] public readonly partial record struct Told(Ref<Group> Group, int Size);
            static class Rules
            {
                [Rule] static Facts<Twice> Each(Table<Member> all) => from m in all.Rows select new Twice(m.N * 2, m);
                [Rule] static Facts<Told> Say(Table<Member> all) => from m in all.Rows select new Told(m.Of, m.Of.Size + 1);
            }
            [Stage(Reads = [typeof(Group), typeof(Member)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(Group), typeof(Member)], Stages = [typeof(S)], Outputs = [typeof(Twice), typeof(Told)])] public static partial class P;
            public static class Host
            {
                public static object Fill(int rows)
                {
                    var (input, random) = (new P.Input(), new System.Random(3));
                    var groups = rows / 4 + 1;
                    var all = input.Group.Reserve(groups);
                    for (var i = 0; i < groups; i++) input.Group[all[i]] = new(random.Next(100));
                    for (var i = 0; i < rows; i++) input.Member.Add(new(all[random.Next(groups)], random.Next(1000)));
                    return input;
                }
            }
            """);
        var type = program.GetType("P")!;
        foreach (var rows in (int[])[5, 1000, 70_000])
        {
            var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(rows).Append(Device.Cores).Append(new CpuDevice(new(16, 4096))).Append(new CpuDevice(new(5, 64) { Bounds = Canopy.Cpu.CpuBounds.Usual with { NearRows = 1 } })))
                Agreement.SameSolved(type, input, expected, device, $"{rows} rows, {device.Name}");
        }
    }

    /// <summary>
    /// On CUDA what is made of a sequence has whatever is free, until it is known how much it is. Here about half of the rows make something, and each
    /// run has a little less memory, until one says that it needs more. So before that some results find no room at first.
    /// </summary>
    [Fact]
    public void Sequences_whose_results_find_no_room_at_first_agree()
    {
        var program = Build.Load("""
            using Canopy;
            public enum Four { A, B, C, D }
            [Table] public readonly partial record struct Sound(int Level);
            [Fact(Combine.Any)] public readonly partial record struct Heard(Ref<Sound> Sound);
            static class Rules
            {
                [Rule] static Facts<Heard> Hears(Table<Sound> all) => from s in all.SolveSequence(Four.A, (Sound s, Four was) => s.Level == 34 ? (was == Four.A ? Four.B : Four.A) : s.Level == 10 ? Four.C : was == Four.C ? Four.D : was) where s.After == Four.D select new Heard(s.Row);
            }
            [Stage(Reads = [typeof(Sound)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(Sound)], Stages = [typeof(S)], Outputs = [typeof(Heard)])] public static partial class Sounds;
            public static class Host
            {
                public static object Fill(int rows, int seed)
                {
                    var (input, random) = (new Sounds.Input(), new System.Random(seed));
                    for (var i = 0; i < rows; i++) input.Sound.Add(new(random.Next(9, 70)));
                    return input;
                }
            }
            """);
        var type = program.GetType("Sounds")!;
        object Of(object run, string name) => run.GetType().GetProperty(name)!.GetValue(run)!;
        object Fill(int rows, int seed) => program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows, seed])!;
        IReadOnlyList<string> Heard(object run) => [.. ((System.Collections.IEnumerable)Of(Of(run, "Output"), "Heard")).Cast<object>().Select(h => h.ToString()!)];
        object Run(object input, Device device, long? memory) => type.GetMethod("Run")!.Invoke(null, [input, device, new RunOptions { Memory = memory }])!;
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library).Where(d => d.Backend == Backend.Cuda))
                foreach (var rows in (int[])[20_000, 300_000])
                {
                    var (input, other) = (Fill(rows, 1), Fill(rows, 2));
                    var expected = Heard(Run(input, Device.Scalar, null));
                    var run = Run(input, device, null);
                    var runs = 0;
                    for (var memory = (long)Of(run, "MemoryNeeded"); RunStatus.Done.Equals(Of(run, "Status")); memory -= memory / 100, runs++)
                    {
                        // Something else is in the memory before each run, or it would find what the last one left.
                        Assert.Equal(expected, Heard(run));
                        Run(other, device, null);
                        run = Run(input, device, memory);
                    }

                    Assert.True(runs > 1 && RunStatus.NeedsMoreRoom.Equals(Of(run, "Status")), $"{runs} runs, {Of(run, "Status")}");
                }
        });
    }

    [Fact]
    public void The_same_source_gives_the_same_generated_code()
    {
        string Generated() => string.Join("\n", Build.Compile(Library).Compilation.SyntaxTrees.Select(t => t.ToString()));
        Assert.Equal(Generated(), Generated());
    }

    /// <summary>Rules that keep some rows because of what the rows themselves have, in columns of every size.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(300)]
    [InlineData(50_000)]
    public void Rows_are_kept_whatever_their_columns_are(int size)
    {
        var assembly = Build.Load("""
            public enum Kind : byte { A, B, C, D }
            [Table] public readonly partial record struct T(int A, short B, byte C, Kind D, bool E, uint F, long G, Ref<T>? H);
            [Fact(Combine.Any)] public readonly partial record struct Below(Ref<T> T, short B, bool E, Kind D);
            [Fact(Combine.Any)] public readonly partial record struct Most(int A, byte C);
            [Fact(Combine.Any)] public readonly partial record struct Some(int A, uint F);
            [Fact(Combine.Any)] public readonly partial record struct Wide(long G, int A);
            [Fact(Combine.Max)] public readonly partial record struct Linked(Ref<T> T, int B);
            static class Rules
            {
                [Rule] static Facts<Below> KeepsHalf(Table<T> ts) => from t in ts.Rows where t.A < 0 select new Below(t, (short)(t.B + 7), !t.E, t.D);
                [Rule] static Facts<Most> KeepsMost(Table<T> ts) => from t in ts.Rows where t.C != 5 where t.D != Kind.C || t.E select new Most(t.A * 3, (byte)(t.C - 9));
                [Rule] static Facts<Some> KeepsFew(Table<T> ts) => from t in ts.Rows where t.F > 4_200_000_000u && t.B <= 0 && Math.Max(t.A, 5) == 5 select new Some(t.A, t.F);
                [Rule] static Facts<Wide> KeepsWide(Table<T> ts) => from t in ts.Rows where t.B > 3 select new Wide(t.G, t.A);
                [Rule] static Facts<Linked> KeepsLinked(Table<T> ts) => from t in ts.Rows from h in t.H where h.E && t.C > 100 select new Linked(h, t.B);
            }
            [Stage(Reads = [typeof(T)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(T)], Stages = [typeof(S)], Outputs = [typeof(Below), typeof(Most), typeof(Some), typeof(Wide), typeof(Linked)])] public static partial class Keeps;
            public static class Host
            {
                public static object Fill(int size)
                {
                    var random = new Random(size);
                    var input = new Keeps.Input();
                    Ref<T>? last = null;
                    for (var i = 0; i < size; i++)
                    {
                        var row = input.T.Add(new(random.Next(int.MinValue, int.MaxValue), (short)random.Next(), (byte)random.Next(), (Kind)random.Next(4), random.Next(2) == 0, (uint)random.NextInt64(), random.NextInt64(), random.Next(3) == 0 ? null : last));
                        if (random.Next(4) == 0) last = row;
                    }

                    return input;
                }
            }
            """);
        var pipeline = assembly.GetType("Keeps")!;
        var input = assembly.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [size])!;
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        foreach (var device in Devices.For(size)) Agreement.SameSolved(pipeline, input, expected, device, $"{size} rows, {device.Name}");
    }

    [Fact]
    public void Two_values_for_one_key_are_a_defect_that_gives_no_output()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(int K, double V);
            [Fact(Combine.Only)] public readonly partial record struct One(int K, double V);
            [Stage(Reads = [typeof(N)])] public static class S { [Rule] static Facts<One> R(Table<N> ns) => from n in ns select new One(n.K, n.V); }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(One)])] public static partial class P;
            public static class Host
            {
                public static string Run(double first, double second)
                {
                    var input = new P.Input();
                    input.N.AddRange(new(1, first), new(1, second), new(2, 5));
                    var result = P.Run(input, Device.Scalar);
                    return $"{result.Status} {result.Output?.One.Count} {result.Problem}";
                }
            }
            """).GetType("Host")!.GetMethod("Run")!;

        Assert.Equal("Done 2 ", program.Invoke(null, [3.0, 3.0]));
        Assert.Equal("Done 2 ", program.Invoke(null, [double.NaN, double.NaN]));
        Assert.StartsWith("Defect  There must be one value", (string)program.Invoke(null, [3.0, 4.0])!);
        Assert.StartsWith("Defect ", (string)program.Invoke(null, [0.0, -0.0])!);
    }

    [Fact]
    public void Arithmetic_has_a_result_for_every_input()
    {
        int[] ints = [int.MinValue, -2, -1, 0, 1, 2, int.MaxValue];
        foreach (var a in ints)
            foreach (var b in ints)
            {
                Assert.Equal(b == 0 ? 42 : unchecked((int)((long)a / b)), Arithmetic.Divide(a, b, 42));
                Assert.Equal(b == 0 ? 42 : (int)((long)a % b), Arithmetic.Remainder(a, b, 42));
                Assert.Equal(int.CreateSaturating((long)a + b), Arithmetic.AddSaturating(a, b));
                Assert.Equal(int.CreateSaturating((long)a - b), Arithmetic.SubtractSaturating(a, b));
                Assert.Equal(uint.CreateSaturating((long)(uint)a + (uint)b), Arithmetic.AddSaturating((uint)a, (uint)b));
                Assert.Equal(uint.CreateSaturating((long)(uint)a - (uint)b), Arithmetic.SubtractSaturating((uint)a, (uint)b));
            }

        Assert.Equal(long.MinValue, Arithmetic.AddSaturating(long.MinValue, -1));
        Assert.Equal(long.MinValue, Arithmetic.Divide(long.MinValue, -1, 0));
        Assert.Equal(ulong.MaxValue, Arithmetic.AddSaturating(ulong.MaxValue, 1UL));
    }

    static string Root()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Canopy.slnx"))) root = Path.GetDirectoryName(root)!;
        return root;
    }

    /// <summary>What an editor offers whoever writes rules or runs them, and says nothing about, or more than can be read at a glance.</summary>
    static IEnumerable<string> Undescribed(SyntaxNode file)
    {
        static bool IsPublic(MemberDeclarationSyntax member) =>
            member.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)) || member is EnumMemberDeclarationSyntax || member.Parent is InterfaceDeclarationSyntax;
        static int LengthOf(XmlElementSyntax? summary) => summary is null ? 0 : string.Concat(summary.DescendantTokens().Where(t => t.IsKind(SyntaxKind.XmlTextLiteralToken))).Length;
        static bool IsHidden(MemberDeclarationSyntax member) => member.AttributeLists.ToString().Contains("EditorBrowsableState.Never");
        return from member in file.DescendantNodes().OfType<MemberDeclarationSyntax>()
               where member is not (BaseNamespaceDeclarationSyntax or ExtensionBlockDeclarationSyntax or ConstructorDeclarationSyntax or GlobalStatementSyntax)
               where !member.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword))
               where member.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().Where(m => m is not (BaseNamespaceDeclarationSyntax or ExtensionBlockDeclarationSyntax)).All(m => IsPublic(m) && !IsHidden(m))
               let said = member.GetLeadingTrivia().Select(t => t.GetStructure()).OfType<DocumentationCommentTriviaSyntax>().LastOrDefault()
               let summary = said?.Content.OfType<XmlElementSyntax>().FirstOrDefault(e => e.StartTag.Name.ToString() == "summary")
               where said is null || (summary is null && !said.ToString().Contains("<inheritdoc")) || LengthOf(summary) > 160
               select $"{Path.GetFileName(file.SyntaxTree.FilePath)}:{member.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {member.ToString().Split('\n')[0].Trim()}";
    }

    [Fact]
    public void Everything_that_an_editor_offers_says_what_it_is()
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp14, DocumentationMode.Diagnose);
        var files = Directory.EnumerateFiles(Path.Combine(Root(), "src", "Canopy"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));
        Assert.Empty(files.SelectMany(f => Undescribed(CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f).GetRoot())));
    }

    /// <summary>A column, a fact, an input and an output say what the author of a table said of it.</summary>
    [Fact]
    public void Generated_code_says_what_its_author_said()
    {
        var (compilation, errors) = Build.Compile("""
            /// <summary>A method of the program.</summary>
            /// <param name="Name">What it is called.</param>
            [Table] public readonly partial record struct Method(Range<byte> Name, bool IsRoot);
            /// <summary>One method that calls another.</summary>
            /// <param name="Target">The method that is called.</param>
            [Table] public readonly partial record struct Call(Ref<Method> Caller, Ref<Method> Target);
            /// <summary>Methods that can be reached.</summary>
            [Fact(Combine.Any)] public readonly partial record struct Live(Ref<Method> Method);
            /// <summary>How many calls away a method is.</summary>
            [Fact(Combine.Min)] public readonly partial record struct Away(Ref<Method> Method, int Calls);
            [Fact(Combine.Max)] public readonly partial record struct Longest(Ref<Method> Method, int Size);
            [Fact(Combine.Union, Limit = 4)] public readonly partial record struct Callers(Ref<Method> Method, Ref<Method> Caller);
            [Fact(Combine.Sum)] public readonly partial record struct Total(Ref<Method> Method, int Calls);
            [Fact(Combine.All)] public readonly partial record struct IsQuiet(Ref<Method> Method, bool Is);
            [Fact(Combine.Only)] public readonly partial record struct Size(Ref<Method> Method, int Bytes);

            [Repeat(BoundedBy = "call depth")]
            static class Reaching
            {
                [Rule] static Facts<Live> Roots(Table<Method> methods) => from m in methods.Rows where m.IsRoot select new Live(m);
                [Rule] static Facts<Live> Called(Table<Call> calls) => from c in calls where c.Caller.Live select new Live(c.Target);
                [Rule] static Facts<Away> Near(Table<Method> methods) => from m in methods.Rows where m.IsRoot select new Away(m, 0);
                [Rule] static Facts<Away> Far(Table<Call> calls) => from c in calls from away in c.Caller.Away select new Away(c.Target, Arithmetic.AddSaturating(away, 1));
            }

            [Stage(Reads = [typeof(Method), typeof(Call), typeof(byte)], Rules = [typeof(Reaching)])]
            static class All
            {
                [Rule] static Facts<Longest> Sizes(Table<Method> methods) => from m in methods.Rows select new Longest(m, m.Name.Count);
                [Rule] static Facts<Callers> By(Table<Call> calls) => from c in calls select new Callers(c.Target, c.Caller);
                [Rule] static Facts<Total> Count(Table<Call> calls) => from c in calls select new Total(c.Target, 1);
                [Rule] static Facts<IsQuiet> Quiet(Table<Call> calls) => from c in calls select new IsQuiet(c.Caller, false);
                [Rule] static Facts<Size> Sized(Table<Method> methods) => from m in methods.Rows select new Size(m, m.Name.Count);
                [Rule] static Bytes Names(Table<Method> methods) => (from m in methods.Rows orderby m select m).WriteBytes(m => Write.Bytes(m.Name));
            }

            /// <summary>What can be reached.</summary>
            [Pipeline(Inputs = [typeof(Method), typeof(Call), typeof(byte)], Stages = [typeof(All)], Outputs = [typeof(Live), typeof(Away), typeof(Longest), typeof(Callers), typeof(Total), typeof(IsQuiet), typeof(Size)])]
            public static partial class Reached;
            """);
        Assert.Empty(errors);

        // Read again as a project does that gives out what is said, so that a name which leads nowhere is reported.
        var options = new CSharpParseOptions(LanguageVersion.CSharp14, DocumentationMode.Diagnose);
        var trees = compilation.SyntaxTrees.Select(t => CSharpSyntaxTree.ParseText(t.GetText(), options, t.FilePath)).ToArray();
        var made = trees.Where(t => t.ToString().Contains("<auto-generated/>")).ToArray();
        Assert.NotEmpty(made);
        Assert.Empty(made.SelectMany(t => Undescribed(t.GetRoot())));
        var said = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(trees).GetDiagnostics().Where(d => d.Location.SourceTree is { } tree && made.Contains(tree)).Select(d => d.ToString());
        Assert.Empty(said);
        var all = string.Concat(made.Select(t => t.ToString()));
        Assert.Contains("<inheritdoc cref=\"global::Call\" path=\"/param[@name='Target']/node()\"/>", all);
        Assert.Contains("The smallest that a rule gave the row, or null. <inheritdoc cref=\"global::Away\" path=\"/summary/node()\"/>", all);
        Assert.Contains("What the pipeline found of this fact. <inheritdoc cref=\"global::Live\"", all);
    }

    /// <summary>The laws of IL2Native's specification, section 17.1, that apply to Canopy.</summary>
    [Fact]
    public void Canopy_depends_on_nothing_and_keeps_no_state()
    {
        foreach (var assembly in (Assembly[])[typeof(Table<>).Assembly, typeof(CanopyGenerator).Assembly])
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name!.Contains("IL2Native", StringComparison.OrdinalIgnoreCase));
            var mutable = assembly.GetTypes().Where(t => !t.Name.Contains('<'))
                .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                .Where(f => !f.IsInitOnly && !f.IsLiteral)

                // .NET's own generator keeps in such a field how a JavaScript function is called. It is the same for every call.
                .Where(f => !(f.FieldType.FullName == "System.Runtime.InteropServices.JavaScript.JSFunctionBinding" && f.Name.StartsWith("__signature_", StringComparison.Ordinal)))
                .Select(f => $"{f.DeclaringType}.{f.Name}");
            Assert.Empty(mutable);
        }

        var root = Root();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
            Assert.DoesNotContain("GetEnvironmentVariable", File.ReadAllText(file));
    }

    /// <summary>Section 3.1: a library is used without its source. Only the parallel back ends need its plan, and the test there is runs scalar.</summary>
    [Fact]
    public void A_library_without_its_source_runs_on_every_device()
    {
        var (library, errors) = Build.Compile("""
            namespace Shared;
            [Table] public readonly partial record struct Node(int Size);
            [Table] public readonly partial record struct Edge(Ref<Node> From, Ref<Node> To);
            [Fact(Combine.Any)] public readonly partial record struct Reached(Ref<Node> Node);
            [Fact(Combine.Min)] public readonly partial record struct Far(Ref<Node> Node, int Steps);
            [Fact(Combine.Any, Nesting = 3)] public readonly partial record struct Box(Ref<Node> Node, Ref<Box>? In);
            [Repeat(BoundedBy = "the longest path")] static class Paths
            {
                [Rule] static Facts<Reached> Begin(Table<Node> nodes) => from n in nodes.Rows where Find.Twice(n.Size) == 0 select new Reached(n);
                [Rule] static Facts<Reached> Go(Table<Edge> edges) => from e in edges where e.From.Reached select new Reached(e.To);
                [Rule] static Facts<Far> First(Table<Node> nodes) => from n in nodes.Rows where n.Size == 0 select new Far(n, 0);
                [Rule] static Facts<Far> Next(Table<Edge> edges) => from e in edges from f in e.From.Far select new Far(e.To, Arithmetic.AddSaturating(f, 1));
            }
            [Repeat(BoundedBy = "depth")] static class Boxes
            {
                [Rule] static Facts<Box> Plain(Table<Node> nodes) => from n in nodes.Rows where n.Size == 1 select new Box(n, null);
                [Rule] static Facts<Box> Around(Table<Box> boxes, Table<Edge> edges) => from b in boxes.Rows join e in edges on b.Node equals e.From where b.Nesting < 3 select new Box(e.To, b);
            }
            [Stage(Reads = [typeof(Node), typeof(Edge)], Rules = [typeof(Paths), typeof(Boxes)])]
            public static class Find
            {
                internal static int Twice(int size) => size * 2;
                public static Write Entry(Ref<Node> node) => Write.Unsigned((ulong)(uint)Twice(node.Size)) + Write.Text("|");
                [Rule] static Bytes Told(Table<Far> far) => (from f in far orderby f.Steps, f.Node select f).WriteBytes(f => Entry(f.Node) + Write.Signed(f.Steps));
            }
            """, "SharedRules");
        Assert.Empty(errors);
        var image = Build.Emit(library);
        var (consumer, problems) = Build.Compile("""
            using Shared;
            [Fact(Combine.Sum)] public readonly partial record struct Count(int Steps, int Nodes);
            [Fact(Combine.Any)] public readonly partial record struct Lost(Ref<Node> Node);
            [Stage(Reads = [typeof(Node), typeof(Far), typeof(Reached)])]
            public static class Tally
            {
                [Rule] static Facts<Count> Counts(Table<Far> far) => from f in far select new Count(f.Steps, 1);
                [Rule] static Facts<Lost> Without(Table<Node> nodes) => from n in nodes.Rows where !n.Reached select new Lost(n);
                [Rule] static Bytes Entries(Table<Node> nodes) => (from n in nodes.Rows orderby n select n).WriteBytes(n => Find.Entry(n));
            }
            [Pipeline(Inputs = [typeof(Node), typeof(Edge)], Stages = [typeof(Find), typeof(Tally)], Outputs = [typeof(Count), typeof(Lost), typeof(Far), typeof(Box)])]
            public static partial class Whole;
            public static class Host
            {
                public static string Run(Device device, bool isUnsolved)
                {
                    var random = new Random(4);
                    var input = new Whole.Input();
                    var nodes = input.Node.Reserve(60);
                    for (var i = 0; i < 60; i++) input.Node[nodes[i]] = new(i % 7);
                    for (var i = 0; i < 90; i++) input.Edge.Add(new(nodes[random.Next(60)], nodes[random.Next(60)]));
                    RunResult<Whole.Output> result;
                    RunOptions? options = new() { Unsolved = isUnsolved };
                    do (result, options) = Whole.Run(input, device, options) is var run ? (run, run.Next) : default;
                    while (result.Status == RunStatus.NeedsMoreRounds);
                    if (result.Output is not { } output) return $"{result.Status} {result.Problem}";
                    return $"{string.Join(" ", output.Count)} {string.Join(" ", output.Lost)} {string.Join(" ", output.Far)} {string.Join(" ", output.Box)} {Convert.ToHexString(output.Told.Span)} {Convert.ToHexString(output.Entries.Span)}";
                }
            }
            """, "Consumer", MetadataReference.CreateFromImage(image));
        Assert.Empty(problems);
        var context = new AssemblyLoadContext("library", isCollectible: true);
        var shared = context.LoadFromStream(new MemoryStream(image));
        context.Resolving += (_, name) => name.Name == "SharedRules" ? shared : null;
        var run = context.LoadFromStream(new MemoryStream(Build.Emit(consumer))).GetType("Host")!.GetMethod("Run")!;
        var expected = (string)run.Invoke(null, [Device.Scalar, false])!;
        Assert.Contains("Lost", expected);
        foreach (var device in Devices.For(90))
            foreach (var isUnsolved in (bool[])[false, true])
                Assert.True(expected == (string)run.Invoke(null, [device, isUnsolved])!, $"{device.Name}, unsolved {isUnsolved}");
    }
}
