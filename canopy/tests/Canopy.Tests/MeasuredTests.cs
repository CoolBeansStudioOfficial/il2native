using System.Collections;
using System.Reflection;
using Canopy;
using Canopy.Compiler;
using Canopy.Compiler.Division;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CanopyTests;

/// <summary>Section 8.4 of SPEC.md: the measured numbers decide which kernels there are, never what a run gives.</summary>
public class MeasuredTests
{
    // Columns that are written side by side with nothing carried along, and two rules with the same long bodies.
    const string Program = """
        [Table] public readonly partial record struct N(int X, int Y);
        [Fact(Combine.Only)] public readonly partial record struct Wide(Ref<N> N, int A, int B, int C, int D, int E, int F, int G, int H);
        [Fact(Combine.Only)] public readonly partial record struct Tall(Ref<N> N, int A, int B, int C, int D, int E, int F, int G, int H);
        [Stage(Reads = [typeof(N)])]
        public static class Rules
        {
            static int Mix(int x, int y)
            {
                var a = x * 31 + y;
                var b = a ^ (a >> 7);
                var c = b * 17 + x;
                var d = c ^ (c << 3);
                var e = d * 13 + y;
                var f = e ^ (e >> 11);
                var g = f * 7 + a;
                return g ^ b;
            }

            [Rule] static Facts<Wide> One(Table<N> ns) => from n in ns.Rows select new Wide(n, n.X, n.Y, Mix(n.X, 1), Mix(n.Y, 2), Mix(n.X, n.Y), Mix(n.Y, n.X), Mix(n.X, 5), Mix(n.Y, 7));
            [Rule] static Facts<Tall> Two(Table<N> ns) => from n in ns.Rows where n.X > 3 select new Tall(n, n.Y, n.X, Mix(n.Y, 1), Mix(n.X, 2), Mix(n.Y, n.X), Mix(n.X, n.Y), Mix(n.Y, 5), Mix(n.X, 7));
        }
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Rules)], Outputs = [typeof(Wide), typeof(Tall)])] public static partial class P;
        public static class Fill
        {
            public static P.Input Of(int rows)
            {
                var input = new P.Input();
                for (var i = 0; i < rows; i++) input.N.Add(new(i % 97, i));
                return input;
            }
        }
        """;

    [Fact]
    public void Other_values_give_other_kernels_and_the_same_results()
    {
        var recorded = Built(Measured.All);
        var few = Built([.. Measured.All.Select(chosen => new Chosen(chosen.Target, 1, 1))]);
        var many = Built([.. Measured.All.Select(chosen => new Chosen(chosen.Target, 1000, 1000))]);

        // Otherwise this would say nothing.
        Assert.NotEqual(few.Files, many.Files);
        foreach (var rows in (int[])[0, 1, 5000])
        {
            var expected = Told(recorded.Assembly, rows, Device.Scalar);
            foreach (var built in (Assembly[])[recorded.Assembly, few.Assembly, many.Assembly])
                foreach (var device in Devices.Parallel.Prepend(Device.Scalar))
                    Assert.Equal(expected, Told(built, rows, device));
        }
    }

    /// <summary>The rows that a run gives, as text.</summary>
    static string Told(Assembly assembly, int rows, Device device)
    {
        var input = assembly.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [rows])!;
        var result = Agreement.Run(assembly.GetType("P")!, input, device);
        var output = result.GetType().GetProperty("Output")!.GetValue(result)!;
        return string.Join("\n", ((string[])["Wide", "Tall"]).SelectMany(table => ((IEnumerable)output.GetType().GetProperty(table)!.GetValue(output)!).Cast<object>()).Select(row => row.ToString()));
    }

    static (string Files, Assembly Assembly) Built(IReadOnlyList<Chosen> measured)
    {
        var (compilation, files) = Build.With(Program, new CanopyGenerator { Measured = measured });
        return (files, Assembly.Load(Build.Emit(compilation)));
    }
}
