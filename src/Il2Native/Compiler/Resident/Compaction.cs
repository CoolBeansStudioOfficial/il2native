using System.Collections.Immutable;

namespace Il2Native.Compiler.Resident;

internal enum Kernel { Mark, Scan, Scatter }

/// <summary>One executor-independent dispatch. Input and Output are uint-word offsets.</summary>
internal readonly record struct Dispatch(Kernel Kernel, int Count, int Stride, int Input, int Output);

/// <summary>
/// Stable compaction of nonzero input words.
/// Input is [0, Count), scratch is [Count, 3*Count), and Result is
/// [3*Count, 4*Count+1). Result[0] is the active count, followed by active indices.
/// </summary>
internal sealed class Compaction
{
    internal int WordCount { get; }
    internal int Count { get; }
    internal int Result { get; }
    internal ImmutableArray<Dispatch> Steps { get; }

    private Compaction(int count, int wordCount, ImmutableArray<Dispatch> steps)
    {
        Count = count;
        WordCount = wordCount;
        Result = checked(3 * count);
        Steps = steps;
    }

    internal static Compaction Create(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));

        // Validate every offset and the required caller storage before allocating the plan.
        int wordCount = checked(4 * count + 1);
        int result = checked(3 * count);
        var steps = ImmutableArray.CreateBuilder<Dispatch>();
        if (count != 0)
        {
            int first = count;
            int second = checked(2 * count);
            steps.Add(new(Kernel.Mark, count, 0, 0, first));

            int source = first;
            int destination = second;
            for (long stride = 1; stride < count; stride <<= 1)
            {
                steps.Add(new(Kernel.Scan, count, checked((int)stride), source, destination));
                (source, destination) = (destination, source);
            }

            steps.Add(new(Kernel.Scatter, count, 0, source, result));
        }
        return new(count, wordCount, steps.ToImmutable());
    }

    /// <summary>Reference executor for the exact dispatch sequence used by other executors.</summary>
    internal static void ExecuteScalar(Compaction plan, Span<uint> words)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (words.Length != plan.WordCount)
            throw new ArgumentException("Storage length must equal the plan's word count", nameof(words));

        words[plan.Result..].Clear();
        foreach (var step in plan.Steps)
        {
            switch (step.Kernel)
            {
                case Kernel.Mark:
                    for (int lane = 0; lane < step.Count; lane++)
                        words[step.Output + lane] = words[step.Input + lane] == 0 ? 0u : 1u;
                    break;

                case Kernel.Scan:
                    for (int lane = 0; lane < step.Count; lane++)
                    {
                        uint value = words[step.Input + lane];
                        if (lane >= step.Stride)
                            value = checked(value + words[step.Input + lane - step.Stride]);
                        words[step.Output + lane] = value;
                    }
                    break;

                case Kernel.Scatter:
                    words[step.Output] = words[step.Input + step.Count - 1];
                    for (int lane = 0; lane < step.Count; lane++)
                    {
                        if (words[lane] != 0)
                            words[step.Output + checked((int)words[step.Input + lane])] = checked((uint)lane);
                    }
                    break;

                default:
                    throw new InvalidOperationException($"Unknown compaction kernel {step.Kernel}");
            }
        }
    }
}
