using Canopy;

namespace CanopyTests;

/// <summary>Section 2.4: row functions, which processors compute in place and for several rows at a time where they can, and call where they cannot.</summary>
public class FunctionTests
{
    const string Source = """
        using System.Linq;

        [Table] public readonly partial record struct R(int A, uint B, short C, byte D, bool E, Kind K);
        public readonly record struct Pair(int A, int B);
        public enum Kind : byte { None, One, Two, Three }
        [Fact(Combine.Only)] public readonly partial record struct Early(Ref<R> Row, int V);
        [Fact(Combine.Only)] public readonly partial record struct Merged(Ref<R> Row, uint V);
        [Fact(Combine.Only)] public readonly partial record struct Shifted(Ref<R> Row, int V, uint W);
        [Fact(Combine.Only)] public readonly partial record struct Nested(Ref<R> Row, short V, bool W);
        [Fact(Combine.Only)] public readonly partial record struct Round(Ref<R> Row, int V);
        [Fact(Combine.Only)] public readonly partial record struct Wide(Ref<R> Row, long V);

        public static class Plain
        {
            // Some paths return before others.
            public static int EarlyOf(int a, uint b, Kind k)
            {
                if (a < 0) { if (k == Kind.Two) return -a; }
                else if (b > 7u) return a * 3;
                var c = a ^ (int)b;
                return k switch { Kind.None => c, Kind.One => c + 1, _ => c - (int)k };
            }

            // Variables that are set on one side, on both, and again.
            public static uint MergedOf(int a, uint b, bool e)
            {
                var x = b;
                var y = 5u;
                if (e) { x += (uint)a; y = x; } else { y ^= b; }
                if (a > 100) x = y - 1u;
                a = a == 0 ? 1 : a;
                return x * 31u + y + (uint)a;
            }

            public static int Left(int a) => (a << 5) ^ (a >> 3) ^ (a >>> 7);

            public static uint Right(uint b) => (b << 35) ^ (b >> 3) ^ (b >>> 7);

            // The parameters of both have the same numbers, and so have the variables of the rule.
            public static short Inner(int a, short c) { var b = (short)(c + a); return a > c ? b : (short)-b; }

            public static bool Outer(int a, short c, byte d) { var b = Inner(d, c); return b < Inner(b, (short)a) == (d > 9); }

            // This one goes round for every row, the next only for some, and the last has 64 bits.
            public static int RoundOf(int a, uint b) { for (var i = 0; i < 3; i++) a = a * 31 + (int)(b >> i); return a; }

            // Not every row has to go round.
            public static int SkipsOf(int a, bool e) { if (e) { for (var i = 0; i < 20; i++) a = a * 31 + i; } return a; }

            // Here none gets by without, whichever way it goes.
            public static int EitherOf(int a, uint b, bool e)
            {
                if (e) { for (var i = 0; i < 9; i++) a = a * 31 + i; return a; }
                else { var c = (int)b; for (var i = 5; i > 0; i--) c = (c ^ (c >> i)) + a; return c; }
            }

            // The rounds of one are those of the other as often, and only some have them.
            public static int DeepOf(int a, bool e) { for (var i = 0; i < 20; i++) { if (e) { for (var j = 0; j < 20; j++) a = a * 31 + j; } a ^= i; } return a; }

            // Small structs are given, chosen between and taken apart.
            public static Pair Turned(Pair p, bool e) => e ? new Pair(p.B, p.A) : p with { A = p.A + 1 };

            public static int PairsOf(int a, int c, bool e) { var p = Turned(new Pair(a, (short)c), e); var q = p == new Pair(0, 0) ? Turned(p, !e) : p; return q.A * 3 - q.B; }

            public static long WideOf(int a, uint b) => a < 0 ? (long)a * b : b;
        }

        [Stage(Reads = [typeof(R)])] public static class SEarly { [Rule] static Facts<Early> Make(Table<R> all) => from r in all.Rows select new Early(r, Plain.EarlyOf(r.A, r.B, r.K)); }
        [Stage(Reads = [typeof(R)])] public static class SMerged { [Rule] static Facts<Merged> Make(Table<R> all) => from r in all.Rows select new Merged(r, Plain.MergedOf(r.A, r.B, r.E)); }
        [Stage(Reads = [typeof(R)])] public static class SShifted { [Rule] static Facts<Shifted> Make(Table<R> all) => from r in all.Rows select new Shifted(r, Plain.Left(r.A), Plain.Right(r.B)); }
        [Stage(Reads = [typeof(R)])] public static class SNested { [Rule] static Facts<Nested> Make(Table<R> all) => from r in all.Rows select new Nested(r, Plain.Inner(r.D, r.C), Plain.Outer(r.A, r.C, r.D)); }
        [Stage(Reads = [typeof(R)])] public static class SRound { [Rule] static Facts<Round> Make(Table<R> all) => from r in all.Rows select new Round(r, Plain.RoundOf(r.A, r.B)); }
        [Fact(Combine.Only)] public readonly partial record struct Either(Ref<R> Row, int V);
        [Stage(Reads = [typeof(R)])] public static class SEither { [Rule] static Facts<Either> Make(Table<R> all) => from r in all.Rows select new Either(r, Plain.EitherOf(r.A, r.B, r.E)); }
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SEither)], Outputs = [typeof(Either)])] public static partial class PEither;
        [Fact(Combine.Only)] public readonly partial record struct Deep(Ref<R> Row, int V);
        [Stage(Reads = [typeof(R)])] public static class SDeep { [Rule] static Facts<Deep> Make(Table<R> all) => from r in all.Rows select new Deep(r, Plain.DeepOf(r.A, r.E)); }
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SDeep)], Outputs = [typeof(Deep)])] public static partial class PDeep;
        [Fact(Combine.Only)] public readonly partial record struct Pairs(Ref<R> Row, int V);
        [Stage(Reads = [typeof(R)])] public static class SPairs { [Rule] static Facts<Pairs> Make(Table<R> all) => from r in all.Rows select new Pairs(r, Plain.PairsOf(r.A, r.C, r.E)); }
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SPairs)], Outputs = [typeof(Pairs)])] public static partial class PPairs;
        [Fact(Combine.Only)] public readonly partial record struct Skips(Ref<R> Row, int V);
        [Stage(Reads = [typeof(R)])] public static class SSkips { [Rule] static Facts<Skips> Make(Table<R> all) => from r in all.Rows select new Skips(r, Plain.SkipsOf(r.A, r.E)); }
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SSkips)], Outputs = [typeof(Skips)])] public static partial class PSkips;
        [Stage(Reads = [typeof(R)])] public static class SWide { [Rule] static Facts<Wide> Make(Table<R> all) => from r in all.Rows select new Wide(r, Plain.WideOf(r.A, r.B)); }
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SEarly)], Outputs = [typeof(Early)])] public static partial class PEarly;
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SMerged)], Outputs = [typeof(Merged)])] public static partial class PMerged;
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SShifted)], Outputs = [typeof(Shifted)])] public static partial class PShifted;
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SNested)], Outputs = [typeof(Nested)])] public static partial class PNested;
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SRound)], Outputs = [typeof(Round)])] public static partial class PRound;
        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SWide)], Outputs = [typeof(Wide)])] public static partial class PWide;

        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(SEarly), typeof(SMerged), typeof(SShifted), typeof(SNested), typeof(SRound), typeof(SWide), typeof(SSkips), typeof(SPairs), typeof(SEither), typeof(SDeep)],
            Outputs = [typeof(Early), typeof(Merged), typeof(Shifted), typeof(Nested), typeof(Round), typeof(Wide), typeof(Skips), typeof(Pairs), typeof(Either), typeof(Deep)])]
        public static partial class All;

        public static class Host
        {
            public static (string, string) Of(int rows, Device device, bool isUnsolved)
            {
                var random = new System.Random(rows);
                int Any() => random.Next(6) switch { 0 => 0, 1 => int.MinValue, 2 => int.MaxValue, 3 => -1, _ => random.Next(-200, 200) };
                R[] all = [.. Enumerable.Range(0, rows).Select(_ => new R(Any(), (uint)Any(), (short)Any(), (byte)random.Next(256), random.Next(2) == 0, (Kind)random.Next(4)))];
                var input = new All.Input();
                input.R.AddRange(all);
                var expected = string.Join(";", all.Select(r => (Plain.EarlyOf(r.A, r.B, r.K), Plain.MergedOf(r.A, r.B, r.E), Plain.Left(r.A), Plain.Right(r.B), Plain.Inner(r.D, r.C), Plain.Outer(r.A, r.C, r.D),
                    Plain.RoundOf(r.A, r.B), Plain.WideOf(r.A, r.B), Plain.SkipsOf(r.A, r.E), Plain.PairsOf(r.A, r.C, r.E), Plain.EitherOf(r.A, r.B, r.E), Plain.DeepOf(r.A, r.E))));
                RunOptions? options = new() { Unsolved = isUnsolved };
                while (true)
                {
                    var result = All.Run(input, device, options);
                    if (result.Status != RunStatus.Done && result.Next is { } next) { options = next; continue; }
                    if (result.Status != RunStatus.Done) return (expected, $"{result.Status} {result.Problem}");
                    var o = result.Output!;
                    return (expected, string.Join(";", Enumerable.Range(0, rows).Select(i => (o.Early[i].V, o.Merged[i].V, o.Shifted[i].V, o.Shifted[i].W, o.Nested[i].V, o.Nested[i].W, o.Round[i].V, o.Wide[i].V, o.Skips[i].V, o.Pairs[i].V, o.Either[i].V, o.Deep[i].V))));
                }
            }
        }
        """;

    static readonly Lazy<System.Reflection.Assembly> Program = new(() => Build.Load(Source));

    [Theory]
    [InlineData(0), InlineData(1), InlineData(7), InlineData(1_003), InlineData(40_000)]
    [Trait("Takes", "Long")]
    public void Functions_give_what_they_do_in_CSharp(int rows)
    {
        foreach (var isUnsolved in (bool[])[false, true])
            foreach (var device in (Device[])[Device.Scalar, .. Devices.For(rows)])
            {
                var (expected, given) = ((string, string))Program.Value.GetType("Host")!.GetMethod("Of")!.Invoke(null, [rows, device, isUnsolved])!;
                Assert.True(expected == given, $"{device.Name}, unsolved {isUnsolved}: {given[..Math.Min(given.Length, 200)]}, expected {expected[..Math.Min(expected.Length, 200)]}");
            }
    }

    /// <summary>Both forms of a program, because it is the solved one that runs.</summary>
    [Theory]
    [InlineData("PEarly", true), InlineData("PMerged", true), InlineData("PShifted", true), InlineData("PNested", true), InlineData("PRound", true), InlineData("PSkips", true), InlineData("PDeep", false), InlineData("PEither", true), InlineData("PPairs", true), InlineData("PWide", false)]
    public void Processors_do_functions_for_several_rows_at_a_time(string pipeline, bool isExpected)
    {
        var parts = Text.Value.ReplaceLineEndings("\n").Split($"static partial class {pipeline}\n")[1].Split("static partial class ")[0].Split("static class SolvedParts");
        Assert.Equal(2, parts.Length);
        Assert.All(parts, part => Assert.Equal(isExpected, part.Contains("Vector<int>.Count")));
    }

    static readonly Lazy<string> Text = new(() => Build.With(Source, new()).Files);
}
