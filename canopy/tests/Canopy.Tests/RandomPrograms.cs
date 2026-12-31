using Canopy;

namespace CanopyTests;

/// <summary>
/// Writes random rules, runs them on random tables, and requires that the plan, taken in a random order, agrees with
/// the C#.
/// </summary>
public abstract class RandomPrograms
{
    // Each seed is one program. They are divided over classes because xunit runs classes side by side.
    static void Run(int first) => RunSome(first, 6);

    static void RunSome(int first, int count)
    {
        for (var seed = first; seed < first + count; seed++)
        {
            var assembly = Build.Load(new Writer(new Random(seed)).Program());
            var pipeline = assembly.GetType("P")!;
            Devices.WithOwn(library =>
            {
                var varied = Devices.Varied(library, seed);
                var (chosen, told) = Devices.Chosen(library, seed);
                List<string> failures = [];
                for (var run = 0; run < 6; run++)
                {
                    var (size, isLarge) = SizeOf(seed, run, run * 4);
                    if (isLarge) size = Fitting(pipeline, run, size);
                    (size, var links) = Shaped(seed, run, size);
                    var input = Input(pipeline, new Random(run), size, links: links);
                    var result = pipeline.GetMethod("Run")!.Invoke(null, [input, Device.Scalar, new RunOptions { Capture = true, Why = run % 2 == 0 && !isLarge }])!;
                    var status = result.GetType().GetProperty("Status")!.GetValue(result);
                    Assert.True(RunStatus.Done.Equals(status), $"seed {seed}: {result.GetType().GetProperty("Problem")!.GetValue(result)}");
                    if (!isLarge) Agreement.Check(pipeline, result, run);
                    foreach (var device in (isLarge ? [] : Devices.References).Concat(chosen.Where((_, i) => i < 2 || (i + seed) % library!.Devices.Count == 0))) // The cards take turns.
                        On(failures, $"seed {seed}, run {run}, {size} rows, {told(device)}", where =>
                        {
                            Agreement.Same(pipeline, result, Agreement.Run(pipeline, input, device), where);
                            Agreement.SameSolved(pipeline, input, result, device, where);
                        });

                    // The same rows added in another order, which no output may show, on devices set as the seed chooses.
                    var shuffled = Input(pipeline, new Random(run), size, new Random(seed + run), links);
                    foreach (var device in chosen.Append(varied).Where((_, i) => (i + run + seed) % 3 == 0))
                        On(failures, $"seed {seed}, run {run}, {size} rows, shuffled, {told(device)}", where => Agreement.SameSolved(pipeline, shuffled, result, device, where));
                }

                Assert.True(failures.Count == 0, string.Join("\n", failures));
            });
        }
    }

    /// <summary>
    /// One program in four has for one run few rows and many links between them, where what a repeat finds goes round and round, and a
    /// back end may pass over all links rather than follow those of what is new. Another has a tree some levels deep, with more links
    /// than rows.
    /// </summary>
    static (int Rows, int? Links) Shaped(int seed, int run, int rows) =>
        run == 4 && seed % 4 == 1 ? (rows, 300) : run == 3 && seed % 4 == 3 ? (78, -98) : (rows, null);

    /// <summary>One program in ten has many rows for its last run, more than most bounds of a back end.</summary>
    static (int Rows, bool IsLarge) SizeOf(int seed, int run, int usual) =>
        run == 5 && seed % 10 == 3 ? (new Random(seed).Next(5000, 20001), true) : (usual, false);

    /// <summary>
    /// As many rows as that, or fewer: what a random program makes of thousands of rows can be far more than any machine holds, and then
    /// the plain C#, or one core that keeps every table, says that it has no room for it, or the plain C# takes long over it. The rows are
    /// doubled while that is not so, because what goes wrong with too many takes the longest.
    /// </summary>
    static int Fitting(Type pipeline, int run, int size)
    {
        bool Fits(int rows, Device device, long memory) => Agreement.TryRun(pipeline, Input(pipeline, new Random(run), rows), device, memory).Status == RunStatus.Done;
        var fits = 90;
        for (var rows = size / 16; ; rows = Math.Min(size, 2 * rows))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            if (!(Fits(rows, Device.Scalar, 64 << 20) && Fits(rows, Device.SingleCore, 128L << 20))) return fits;
            fits = rows;
            if (rows == size || clock.Elapsed.TotalSeconds > 4) return fits;
        }
    }

    /// <summary>Runs what compares one device, and keeps where that was if anything goes wrong, so that the others still run.</summary>
    static void On(List<string> failures, string where, Action<string> run)
    {
        try
        {
            run(where);
        }
        catch (Exception failure)
        {
            var root = failure;
            while (root is System.Reflection.TargetInvocationException or AggregateException && root.InnerException is { } inner) root = inner;
            var at = string.Join(" < ", (root.StackTrace ?? "").Split('\n').Where(l => l.Contains("Canopy.")).Take(3).Select(l => l.Trim()[3..].Split('(')[0]));
            failures.Add($"{where}: {root.GetType().Name} {root.Message.ReplaceLineEndings(" ")} at {at}");
        }
    }

    /// <summary>Runs smaller programs, without trees, on every parallel device, and on larger tables.</summary>
    static void RunFlat(int first) => RunSomeFlat(first, 6);

    /// <summary>The same, with rules of the further kinds besides.</summary>
    static void RunFurther(int first) => RunSomeFlat(first, 6, further: true);

    static void RunSomeFlat(int first, int count, bool further = false)
    {
        for (var seed = first; seed < first + count; seed++)
        {
            var assembly = Build.Load(new Writer(new Random(seed), flat: true, further).Program());
            var pipeline = assembly.GetType("P")!;
            Devices.WithOwn(library =>
            {
                var varied = Devices.Varied(library, seed);
                var (chosen, told) = Devices.Chosen(library, seed);
                List<string> failures = [];
                for (var run = 0; run < 6; run++)
                {
                    var (size, isLarge) = SizeOf(seed, run, run == 5 ? 90 : run * 4);
                    if (isLarge) size = Fitting(pipeline, run, size);
                    (size, var links) = Shaped(seed, run, size);
                    var input = Input(pipeline, new Random(run), size, links: links);
                    var expected = Agreement.Run(pipeline, input, Device.Scalar);
                    if (run is > 0 and < 5 && !isLarge) Agreement.Check(pipeline, expected, run);
                    foreach (var device in run == 5 || isLarge ? chosen : Devices.References.Concat(chosen))
                        On(failures, $"seed {seed}, run {run}, {size} rows, {told(device)}", where =>
                        {
                            Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), where);
                            Agreement.SameSolved(pipeline, input, expected, device, where);
                        });

                    var shuffled = Input(pipeline, new Random(run), size, new Random(seed + run), links);
                    foreach (var device in chosen.Append(varied).Where((_, i) => (i + run + seed) % 3 == 0))
                        On(failures, $"seed {seed}, run {run}, {size} rows, shuffled, {told(device)}", where => Agreement.SameSolved(pipeline, shuffled, expected, device, where));
                }

                Assert.True(failures.Count == 0, string.Join("\n", failures));
            });
        }
    }

    /// <summary>
    /// Runs programs with an allowance that is only just what they hold at most, so that columns find no stretch and are pushed together,
    /// and once more with a push after every preparation, which finds whatever keeps the address of a column that moved.
    /// </summary>
    static void RunTight(int first, int count)
    {
        for (var seed = first; seed < first + count; seed++)
        {
            var pipeline = Build.Load(new Writer(new Random(seed), flat: true).Program()).GetType("P")!;
            Devices.WithOwn(library =>
            {
                foreach (var rows in (int[])[90, 3000])
                {
                    var size = rows > 90 ? Fitting(pipeline, 1, rows) : rows;
                    var input = Input(pipeline, new Random(rows), size);
                    var expected = Agreement.Run(pipeline, input, Device.SingleCore);
                    foreach (var card in Devices.On(library).OfType<Canopy.Cuda.CudaDevice>())
                        foreach (var always in (bool[])[false, true])
                        {
                            card.Bounds = Canopy.Cuda.CudaBounds.Usual with { PushesAlways = always };

                            // The first guess of a run is small. What it lacked is given to the next one, which gets more, up to what the host allows.
                            (object Result, RunStatus Status, string? Problem) Allowing(long memory) => Agreement.TryRun(pipeline, input, card, memory, mayLack: true);

                            var where = $"seed {seed}, {size} rows, {card.Name}, pushes always: {always}";
                            var (ample, status, problem) = Allowing(1L << 30);
                            Assert.True(status == RunStatus.Done, $"{where}: {status} {problem}");
                            var needed = (long)ample.GetType().GetProperty("MemoryNeeded")!.GetValue(ample)!;
                            Agreement.Same(pipeline, expected, ample, where);

                            // A column whose gap is less than a 64th of it stays, and every column begins at a multiple of 16 bytes.
                            var (tight, second, why) = Allowing(needed + needed / 32 + 4096);
                            Assert.True(second == RunStatus.Done, $"{where}, {needed} bytes: {second} {why}");
                            Agreement.Same(pipeline, expected, tight, $"{where}, {needed} bytes");
                        }
                }
            });
        }
    }

    public class Tight { [Fact, Trait("Takes", "Long")] public void Agree() => RunTight(3000, 6); }

    public class FlatA { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1000); }
    public class FlatB { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1100); }
    public class FlatC { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1200); }
    public class FlatD { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1300); }
    public class FlatE { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1400); }
    public class FlatF { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1500); }
    public class FlatG { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1600); }
    public class FlatH { [Fact, Trait("Takes", "Long")] public void Agree() => RunFlat(1700); }

    public class FurtherA { [Fact, Trait("Takes", "Long")] public void Agree() => RunFurther(2000); }
    public class FurtherB { [Fact, Trait("Takes", "Long")] public void Agree() => RunFurther(2100); }
    public class FurtherC { [Fact, Trait("Takes", "Long")] public void Agree() => RunFurther(2200); }
    public class FurtherD { [Fact, Trait("Takes", "Long")] public void Agree() => RunFurther(2300); }

    /// <summary>A rule of a repeat looks in several tables that grow. Once kernels on CUDA read the places of such a table as numbers of 32 bits, and never found an empty one.</summary>
    public class LookingInTables { [Fact, Trait("Takes", "Long")] public void Agree() => RunSomeFlat(220000, 1); }

    public class A { [Fact, Trait("Takes", "Long")] public void Agree() => Run(0); }
    public class B { [Fact, Trait("Takes", "Long")] public void Agree() => Run(100); }
    public class C { [Fact, Trait("Takes", "Long")] public void Agree() => Run(200); }
    public class D { [Fact, Trait("Takes", "Long")] public void Agree() => Run(300); }
    public class E { [Fact, Trait("Takes", "Long")] public void Agree() => Run(400); }
    public class F { [Fact, Trait("Takes", "Long")] public void Agree() => Run(500); }
    public class G { [Fact, Trait("Takes", "Long")] public void Agree() => Run(600); }
    public class H { [Fact, Trait("Takes", "Long")] public void Agree() => Run(700); }

    /// <summary>A program as an assembly, for tests that load it elsewhere.</summary>
    public static byte[] Image(int seed, bool flat) => Build.Image(new Writer(new Random(seed), flat).Program());

    /// <summary>A program, for tests that run it in their own way.</summary>
    public static (Type Pipeline, Func<int, object> Input) Load(int seed, bool flat, bool isMerged = true)
    {
        var pipeline = Build.Load(new Writer(new Random(seed), flat).Program(), isMerged).GetType("P")!;
        return (pipeline, run => Input(pipeline, new Random(run), run * 4));
    }

    /// <summary>Fills the tables of <see cref="Writer.Tables"/>. The next node always comes later, so chains end.</summary>
    /// <param name="order">Where given, links are added in an order that it chooses.</param>
    static object Input(Type pipeline, Random random, int size, Random? order = null, int? links = null)
    {
        var input = Activator.CreateInstance(pipeline.GetNestedType("Input")!)!;
        pipeline.Assembly.GetType("Fill")!.GetMethod("Tables")!.Invoke(null, [input, random, size, links ?? size * 3 / 2, order]);
        return input;
    }

    /// <param name="flat">Leaves out trees, and has only one repeat.</param>
    sealed class Writer(Random random, bool flat = false, bool further = false)
    {
        const string Tables = """
            public enum Color : byte { Red, Green = 3, Blue }
            public enum Mood { Calm, Busy, Lost }
            public readonly record struct Pair(short Low, ulong High);
            [Table] public readonly partial record struct N(Ref<N>? Next, int X, long Y, Color Color, Pair Pair, Range<M> Items, double D, float F);
            [Table] public readonly partial record struct M(sbyte K, uint U, Ref<N>? Home);
            [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To, int W);

            public static class Fill
            {
                public static void Tables(P.Input input, Random random, int size, int many, Random? order)
                {
                    long[] edge = [0, 1, -1, int.MaxValue, int.MinValue, long.MaxValue, long.MinValue, 255, 256];
                    long Any() => random.Next(3) == 0 ? edge[random.Next(edge.Length)] : random.Next(-6, 7);
                    var nodes = input.N.Reserve(size);
                    float[] floats = [0, -0f, 1, -1.5f, 0.1f, 1f / 3, 16777216f, 3e9f, -3e9f, float.MaxValue, float.Epsilon, float.PositiveInfinity, float.NegativeInfinity, float.NaN];
                    for (var i = 0; i < size; i++)
                    {
                        var items = input.M.Reserve(random.Next(4));
                        for (var j = 0; j < items.Count; j++)
                            input.M[items[j]] = new((sbyte)Any(), (uint)Any(), nodes.At(random.Next(-1, size)));
                        var (next, x, y, color, pair) = (nodes.At(i + random.Next(1, 5)), (int)Any(), Any(), random.GetItems([Color.Red, Color.Green, Color.Blue], 1)[0], new Pair((short)Any(), (ulong)Any()));
                        var d = Any() * 0.25;
                        input.N[nodes[i]] = new(next, x, y, color, pair, items, d, floats[((uint)(x * 31 + (int)y) + (uint)i) % floats.Length]);
                    }

                    var links = new L[Math.Abs(many)];
                    for (var i = 0; i < links.Length; i++)
                    {
                        // Many rows are linked within small groups, so that what follows from them is not too much. Fewer than none
                        // stands for a tree: each row but the first is linked from one of the first quarter before it, and further
                        // links go the same way.
                        var from = random.Next(size);
                        var to = size <= 1000 ? random.Next(size) : Math.Min(size - 1, from / 32 * 32 + random.Next(32));
                        if (many < 0)
                        {
                            to = i + 1 < size ? i + 1 : 1 + random.Next(size - 1);
                            from = random.Next(Math.Max(1, to / 4));
                        }

                        links[i] = new(nodes[from], nodes[to], (int)Any());
                    }

                    order?.Shuffle(links);
                    foreach (var link in links) input.L.Add(link);
                }
            }

            """;

        readonly List<string> facts = [];
        readonly List<string> rules = [];
        readonly List<string> late = [];
        readonly List<string> repeats = [];
        readonly List<string> functions = [];
        readonly List<string> finished = [];
        readonly List<string> sets = [];
        readonly List<string> kept = [];
        int names;

        string New(string prefix) => $"{prefix}{names++}";

        string Pick(params string[] choices) => choices[random.Next(choices.Length)];

        bool Chance(int outOf) => random.Next(outOf) == 0;

        public string Program()
        {
            for (var i = 0; i < 4; i++) functions.Add(Function());
            for (var i = 0; i < 14; i++) Rule(rules);
            for (var i = 0; i < (flat ? 1 : 3); i++) Repeat();
            for (var i = 0; i < 2; i++) Spread();
            for (var i = 0; i < 8; i++) Rule(late);
            for (var i = 0; i < 2; i++) late.Add(Writing());
            if (further) Further();
            if (Chance(3)) Flags();
            if (Chance(3)) Joined();
            if (Chance(2)) Begun();
            var names = string.Join(", ", facts.Select(f => $"typeof({f[(f.IndexOf("struct ") + 7)..f.IndexOf('(', f.IndexOf("struct "))]})"));

            // A fact that is no output may be solved away. Some programs have most of them as outputs, some few, and
            // some none, so that all they give is bytes.
            var share = random.Next(1, 8);
            var outputs = string.Join(", ", names.Split(", ").Where((_, i) => share < 7 && (i == 0 || random.Next(share) == 0)).Union(kept));
            return Tables + string.Join("\n", facts) + $$"""

                static class Fn { {{string.Join("\n", functions)}} }
                [Stage(Reads = [typeof(N), typeof(M), typeof(L)])]
                public static class One { {{string.Join("\n", rules)}} {{string.Join("\n", repeats)}} {{string.Join("\n", late)}} }
                [Pipeline(Inputs = [typeof(N), typeof(M), typeof(L)], Stages = [typeof(One)], Outputs = [{{outputs}}])]
                public static partial class P;
                """;
        }

        string Fact(string combine, string columns, string extra = "")
        {
            var name = New("F");
            facts.Add($"[Fact(Combine.{combine}{extra})] public readonly partial record struct {name}({columns});");
            return name;
        }

        // Expressions over a node n (a Ref<N>), by type.

        string Int(int depth) => depth == 0
            ? Pick("n.X", "n.Items.Count", $"({random.Next(-9, 10)} + (n.X & 1))", "(int)n.Pair.Low", "(int)n.Color", "(n.X | int.MaxValue)", "(int)n.Y")
            : random.Next(14) switch
            {
                0 => $"({Int(depth - 1)} + {Int(depth - 1)})",
                1 => $"({Int(depth - 1)} * {Int(depth - 1)})",
                2 => $"({Int(depth - 1)} - {Int(depth - 1)})",
                3 => $"Arithmetic.Divide({Int(depth - 1)}, {Int(depth - 1)}, {Int(0)})",
                4 => $"Arithmetic.Remainder({Int(depth - 1)}, {Int(depth - 1)}, 7)",
                5 => $"({Bool(depth - 1)} ? {Int(depth - 1)} : {Int(depth - 1)})",
                6 => $"Math.{Pick("Min", "Max")}({Int(depth - 1)}, {Int(depth - 1)})",
                7 => $"({Int(depth - 1)} {Pick("<<", ">>", ">>>")} {Int(depth - 1)})",
                8 => functions.Count == 0 ? Int(0) : $"Fn.f{random.Next(functions.Count)}({Int(depth - 1)}, n.Color)",
                9 when New("v") is var v => $"(n.Next is {{ }} {v} ? {v}.X : {Int(depth - 1)})",
                10 => $"(n.Color switch {{ Color.Red or Color.Blue => {Int(depth - 1)}, _ => {Int(0)} }})",
                11 => $"Arithmetic.{Pick("AddSaturating", "SubtractSaturating")}({Int(depth - 1)}, {Int(depth - 1)})",
                12 => $"BitOperations.{Pick("PopCount", "LeadingZeroCount", "TrailingZeroCount")}((uint){Paren(Int(depth - 1))})",
                _ => $"(int)(sbyte){Paren(Long(depth - 1))}",
            };

        static string Paren(string inner) => $"({inner})";

        string Long(int depth) => depth == 0
            ? Pick("n.Y", "(n.Y | 3L)", "(long)n.Pair.High", "(n.Y | long.MinValue)")
            : random.Next(6) switch
            {
                0 => $"({Long(depth - 1)} + {Int(depth - 1)})",
                1 => $"({Long(depth - 1)} ^ {Long(depth - 1)})",
                2 => $"({Long(depth - 1)} / {Pick("3", "7L", "-5")})",
                3 => $"Arithmetic.Divide({Long(depth - 1)}, {Long(depth - 1)}, 1)",
                4 => $"(long)Arithmetic.Remainder((ulong){Paren(Long(depth - 1))}, n.Pair.High, 5)",
                _ => $"({Long(depth - 1)} >> {Int(0)})",
            };

        string Bool(int depth) => depth == 0
            ? Pick("n.Color == Color.Green", "n.Next is null", "n.Pair.High > 9", "n.X is > 0 and not 3", "n.D < 0.5", "n.Items.Count == 2")
            : random.Next(8) switch
            {
                0 => $"({Bool(depth - 1)} && {Bool(depth - 1)})",
                1 => $"({Bool(depth - 1)} || {Bool(depth - 1)})",
                2 => $"!{Paren(Bool(depth - 1))}",
                3 => $"({Int(depth - 1)} {Pick("<", ">=", "==", "!=")} {Int(depth - 1)})",
                4 => $"({Long(depth - 1)} <= {Long(depth - 1)})",
                5 => $"((ulong){Paren(Long(depth - 1))} < n.Pair.High)",
                6 => $"(n.D * 2 {Pick("+", "-", "/")} {Paren(Int(depth - 1))} > 1)",
                _ => finished.Count > 0 ? Pick([.. finished]) : Bool(0),
            };

        string Function()
        {
            var limit = random.Next(1, 6);
            var inner = random.Next(4) switch
            {
                0 => $"if ((x & {random.Next(1, 9)}) == 0) continue;",
                1 => $"if (x > {random.Next(100)}) break;",
                2 => "if (color == Color.Blue && i == 2) return x ^ 85;",
                _ => "",
            };
            return $$"""
                public static int f{{functions.Count}}(int x, Color color)
                {
                    byte small = (byte)x;
                    for (var i = {{limit}}; i > 0; i--)
                    {
                        {{inner}}
                        x = x * {{random.Next(2, 40)}} + i;
                        small += {{random.Next(1, 200)}};
                        switch (color) { case Color.Red: x -= small; break; case Color.Green when small > 40: small >>= 1; break; default: x++; break; }
                    }

                    return x % {{random.Next(2, 1000)}} + small;
                }
                """;
        }

        void Rule(List<string> list)
        {
            var isLate = ReferenceEquals(list, late);
            var where = Chance(2) ? $" where {Bool(2)}" : "";
            var source = Pick("from n in ns.Rows", "from l in ls let n = l.From", "from l in ls join n in ns.Rows on l.To equals n",
                "from n0 in ns.Rows from n in n0.Next", "from m in ms from n in m.Home", "from n0 in ns.Rows from m in n0.Items from n in m.Home");
            var body = $"{source}{where} let q = {Int(2)}";
            string fact, rule, property;
            switch (random.Next(flat ? 12 : 15))
            {
                case 0: fact = Fact("Any", "Ref<N> N"); rule = $"{body} where q > 0 select new {fact}(n)"; property = $"n.{fact}"; break;
                case 1: fact = Fact("All", "Ref<N> N, bool V"); rule = $"{body} select new {fact}(n, {Bool(2)})"; property = $"n.{fact}"; break;
                case 2: fact = Fact(Pick("Min", "Max"), "Ref<N> N, int V"); rule = $"{body} select new {fact}(n, q)"; property = $"(n.{fact} ?? 4) > 3"; break;
                case 3: fact = Fact("Sum", "Ref<N> N, short V"); rule = $"{body} select new {fact}(n, (short)q)"; property = $"n.{fact} > 3"; break;
                case 4: fact = Fact("Sum", "Color C, bool B, ulong V"); rule = $"{body} select new {fact}(n.Color, q > 3, (ulong){Long(2)})"; property = Bool(0); break;
                case 5:
                    fact = Fact("Union", "Ref<N> N, int V", $", Limit = {random.Next(1, 4)}");
                    rule = $"{body} select new {fact}(n, q)"; property = $"(n.{fact}.Contains(1) || n.{fact}.IsUnknown)"; break;
                case 6:
                    fact = Fact("Only", "Pair K, long V");
                    rule = $"from n in ns.Rows{where} group n by n.Pair into g where g.{Pick("Count() < 5", "Any(n => n.X > 0)", "All(n => n.X > 0)")} "
                        + $"select new {fact}(g.Key, g.{Pick("Sum", "Min", "Max")}(n => {Long(1)}))";
                    property = Bool(0); break;
                case 7:
                    fact = Fact("Only", "Ref<N> N, int V");
                    rule = $"from p in (from n in ns.Rows{where} orderby {Int(1)}{Pick("", " descending")}, {Bool(1)}, n select n).Number() let n = p.Row select new {fact}(n, p.Position)";
                    property = $"n.{fact} {Pick("is <", "<", ">=")} 4"; break;
                case 8:
                    fact = Fact("Only", "Ref<N> N, long V");
                    rule = $"from p in (from n in ns.Rows{where} orderby {Long(1)}, n.Color descending, n descending select n).RunningTotal(n => {Int(1)}) let n = p.Row select new {fact}(n, p.Before)";
                    property = $"n.{fact} is null"; break;
                case 12:
                    fact = Fact("Only", "Ref<N> N, Mood V");
                    var mood = $"(Ref<N> n, Mood s) => {Bool(1)} ? Mood.{Pick("Calm", "Busy")} : n.X > 3 ? s : Mood.Lost";
                    rule = Pick(
                        $"from s in ns.SolveDown(n => {Bool(1)} ? n.Next : null, Mood.Busy, {mood}) select new {fact}(s.Row, s.{Pick("Before", "After")})",
                        $"from s in ns.SolveUp(n => n.Next, Mood.Calm, (a, b) => a == b ? Mood.Busy : a == Mood.Busy ? b : a, {mood}) select new {fact}(s.Row, s.{Pick("Before", "After")})",
                        $"from s in ns.SolveSequence(Mood.Calm, {mood}) select new {fact}(s.Row, s.After)");
                    property = $"n.{fact} == Mood.Busy"; break;
                case 9:
                    fact = Fact("Union", "Ref<N> N, Ref<N> V", $", Limit = {random.Next(1, 4)}");
                    rule = $"from l in ls let n = l.From{where} select new {fact}(n, l.To)"; property = $"n.{fact}.Contains(n)"; sets.Add(fact); break;
                case 10 when flat && sets.Count > 0: // Its second range of M would leave SolveSequence without one to follow.
                    fact = Fact("Any", "Ref<N> N, Ref<N>? V, Range<M> R, Pair P, bool B");
                    rule = $"from n in ns.Rows from o in n.{Pick([.. sets])}{where} select new {fact}(o, n.Next, n.Items, n.Pair, {Bool(1)})"; property = Bool(0); break;
                case 10 or 11:
                    fact = Fact("Only", "Color C, Ref<N>? K, uint S, bool A, bool B, sbyte V");
                    rule = $"from n in ns.Rows join l in ls on new {{ X = n, Y = (Ref<N>?)n.Next }} equals new {{ X = l.From, Y = l.From.Next }}{where} "
                        + $"group l by new {{ n.Color, n.Next }} into g select new {fact}(g.Key.Color, g.Key.Next, (uint)g.Sum(l => l.W), g.Any(l => l.W > 1), g.All(l => l.W < 5), (sbyte)g.Max(l => l.To.X))";
                    property = Bool(0); break;
                case 13:
                    fact = Fact("Any", "Ref<M> M, bool V");
                    rule = $"from s in ms.SolveSequence(false, (M m, bool s) => m.K switch {{ > 2 => true, < 0 => false, _ => !s }}) select new {fact}(s.Row, s.After)";
                    property = Bool(0); break;
                default:
                    fact = Fact("Any", "Ref<N> N");
                    rule = $"from n in ns.Follow(n => {Bool(1)}, n => {Bool(1)} ? n.Next : null) select new {fact}(n)"; property = $"n.{fact}"; break;
            }

            list.Add($"[Rule] static Facts<{fact}> R{fact}(Table<N> ns, Table<M> ms, Table<L> ls) => {rule};");
            if (!isLate) finished.Add($"({property})");
        }

        /// <summary>
        /// Flags that go from parts to what holds them, several of them side by side, and a repeat that reads them: on the rows of a tree
        /// some levels deep, with more links than rows.
        /// </summary>
        void Flags()
        {
            var flags = new List<string>();
            for (var i = 2 + random.Next(2); i > 0; i--)
            {
                var flag = Fact("Any", "Ref<N> N");
                flags.Add(flag);
                repeats.Add($"[Repeat(BoundedBy = \"the tree\")] static class {New("Up")} {{ [Rule] static Facts<{flag}> Leaves(Table<N> ns) => from n in ns.Rows where n.X == {flags.Count} select new {flag}(n); [Rule] static Facts<{flag}> Up(Table<L> ls) => from l in ls where l.To.{flag} select new {flag}(l.From); }}");
                kept.Add($"typeof({flag})");
            }

            var of = Fact("Only", "Ref<N> N, int V");
            repeats.Add($"[Repeat(BoundedBy = \"the tree\")] static class {New("Of")} {{ [Rule] static Facts<{of}> First(Table<N> ns) => from n in ns.Rows where n.{flags[0]} && !n.{flags[1]} select new {of}(n, 1); [Rule] static Facts<{of}> Up(Table<L> ls) => from l in ls from v in l.To.{of} where l.From.{flags[^1]} select new {of}(l.From, v); }}");
            kept.Add($"typeof({of})");
        }

        /// <summary>
        /// A repeat of facts that only get added, whose rules join facts that grow with facts that grow. Their rows are found in lists that
        /// get longer while the repeat runs. No program that this writes goes along such a list in an Advance, nor did one with further shapes
        /// of the kind, so a fault there is only found by what <see cref="ColumnNameTests"/> reads in the compiler's own rules.
        /// </summary>
        void Joined()
        {
            var pairs = Fact("Any", "Ref<N> A, Ref<N> B");
            var at = Fact("Any", "Ref<N> N");
            string[] written =
            [
                $"Facts<{pairs}> A(Table<L> ls) => from l in ls select new {pairs}(l.From, l.To)",
                $"Facts<{at}> B(Table<N> ns) => from n in ns.Rows where {Bool(1)} select new {at}(n)",
                $"Facts<{at}> C(Table<{pairs}> ps) => from p in ps where p.A.{at} select new {at}(p.B)",
                $"Facts<{pairs}> D(Table<{pairs}> ps, Table<{pairs}> qs) => from p in ps join q in qs on p.B equals q.A where p.A.{at} select new {pairs}(p.A, q.B)",
                $"Facts<{pairs}> E(Table<{pairs}> ps) => from p in ps where p.B.{at} select new {pairs}(p.B, p.A)",
            ];
            random.Shuffle(written);
            repeats.Add($"[Repeat(BoundedBy = \"the graph\")] static class {New("Joined")} {{ {string.Concat(written.Select(r => $"[Rule] static {r};\n"))} }}");
            kept.Add($"typeof({pairs})");
        }

        /// <summary>
        /// A repeat that begins with a join of what was known before it, and goes on over the same table by the same key. A device may spread it
        /// while another goes in rounds, and each has to make the lists that its own way looks into.
        /// </summary>
        void Begun()
        {
            var before = Fact("Any", "Ref<N> N");
            var got = Fact("Any", "Ref<N> N");
            rules.Add($"[Rule] static Facts<{before}> R{before}(Table<N> ns) => from n in ns.Rows where {Bool(1)} select new {before}(n);");
            string Where() => Pick("", $" where l.W != {random.Next(-2, 5)}", " where l.W >= 0");
            string[] written =
            [
                $"Facts<{got}> A(Table<{before}> bs, Table<L> ls) => from b in bs join l in ls on b.N equals l.From{Where()} select new {got}(l.To)",
                $"Facts<{got}> B(Table<{before}> bs, Table<L> ls) => from b in bs join l in ls on b.N equals l.To{Where()} select new {got}(l.From)",
                $"Facts<{got}> C(Table<{got}> gs, Table<L> ls) => from g in gs join l in ls on g.N equals l.From{Where()} select new {got}(l.To)",
                $"Facts<{got}> D(Table<{got}> gs, Table<L> ls) => from g in gs join l in ls on g.N equals l.To{Where()} select new {got}(l.From)",
            ];

            // At least one that begins and one that goes on.
            string[] taken = Chance(3) ? written : [written[random.Next(2)], written[2 + random.Next(2)]];
            random.Shuffle(taken);
            repeats.Add($"[Repeat(BoundedBy = \"the graph\")] static class {New("Begun")} {{ {string.Concat(taken.Select(r => $"[Rule] static {r};\n"))} }}");
            finished.Add($"n.{got}");
            kept.Add($"typeof({got})");
        }

        void Repeat()
        {
            var least = Fact("Min", "Ref<N> N, int V");
            var most = Fact("Max", "Ref<N> N, long V");
            var any = Fact("Any", "Ref<N> N");
            var all = Fact("All", "Ref<N> N, bool V");
            var set = Fact("Union", "Ref<N> N, Ref<N> V", Chance(2) ? $", Limit = {random.Next(1, 4)}" : "");
            var pairs = Fact("Any", "Ref<N> A, Ref<N> B");
            var name = New("Loop");
            string Extra() => Pick("", $" where l.To.{any}", $" where !l.From.{all}", $" where l.From.{set}.Contains(l.To)", $" let n = l.To where {Bool(2)}");
            string[] written =
            [
                $"Facts<{least}> A(Table<N> ns) => from n in ns.Rows where {Bool(2)} select new {least}(n, {Int(1)})",
                $"Facts<{least}> B(Table<L> ls) => from l in ls from d in l.From.{least}{Extra()} select new {least}(l.To, Arithmetic.AddSaturating(d, Math.Max(l.W, 0)))",
                $"Facts<{most}> C(Table<L> ls) => from l in ls from d in l.From.{least} where d < {random.Next(-3, 9)} select new {most}(l.To, Math.Min(5, l.W))",
                $"Facts<{most}> D(Table<{most}> known) => from k in known from next in k.N.Next select new {most}(next, k.V)",
                $"Facts<{any}> E(Table<L> ls) => from l in ls from d in l.To.{most} where d > {random.Next(-2, 4)} || l.From.{any} select new {any}(l.From)",
                $"Facts<{all}> F(Table<L> ls) => from l in ls{Extra()} select new {all}(l.To, l.From.{all} && l.W != 0)",
                $"Facts<{set}> G(Table<N> ns) => from n in ns.Rows where {Bool(1)} select new {set}(n, n)",
                $"Facts<{set}> H(Table<L> ls) => from l in ls from v in l.From.{set}{Extra()} select new {set}(l.To, v)",
                $"Facts<{pairs}> I(Table<{pairs}> ps, Table<L> ls) => from p in ps join l in ls on p.B equals l.From select new {pairs}(p.A, l.To)",
                $"Facts<{pairs}> J(Table<L> ls) => from l in ls where l.From.{any} || l.To.{set}.IsUnknown select new {pairs}(l.From, l.To)",

                // Facts that grow are joined with facts that grow: each looks for the other in lists that get longer with them.
                $"Facts<{pairs}> K(Table<{pairs}> ps, Table<{pairs}> qs) => from p in ps join q in qs on p.B equals q.A select new {pairs}(p.A, q.B)",

                // Rows that still come refer to the rows that new facts are about.
                $"Facts<{pairs}> M(Table<{pairs}> ps) => from p in ps where p.B.{any} select new {pairs}(p.B, p.A)",
            ];
            random.Shuffle(written);
            repeats.Add($"[Repeat(BoundedBy = \"the graph\")] static class {name} {{ {string.Concat(written.Select(r => $"[Rule] static {r};\n"))} }}");
            finished.Add($"n.{any}");
            finished.Add($"(n.{least} is null)");
        }

        // Repeats that may have detours: what one rule finds others may find too, if it were not for one condition.
        void Spread()
        {
            var got = Fact("Any", "Ref<N> N");
            string Start() => Pick($"({Int(1)} & 1) == {random.Next(2)}", $"({Int(1)} & 3) == ({Int(1)} & 3)", Bool(1));
            string Link() => Pick($"l.W == {random.Next(-2, 5)}", "l.From == l.To", $"l.W != {random.Next(-2, 5)}", "l.W >= 0", $"(l.W & 1) == {random.Next(2)}");
            string[] written =
            [
                $"Facts<{got}> A(Table<N> ns) => from n in ns.Rows where {Start()} select new {got}(n)",
                $"Facts<{got}> B(Table<L> ls) => from l in ls where {Link()} select new {got}(l.{Pick("From", "To")})",
                $"Facts<{got}> C(Table<L> ls) => from l in ls where l.From.{got}{(Chance(2) ? $" && {Link()}" : "")} select new {got}(l.To)",
                $"Facts<{got}> D(Table<L> ls) => from l in ls where l.{Pick("From", "To")}.{got} && {Link()} select new {got}(l.{Pick("From", "To")})",
            ];
            random.Shuffle(written);
            repeats.Add($"[Repeat(BoundedBy = \"the graph\")] static class {New("Loop")} {{ {string.Concat(written.Take(random.Next(2, 5)).Select(r => $"[Rule] static {r};\n"))} }}");
            finished.Add($"n.{got}");
        }

        // What the other kinds of program do not use: positions in a range and parts of one, groups of links that lead to each other, rows that refer to rows of their own table, and numbers of 32 bits with a point.

        string Position() => $"((n.X & 7) - {random.Next(4)})";

        string Float(int depth) => depth == 0
            ? Pick("n.F", "n.F", "(float)n.X", "(float)n.Y", "(float)n.D", "0.1f", "(float)n.Pair.High", "(float)(uint)n.X")
            : random.Next(8) switch
            {
                0 => $"({Float(depth - 1)} + {Float(depth - 1)})",
                1 => $"({Float(depth - 1)} - {Float(depth - 1)})",
                2 => $"({Float(depth - 1)} * {Float(depth - 1)})",
                3 => $"({Float(depth - 1)} / {Float(depth - 1)})",
                4 or 5 => $"({Float(0)} {Pick("<", ">=")} {Float(0)} ? {Float(depth - 1)} : {Float(depth - 1)})",
                6 => $"(-{Float(depth - 1)})",
                _ => $"(float)((double){Paren(Float(depth - 1))} * n.D)",
            };

        string OfFloat() => Pick($"(int){Paren(Float(2))}", $"(int)(long){Paren(Float(2))}", $"({Float(2)} {Pick("<", "<=", "==", "!=", ">")} {Float(1)} ? 1 : 0)", "(n.F != n.F ? 1 : 0)");

        string OfRange()
        {
            var (row, found) = (New("v"), New("v"));
            return random.Next(5) switch
            {
                0 => $"(n.Items.At({Position()}) is {{ }} {found} ? {found}.K : -7)",
                1 => $"n.Items.Part({Position()}, {Position()}).Count",
                2 => $"(n.Next is {{ }} {row} && {row}.Items.At({Position()}) is {{ }} {found} ? n.Items.IndexOf({found}) ?? -1 : -2)",
                3 => $"(n.Items.At({Position()}) is {{ }} {found} ? n.Items.Part({Position()}, 2).IndexOf({found}) ?? -3 : -4)",
                _ => $"(n.Items.Part({Position()}, 3).At({random.Next(3)}) is {{ }} {found} ? (int){found}.U + (n.Items.IndexOf({found}) ?? -5) : -6)",
            };
        }

        void Further()
        {
            for (var i = 0; i < 6; i++) Extra();
            for (var i = 0; i < 3; i++) Several();
        }

        // Several rules for one fact whose value is kept by rows. Several columns of its table are then counted before the rows of any of
        // them are stored, if the program is solved, which it is for what it gives out. All rules give a row the same value.
        void Several()
        {
            var (type, value) = random.Next(3) switch
            {
                0 => ("int", Int(0)),
                1 => ("long", Long(0)),
                _ => ("Ref<N>?", "n.Next"),
            };
            var fact = Fact("Only", $"Ref<N> N, {type.TrimEnd('?')} V");
            var from = "";
            if (type == "Ref<N>?") (from, value) = (" from next in n.Next", "next");
            var rules = 1 + random.Next(2, 4);
            for (var i = 0; i < rules; i++)
                late.Add($"[Rule] static Facts<{fact}> R{fact}x{i}(Table<N> ns, Table<M> ms, Table<L> ls) => from n in ns.Rows where {Pick("n.X > 0", "n.Y > 2", "(n.X & 1) == 0", "n.Color == Color.Green", "n.Items.Count < 3")}{from} select new {fact}(n, {value});");
            kept.Add($"typeof({fact})");
        }

        void Extra()
        {
            var where = Chance(2) ? $" where {Bool(2)}" : "";
            string fact, rule, tables = "Table<N> ns, Table<M> ms, Table<L> ls", type;
            switch (random.Next(9))
            {
                case 0: fact = type = Fact("Only", "Ref<N> N, int V, int W"); rule = $"from n in ns.Rows{where} select new {fact}(n, {OfRange()}, {OfRange()})"; break;
                case 1:
                    fact = type = Fact("Any", "Ref<N> N, Ref<M> M, int V");
                    rule = $"from n in ns.Rows{where} from m in n.Items.Part({Position()}, {Position()}).Rows select new {fact}(n, m, n.Items.IndexOf(m) ?? -1)"; break;
                case 2:
                    fact = type = Fact("Only", "Ref<N> N, int V, bool B");
                    rule = $"from n in ns.Rows{where} select new {fact}(n, {OfFloat()}, {OfFloat()} > 0)"; break;
                case 3:
                    fact = type = Fact("Only", "Ref<N> N, float V");
                    rule = $"from n in ns.Rows{where} select new {fact}(n, {Float(3)})"; break;
                case 4:
                    fact = type = Fact("Only", "Color C, int Least, int Most");
                    rule = $"from n in ns.Rows{where} group n by n.Color into g select new {fact}(g.Key, g.Min(n => (int){Paren(Float(2))}), g.Max(n => (int)(long){Paren(Float(2))}))"; break;
                case 5:
                    fact = type = Fact("Only", "Ref<N> N, Ref<N> G");
                    var end = Pick("l.From", "l.W > 0 ? l.From : null", "l.From.Next");
                    rule = $"from c in ls.Collapse(l => {end}, l => {Pick("l.To", "l.W < 3 ? l.To : null")}) select new {fact}(c.Row, c.Group)"; break;
                case 6: // Groups of what rules made, and what is totalled over each.
                    var link = Fact("Any", "Ref<N> A, Ref<N> B");
                    late.Add($"[Rule] static Facts<{link}> R{link}(Table<L> ls) => from l in ls let n = l.From{where} select new {link}(n, l.To);");
                    var group = Fact("Only", "Ref<N> N, Ref<N> G");
                    late.Add($"[Rule] static Facts<{group}> R{group}(Table<{link}> links) => from c in links.Collapse(k => k.A, k => k.B) select new {group}(c.Row, c.Group);");
                    fact = type = Fact("Sum", "Ref<N> G, long V");
                    tables = $"Table<{group}> groups";
                    rule = $"from g in groups select new {fact}(g.G, g.N.Y)"; break;
                case 7: // Rows that refer to rows of their own table.
                    var most = random.Next(1, 5);
                    var made = Fact("Any", "Ref<N> N, Ref<{0}>? A", $", Nesting = {most}");
                    facts[^1] = facts[^1].Replace("{0}", made);
                    var loop = New("Loop");
                    repeats.Add($"[Repeat(BoundedBy = \"the nesting\")] static class {loop} {{ "
                        + $"[Rule] static Facts<{made}> A(Table<N> ns) => from n in ns.Rows where {Bool(1)} select new {made}(n, null); "
                        + $"[Rule] static Facts<{made}> B(Table<{made}> all, Table<L> ls) => from t in all.Rows join l in ls on t.N equals l.From where t.Nesting < {most} && l.W {Pick("> 0", "< 2", "== 1")} select new {made}(l.To, t); }}");
                    fact = type = Fact("Sum", "Ref<N> N, int D, int V");
                    tables = $"Table<{made}> all";
                    rule = $"from t in all.Rows select new {fact}(t.N, t.Nesting, t.A is {{ }} before ? before.N.X + before.Nesting : -1)"; break;
                default:
                    fact = type = Fact("Sum", "Ref<N> N, long V");
                    rule = $"from n in ns.Rows{where} from m in n.Items.Part({Position()}, 2).Rows select new {fact}(n, (n.Items.IndexOf(m) ?? 9) + m.K)"; break;
            }

            late.Add($"[Rule] static Facts<{type}> R{type}({tables}) => {rule};");
        }

        string Writing() => $"""
            [Rule] static Bytes {New("W")}(Table<N> ns) =>
                (from n in ns.Rows where {Bool(2)} orderby {Int(1)}, n select n).WriteBytes(n =>
                    Write.Signed({Long(2)}) + ({Bool(1)} ? Write.UInt32((uint){Int(2)}) : Write.Unsigned((ulong){Long(1)})) + Write.UInt64(n.Pair.High) + ({Bool(1)} ? Write.Text("a longer text") + Write.Signed({Int(1)}) : Write.Text("no")) + Write.Byte((byte)n.Color));
            """;
    }
}
