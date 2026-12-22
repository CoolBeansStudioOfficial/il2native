using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using Canopy.Examples;
using Canopy.Examples.Coverage;

namespace CanopyTests;

/// <summary>
/// Solving never changes a result. Solved plans are run by their definition, so this says nothing about any back end.
/// </summary>
public class SolverTests(Xunit.Abstractions.ITestOutputHelper log)
{
    /// <summary>Solves a plan for some of its outputs, and requires the same tables and bytes as without solving.</summary>
    static Pipeline Check(Pipeline plan, Dictionary<string, List<Cells>> inputs, IEnumerable<string> outputs, string where)
    {
        var asked = plan with { Outputs = outputs.ToSeq() };
        var solved = Solver.Solve(asked);
        var (expected, actual) = (new PlanRunner(plan, inputs, 1), new PlanRunner(PlanText.Read<Pipeline>(PlanText.Write(solved)), inputs, 2));
        expected.Run();
        actual.Run();
        foreach (var fact in asked.Outputs)
        {
            Assert.True(
                expected.Facts(fact).SequenceEqual(actual.Facts(fact)),
                $"{where}: {fact} differs.\nexpected: {string.Join(" ", expected.Facts(fact))}\nsolved:   {string.Join(" ", actual.Facts(fact))}\n{PlanText.Write(solved.Contents.Stages)}");
            Assert.Equal(expected.Unknown(fact), actual.Unknown(fact));
        }

        Assert.Equal(expected.Written.Keys.Order(), actual.Written.Keys.Order());
        foreach (var (rule, bytes) in expected.Written) Assert.True(bytes.SequenceEqual(actual.Written[rule]), $"{where}: the bytes of {rule} differ.");
        return solved;
    }

    static int Facts(Pipeline plan) => plan.Contents.Tables.OfType<FactTable>().Count();

    static int Steps(Pipeline plan) => plan.Contents.Stages.Sum(s => s.Steps.Count);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public void Random_programs_solved_for_random_outputs(bool flat, int part)
    {
        var (facts, factsLeft, steps, stepsLeft) = (0, 0, 0, 0);
        for (var seed = part * 100; seed < part * 100 + 12; seed++)
        {
            var (pipeline, input) = RandomPrograms.Load(5000 + seed, flat);
            var plan = PlanText.Read<Pipeline>((string)pipeline.GetField("Plan")!.GetValue(null)!);
            var random = new Random(seed);
            for (var run = 0; run < 5; run++)
            {
                var inputs = Agreement.Inputs(pipeline, plan, Agreement.Run(pipeline, input(run), Device.Scalar));
                var outputs = plan.Outputs.Where(_ => run == 0 || random.Next(5) == 0).ToList();
                var solved = Check(plan, inputs, outputs, $"seed {seed}, run {run}");
                if (run == 0) continue;
                (facts, factsLeft) = (facts + Facts(plan), factsLeft + Facts(solved));
                (steps, stepsLeft) = (steps + Steps(plan), stepsLeft + Steps(solved));
            }
        }

        log.WriteLine($"{facts} facts became {factsLeft}, {steps} steps became {stepsLeft}");
        Assert.True(factsLeft < facts && stepsLeft < steps, $"{facts} facts became {factsLeft}, {steps} steps became {stepsLeft}");
    }

    [Theory]
    [InlineData(typeof(Specification))]
    [InlineData(typeof(Everything))]
    [InlineData(typeof(Flat))]
    [InlineData(typeof(Nested))]
    [InlineData(typeof(Collapsed))]
    public void Examples_have_a_solution(Type pipeline)
    {
        var plan = PlanText.Read<Pipeline>((string)pipeline.GetField("Plan")!.GetValue(null)!);
        var solved = Solver.Solve(plan);
        log.WriteLine($"{Facts(plan)} facts became {Facts(solved)}, {Steps(plan)} steps became {Steps(solved)}");
        log.WriteLine(PlanText.Write(solved.Contents.Stages));
    }
}
