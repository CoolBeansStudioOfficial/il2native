using System.Globalization;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>Reads the measured numbers into the table that the rules read. No build measures anything.</summary>
static class Measured
{
    const string Resource = "Canopy.Compiler.Division.Measured.txt";

    /// <summary>One row for each kind of device, in the order of <see cref="Target"/>.</summary>
    public static IReadOnlyList<Chosen> All { get; } = Read();

    static Chosen[] Read()
    {
        using var stream = typeof(Measured).Assembly.GetManifestResourceStream(Resource) ?? throw new InvalidOperationException($"{Resource} is not in the compiler.");
        using var reader = new StreamReader(stream);
        var values = new Dictionary<(Target, string), int>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            values.Add(((Target)Enum.Parse(typeof(Target), words[0], ignoreCase: true), words[1]), int.Parse(words[2], CultureInfo.InvariantCulture));
        }

        // Every name has to be said for every kind of device. Nothing else stands in for one that is not.
        int Value(Target target, string name) => values.TryGetValue((target, name), out var value) ? value : throw new InvalidOperationException($"{Resource} does not say {name} for {target}.");
        return [.. new[] { Target.Cpu, Target.WebGpu, Target.Cuda }.Select(t => new Chosen(t, Value(t, "columns-per-loop"), Value(t, "shared-part-lines")))];
    }
}
