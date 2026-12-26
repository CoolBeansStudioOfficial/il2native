using Canopy;

namespace CanopyTests;

/// <summary>Rules may be as long as C# allows. Languages of cards only allow so many brackets and branches inside of each other.</summary>
public class LongRuleTests
{
    static string Program(string value) => $$"""
        using Canopy;
        using System.Linq;
        [Table] public readonly partial record struct N(int A, int B);
        [Fact(Combine.Max)] public readonly partial record struct Found(int A, int Value);
        [Stage(Reads = [typeof(N)])] public static class S
        {
            [Rule] static Facts<Found> Find(Table<N> ns) => from n in ns select new Found(n.A, {{value}});
        }
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Found)])] public static partial class P;
        public static class Host
        {
            public static P.Input Fill()
            {
                var (random, input) = (new System.Random(5), new P.Input());
                for (var i = 0; i < 3000; i++) input.N.Add(new(random.Next(-2000, 2000), random.Next(-2000, 2000)));
                return input;
            }
        }
        """;

    static void Agrees(string value, string what)
    {
        var program = Build.Load(Program(value));
        var (type, input) = (program.GetType("P")!, program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, null)!);
        var expected = Agreement.Run(type, input, Device.Scalar);
        var wrong = new List<string>();
        foreach (var device in Devices.Parallel)
        {
            try
            {
                Agreement.SameSolved(type, input, expected, device, $"{what}, {device.Name}");
            }
            catch (Exception failure)
            {
                wrong.Add($"{what}, {device.Name}: {failure.GetType().Name} {failure.Message[..Math.Min(300, failure.Message.Length)]}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>Each condition is asked only if those before it did not hold, and they are of no kind that a table could answer.</summary>
    [Theory, InlineData(16), InlineData(64), InlineData(130), InlineData(500)]
    public void Chains_of_conditions_agree(int length) =>
        Agrees(string.Concat(Enumerable.Range(1, length).Select(i => $"(n.A ^ {i * 37}) * {2 * i + 1} + n.B < {-900_000 - i * 1000 + (i % 7 * 5000)} ? n.B * {i + 2} + {i} : ")) + "n.A - n.B", $"{length} choices");

    [Theory, InlineData(64), InlineData(130), InlineData(500)]
    public void Conditions_that_all_must_hold_agree(int length) =>
        Agrees($"({string.Join(" && ", Enumerable.Range(1, length).Select(i => $"(n.A ^ {i * 37}) + n.B * {i} != {i * 11}"))}) ? n.B : -1", $"{length} conditions");

    [Theory, InlineData(130), InlineData(500)]
    public void Long_sums_agree(int length) =>
        Agrees(string.Join(" + ", Enumerable.Range(1, length).Select(i => $"(n.A ^ {i * 37}) / {i + 1}")), $"{length} terms");
}
