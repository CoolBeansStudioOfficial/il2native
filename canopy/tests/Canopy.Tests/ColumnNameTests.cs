using System.Reflection;
using System.Text.RegularExpressions;
using Canopy.Parallel;

namespace CanopyTests;

/// <summary>
/// A column is freed when no command after it names it. So a kernel must not name a column that its command does not: it would read what has
/// taken its place. That is how a list became a circle and a card was lost. Needs no card: the kernels' texts say what they name.
/// </summary>
public class ColumnNameTests
{
    static IEnumerable<Type> PipelinesOf(Assembly assembly) =>
        assembly.GetTypes().Where(t => !t.ContainsGenericParameters && t.GetProperty("Program", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.PropertyType == typeof(Func<ParallelProgram>));

    static void Check(Type pipeline, List<string> wrong)
    {
        foreach (var name in (string[])["Program", "Solution"])
        {
            var property = pipeline.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (property?.GetValue(null) is not Func<ParallelProgram> make) continue;
            var program = make();
            var commands = CommandProgramTests.Inside(program.WebGpuSchedule.Commands).ToList();

            // The kernels of a command are those from its first one to the next command's.
            var starts = commands.SelectMany(StartsOf).Distinct().Order().ToList();
            foreach (var command in commands)
            {
                var named = Liveness.ColumnsOf(command).ToHashSet();
                foreach (var start in StartsOf(command))
                {
                    var end = starts.Where(s => s > start).DefaultIfEmpty(program.WebGpu.Count).First();
                    for (var kernel = start; kernel < end; kernel++)
                    {
                        var columns = Regex.Matches(program.WebGpu[kernel], @"slots \+ (\d+)u\b(?! \*)").Select(m => int.Parse(m.Groups[1].Value) / 2)
                            .Concat(Regex.Matches(program.WebGpu[kernel], @"slots \+ 2u \* (\d+)u").Select(m => int.Parse(m.Groups[1].Value)));
                        var missing = columns.Where(c => !named.Contains(c)).Distinct().Order().ToList();
                        if (missing.Count > 0) wrong.Add($"{pipeline.FullName} {name}: kernel {kernel} of {command.GetType().Name} names columns {string.Join(", ", missing)}");
                    }
                }
            }
        }

        static IEnumerable<int> StartsOf(Command command) =>
            command.GetType().GetProperties().Where(p => p.Name is "Kernel" or "Measure" && p.PropertyType == typeof(int)).Select(p => (int)p.GetValue(command)!)
                .Concat(command is Push push ? push.Links.Select(l => l.Kernel) : []).Where(k => k >= 0);
    }

    static void Require(IEnumerable<Type> pipelines)
    {
        var wrong = new List<string>();
        var count = 0;
        foreach (var pipeline in pipelines)
        {
            count++;
            Check(pipeline, wrong);
        }

        Assert.True(count > 0);
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong.Take(30)));
    }

    [Fact]
    public void Kernels_name_only_their_commands_columns_in_examples() => Require(CommandProgramTests.Programs.Select(p => p.Pipeline));

    [Fact]
    [Trait("Takes", "Long")]
    public void Kernels_name_only_their_commands_columns_in_the_compiler() => Require(PipelinesOf(ItselfTests.Next.Value.Compiler));

    [Fact]
    [Trait("Takes", "Long")]
    public void Kernels_name_only_their_commands_columns_in_random_programs() => Require(
        Enumerable.Range(0, 60).SelectMany(seed => new[] { false, true }.SelectMany(flat => PipelinesOf(Assembly.Load(RandomPrograms.Image(seed, flat))))));
}
