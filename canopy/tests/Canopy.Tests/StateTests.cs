using System.Reflection;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace CanopyTests;

/// <summary>What the compiler finds out by trying all values of a state agrees with C#.</summary>
public class StateTests
{
    const string Source = """
        public enum Mood { Calm, Busy = 5, Wild = -3 }
        public readonly record struct Pair(bool Is, Mood Mood);
        [Table] public readonly partial record struct N(Ref<N>? Up);
        [Fact(Combine.Only)] public readonly partial record struct Got(Ref<N> N, Mood Mood);
        public static class Joining
        {
            public static Mood Loops(Mood a, Mood b)
            {
                var sum = 0;
                for (var i = 7; i > -3; i -= 2)
                {
                    if (i == (int)a) continue;
                    for (var j = 0; j < 4; j++)
                    {
                        if (j == 2 && b == Mood.Busy) break;
                        sum += i * j - (int)b;
                    }

                    if (sum > 40) break;
                    sum ^= 3;
                }

                return sum % 2 == 0 ? Mood.Calm : Mood.Wild;
            }

            static int Weight(Mood mood, int times)
            {
                switch (mood)
                {
                    case Mood.Calm: return times;
                    case Mood.Busy: return Math.Max(times * 2, 5);
                    default: return -times;
                }
            }

            public static Mood Calls(Mood a, Mood b) => Weight(a, 3) + Weight(b, 4) is var all && (byte)all > 200 ? Mood.Wild : all < 8 ? Mood.Calm : Mood.Busy;

            public static Pair Structs(Pair a, Pair b)
            {
                var same = a == b;
                var first = a with { Is = !a.Is };
                return same ? first : new Pair(a.Is | b.Is, first == b ? Mood.Busy : b.Mood);
            }
        }
        """;

    [Theory]
    [InlineData("Loops", "Mood.Busy", "s.After")]
    [InlineData("Calls", "Mood.Calm", "s.After")]
    [InlineData("Structs", "new Pair(true, Mood.Wild)", "s.After.Mood")]
    public void Two_states_are_together_what_CSharp_says(string method, string start, string mood)
    {
        var (compilation, errors) = Build.Compile($$"""
            {{Source}}
            [Stage(Reads = [typeof(N)])] public static class S
            {
                [Rule] static Facts<Got> Ups(Table<N> ns) => from s in ns.SolveUp(n => n.Up, {{start}}, (a, b) => Joining.{{method}}(a, b), (n, s) => s) select new Got(s.Row, {{mood}});
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Got)])] public static partial class P;
            """);
        Assert.Empty(errors);
        var plan = Assert.Single(ProgramReader.Read(compilation, default).Pipelines).Plan;
        var tree = Assert.Single(Nodes.All(plan.Contents).OfType<SolveUp>());
        var known = StatesTogether.Of([(plan.Contents, tree)])[tree];

        var assembly = Assembly.Load(Build.Emit(compilation));
        var (function, type) = (assembly.GetType("Joining")!.GetMethod(method)!, assembly.GetType("Mood")!);
        List<object> values = [.. new[] { "Calm", "Busy", "Wild" }.Select(name => Enum.Parse(type, name))];
        if (method == "Structs") values = [.. new[] { false, true }.SelectMany(is_ => values.Select(v => Activator.CreateInstance(assembly.GetType("Pair")!, is_, v)!))];
        Assert.Equal(values.Count, known.States);
        Assert.Equal(method switch { "Loops" => 1, "Calls" => 0, _ => 5 }, known.Start);
        Assert.Equal(values.SelectMany(a => values.Select(b => values.IndexOf(function.Invoke(null, [a, b])!))), known.All);
    }
}
