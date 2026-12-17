using System.Text.Json;
using System.Text.Json.Serialization;
using Il2Native.Compiler.Resident;

internal static class CompactionChecks
{
    private sealed record Vector(object Plan, uint[] Input, uint[] Expected);

    internal static void Run(string? outputPath)
    {
        int[] counts = [0, 1, 2, 3, 63, 64, 65, 255, 256, 257, 4097];
        foreach (int count in counts)
        {
            Check(count, _ => 0);
            Check(count, _ => 1);
            Check(count, i => (i & 1) == 0 ? 1u : 0u);
            Check(count, i => i % 7 == 3 ? (uint)i + 1 : 0u);
            Check(count, i => (uint)(i % 11));
        }

        foreach (int count in new[] { -1, int.MaxValue / 4 + 1 })
        {
            try { _ = Compaction.Create(count); throw new Exception($"Accepted invalid count {count}"); }
            catch (ArgumentOutOfRangeException) { }
            catch (OverflowException) when (count >= 0) { }
        }
        var wrongLength = Compaction.Create(1);
        try { Compaction.ExecuteScalar(wrongLength, new uint[wrongLength.WordCount + 1]); throw new Exception("Accepted incorrect storage length"); }
        catch (ArgumentException) { }

        if (outputPath is not null)
        {
            // Bound browser payloads while covering empty, partial-workgroup and multi-workgroup cases.
            var vectors = new List<Vector>();
            foreach (int count in counts)
            foreach (int pattern in new[] { 0, 1, 2, 3 })
            {
                uint[] input = Enumerable.Range(0, count).Select(i => pattern switch
                {
                    0 => 0u,
                    1 => 1u,
                    2 => (i & 1) == 0 ? 1u : 0u,
                    _ => i % 7 == 3 ? (uint)i + 1 : 0u
                }).ToArray();
                var plan = Compaction.Create(count);
                uint[] expected = Oracle(input);
                var planData = new
                {
                    count = plan.Count,
                    wordCount = plan.WordCount,
                    result = plan.Result,
                    steps = plan.Steps.Select(step => new
                    {
                        kernel = step.Kernel, step.Count, step.Stride, step.Input, step.Output
                    }).ToArray()
                };
                vectors.Add(new(planData, input, expected));
            }
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter());
            File.WriteAllText(outputPath, JsonSerializer.Serialize(vectors, options));
        }

        void Check(int count, Func<int, uint> select)
        {
            uint[] input = Enumerable.Range(0, count).Select(select).ToArray();
            uint[] expected = Oracle(input);
            var plan = Compaction.Create(count);
            if (plan.Count != count || plan.WordCount != checked(4 * count + 1) ||
                plan.Result != checked(3 * count))
                throw new Exception($"Incorrect layout for count {count}");
            if (count == 0 && !plan.Steps.IsEmpty || count > 0 &&
                (plan.Steps[0].Kernel != Kernel.Mark || plan.Steps[^1].Kernel != Kernel.Scatter))
                throw new Exception($"Invalid dispatch sequence for count {count}");

            uint[] actual = new uint[plan.WordCount];
            Array.Fill(actual, uint.MaxValue);
            input.CopyTo(actual, 0);
            Compaction.ExecuteScalar(plan, actual);
            if (!actual.AsSpan(plan.Result, count + 1).SequenceEqual(expected))
                throw new Exception($"Compaction mismatch for count {count}");
            for (int repeat = 0; repeat < 3; repeat++)
            {
                uint[] repeated = new uint[plan.WordCount];
                input.CopyTo(repeated, 0);
                Compaction.ExecuteScalar(plan, repeated);
                if (!repeated.AsSpan(plan.Result).SequenceEqual(expected)) throw new Exception("Compaction was nondeterministic");
            }
            Parallel.For(0, 4, _ =>
            {
                uint[] concurrent = new uint[plan.WordCount];
                input.CopyTo(concurrent, 0);
                Compaction.ExecuteScalar(plan, concurrent);
                if (!concurrent.AsSpan(plan.Result).SequenceEqual(expected)) throw new Exception("Parallel compaction was nondeterministic");
            });
        }
    }

    private static uint[] Oracle(ReadOnlySpan<uint> input)
    {
        var active = new List<uint>();
        for (int i = 0; i < input.Length; i++)
            if (input[i] != 0) active.Add(checked((uint)i));
        var result = new uint[input.Length + 1];
        result[0] = checked((uint)active.Count);
        active.CopyTo(result, 1);
        return result;
    }
}
