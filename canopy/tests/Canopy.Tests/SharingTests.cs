using Canopy.Cpu;

namespace CanopyTests;

/// <summary>How cores share rows whose parts cost something of their own (CANOPY.md 5.2).</summary>
public class SharingTests
{
    sealed class Part
    {
        public readonly List<(int From, int To)> Had = [];
        public bool IsOver;
    }

    /// <summary>Each row is gone over once, the rows of a part rise and touch each other, and the parts come in the order of their rows, whoever is slow.</summary>
    [Theory]
    [InlineData(0, 4, 1, 1)]
    [InlineData(1, 4, 1, 1)]
    [InlineData(3, 4, 1, 1)]
    [InlineData(1000, 4, 1, 7)]
    [InlineData(100_000, 8, 1000, 1)]
    [InlineData(100_000, 8, 1000, 64)]
    [InlineData(1_000_000, 16, 4096, 1 << 14)]
    public void Every_row_is_in_one_part(int rows, int cores, int grain, int least)
    {
        for (var slow = -1; slow < 3; slow++)
        {
            var times = new int[rows];
            var parts = new Workers(cores, grain).Share(rows, least, () => new Part(), (part, from, to) =>
            {
                Assert.False(part.IsOver);
                part.Had.Add((from, to));
                for (var i = from; i < to; i++) Interlocked.Increment(ref times[i]);

                // The rows of one core's part take far longer than all others.
                if (slow >= 0 && from / Math.Max(1, rows / cores) == slow) Thread.Sleep(1);
            }, part => part.IsOver = true);
            Assert.DoesNotContain(times, t => t != 1);
            var next = 0;
            foreach (var part in parts)
            {
                Assert.True(part.IsOver);
                foreach (var (from, to) in part.Had.Where(h => h.From < h.To))
                {
                    Assert.Equal(next, from);
                    next = to;
                }
            }

            Assert.Equal(rows, next);
        }
    }

    /// <summary>A core that has nothing left takes from one that is slow, so the slow one's rows are in more than one part.</summary>
    [Fact]
    public void Whoever_is_done_helps()
    {
        var parts = new Workers(4, 1).Share(4000, 10, () => new Part(), (part, from, to) =>
        {
            part.Had.Add((from, to));
            if (from < 1000) Thread.Sleep(20);
        }, _ => { });
        Assert.True(parts.Length > 4, $"{parts.Length} parts");
    }
}
