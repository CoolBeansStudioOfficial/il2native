using System.Text;
using Canopy;

namespace CanopyTests;

/// <summary>What rows write as text is the same on every device, whether or not the input has bytes of its own.</summary>
public class TextTests
{
    /// <param name="bytes">The input's own bytes, or null if it has none.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("seven..")]
    [InlineData("eight...")]
    public void Texts_are_written(string? bytes)
    {
        var (table, input) = bytes is null ? ("", "") : (", typeof(byte)", $"input.Bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(\"{bytes}\"));");
        var assembly = Build.Load($$"""
            [Table] public readonly partial record struct N(int X);
            [Stage(Reads = [typeof(N){{table}}])]
            public static class Rules
            {
                [Rule] static Bytes Said(Table<N> ns) => (from n in ns.Rows orderby n select n).WriteBytes(n => Say(n.X) + Write.Text("\n"));

                public static Write Say(int x) => (x % 5) switch
                {
                    0 => Write.Nothing,
                    1 => Write.Text("one"),
                    2 => Write.Text("two, which is much longer than \"one\" → ") + Write.Byte((byte)(65 + x % 26)),
                    3 when x > 50 => Say2(x) + Write.Text("!"),
                    _ => Write.Text("other") + (x % 2 == 0 ? Write.Text(" and even") : Say2(x)),
                };

                static Write Say2(int x) => x % 3 == 0 ? Write.Text("(three)") : x % 7 == 0 ? Write.Text("(seven) ") + Write.Signed(x) : Write.Text("one");
            }
            [Fact(Combine.Only)] public readonly partial record struct Size(Ref<N> N, int Bytes);

            // One kernel makes one fact, one piece and many pieces for each row.
            [Stage(Reads = [typeof(N){{table}}])]
            public static class More
            {
                [Rule] static Facts<Size> Sizes(Table<N> ns) => from n in ns.Rows select new Size(n, Rules.Say(n.X).Size);
                [Rule] static Bytes Marks(Table<N> ns) => (from n in ns.Rows orderby n select n).WriteBytes(n => n.X % 2 == 0 ? Write.Text("even,") : Write.Text("odd,"));
            }
            [Pipeline(Inputs = [typeof(N){{table}}], Stages = [typeof(Rules)], Outputs = [])] public static partial class P;
            [Pipeline(Inputs = [typeof(N){{table}}], Stages = [typeof(Rules), typeof(More)], Outputs = [typeof(Size)])] public static partial class Q;
            public static class Fill
            {
                public static P.Input Of(int rows)
                {
                    var input = new P.Input();
                    for (var i = 0; i < rows; i++) input.N.Add(new(i));
                    {{input}}
                    return input;
                }

                public static Q.Input More(int rows)
                {
                    var input = new Q.Input();
                    for (var i = 0; i < rows; i++) input.N.Add(new(i));
                    {{input}}
                    return input;
                }
            }
            """);
        foreach (var (pipeline, fill) in ((string, string)[])[("P", "Of"), ("Q", "More")]) Check(assembly.GetType(pipeline)!, assembly.GetType("Fill")!.GetMethod(fill)!);
    }

    static void Check(Type pipeline, System.Reflection.MethodInfo fill)
    {
        foreach (var rows in (int[])[0, 1, 6, 300, 20_000])
        {
            var given = fill.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, given, Device.Scalar);
            if (rows == 6) Assert.Equal("\none\ntwo, which is much longer than \"one\" → C\nother(three)\nother and even\n\n", Written(expected));
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, given, device), $"{rows} rows, {device.Name}");
                Agreement.SameSolved(pipeline, given, expected, device, $"{rows} rows, {device.Name}");
            }
        }
    }

    static string Written(object result)
    {
        var output = result.GetType().GetProperty("Output")?.GetValue(result) ?? result;
        return Encoding.UTF8.GetString(((ReadOnlyMemory<byte>)output.GetType().GetProperty("Said")!.GetValue(output)!).Span);
    }
}
