using System.Collections;
using System.Reflection;
using System.Text;
using Canopy.Examples.Coverage;
using Canopy.Examples.Numbers;

namespace CanopyTests;

/// <summary>
/// What a browser's graphics card is compared on. Canopy.Browser runs these, and BrowserTests runs them with scalar on .NET,
/// which is the reference: the browser's own .NET converts numbers that are out of range differently.
/// </summary>
static class Cases
{
    /// <summary>A graph that a heap in small windows needs several bindings for.</summary>
    public static Collapsed.Input Windows() => Inputs.Graph(600, Enumerable.Range(0, 900).Select(i => (i * 7 % 600, i * i % 600)), 1);

    /// <summary>
    /// NaN, the infinities, and the numbers at and just beyond the ends of each whole type's range, as <see cref="double"/> and
    /// <see cref="float"/>, each converted to whole types, and large whole numbers converted to <see cref="float"/> and
    /// <see cref="double"/>.
    /// </summary>
    public static Calculate.Input Borders()
    {
        double[] ends =
        [
            sbyte.MinValue, sbyte.MaxValue, byte.MaxValue, short.MinValue, short.MaxValue, ushort.MaxValue,
            int.MinValue, int.MaxValue, uint.MaxValue, long.MinValue, long.MaxValue, ulong.MaxValue, 0,
        ];
        double[] values =
        [
            double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.0, 1e30, -1e30, 0.5, -0.5, -1.5, 300.5, -5,
            .. ends.SelectMany(end => (double[])[end - 1, end, end + 1, Math.BitDecrement(end), Math.BitIncrement(end), (float)end, MathF.BitDecrement((float)end), MathF.BitIncrement((float)end)]),
        ];
        var input = new Calculate.Input();
        foreach (var value in values) input.Pair.Add(new(value, 1, (float)value, 1, 1, 1, 1, 1, 1, 1, 1));

        // Numbers of 64 bits that a float or a double cannot hold, halfway between two that it can and just beside that.
        foreach (var bits in (int[])[24, 40, 53, 62, 63])
        {
            var tie = (1UL << bits) + (1UL << (bits - 24));
            foreach (var number in (ulong[])[tie - 1, tie, tie + 1, tie + (1UL << (bits - 23)), ~0UL - tie, ~0UL])
                input.Pair.Add(new(1, 1, 1, 1, (long)number, -(long)(number >> 1), number, 1, 1, 1, 1));
        }

        return input;
    }

    public static IEnumerable<(string Name, Type Pipeline, Func<object> Input)> All(IEnumerable<(string Name, Assembly Program)> programs)
    {
        foreach (var size in (int[])[0, 1, 7, 70, 600])
            for (var seed = 0; seed < 2; seed++)
                yield return ($"coverage {seed} {size}", typeof(Everything), () => size == 0 ? new Everything.Input() : Inputs.Forest(seed, size));
        foreach (var size in (int[])[0, 1, 7, 120])
            for (var seed = 0; seed < 2; seed++)
                yield return ($"flat {seed} {size}", typeof(Flat), () => Inputs.Rows(seed, size));
        for (var seed = 0; seed < 3; seed++)
        {
            var s = seed;
            var nodes = new Random(seed).Next(1, 600);
            yield return ($"collapsed {seed}", typeof(Collapsed), () =>
            {
                var random = new Random(s + 100);
                return Inputs.Graph(nodes, Enumerable.Range(0, nodes * 3 / 2).Select(_ => (random.Next(nodes), random.Next(nodes))).ToList(), s);
            });
            yield return ($"nested {seed}", typeof(Nested), () => Inputs.Shapes(s));
            yield return ($"numbers {seed}", typeof(Calculate), () => Inputs.Pairs(s, 300));
        }

        // Outputs too large to come with the submission are fetched after it, and many rounds take more than one try.
        yield return ("chain", typeof(Collapsed), () => Inputs.Graph(30_000, Enumerable.Range(0, 29_999).Select(i => (i, i + 1)), 1));

        yield return ("windows", typeof(Collapsed), Windows);
        yield return ("borders", typeof(Calculate), Borders);

        foreach (var (name, program) in programs)
            for (var run = 0; run < 4; run++)
            {
                var r = run;
                var pipeline = program.GetType("P")!;
                yield return ($"random {name} run {run}", pipeline, () =>
                {
                    var input = Activator.CreateInstance(pipeline.GetNestedType("Input")!)!;
                    program.GetType("Fill")!.GetMethod("Tables")!.Invoke(null, [input, new Random(r), r * 7, null]);
                    return input;
                });
            }
    }

    // Everything that a run gave: each output's bytes, or its rows and which of its sets are unknown.
    public static string Written(object result)
    {
        var output = result.GetType().GetProperty("Output")!.GetValue(result)!;
        var text = new StringBuilder();
        foreach (var property in output.GetType().GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var value = property.GetValue(output)!;
            text.Append(property.Name).Append('=');
            if (value is ReadOnlyMemory<byte> bytes) text.Append(Convert.ToHexString(bytes.Span));
            else
            {
                foreach (var row in (IEnumerable)value) Append(text, row);
                text.Append('?');

                // The last column of an unknown set has no meaning.
                foreach (var row in (IEnumerable)value.GetType().GetProperty("Unknown")!.GetValue(value)!) Append(text, row, leftOut: 1);
            }

            text.Append(';');
        }

        return text.ToString();
    }

    static void Append(StringBuilder text, object? value, int leftOut = 0)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        switch (value)
        {
            case null: text.Append('-'); break;
            case double d: text.Append(BitConverter.DoubleToInt64Bits(d)); break;
            case float f: text.Append(BitConverter.SingleToInt32Bits(f)); break;
            case Enum e: text.Append(Convert.ToInt64(e)); break;
            case IConvertible plain: text.Append(plain.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            default:
                var type = value.GetType();
                if (type.Name == "Ref`1") text.Append('#').Append(type.GetProperty("Index", Any)!.GetValue(value));
                else if (type.Name == "Range`1") text.Append(type.GetProperty("Start", Any)!.GetValue(value)).Append('+').Append(type.GetProperty("Count", Any)!.GetValue(value));
                else
                {
                    var parts = type.GetConstructors().MaxBy(c => c.GetParameters().Length)!.GetParameters();
                    text.Append('(');
                    foreach (var part in parts[..^leftOut])
                    {
                        Append(text, type.GetProperty(part.Name!)!.GetValue(value));
                        text.Append(',');
                    }

                    text.Append(')');
                }

                break;
        }
    }
}
