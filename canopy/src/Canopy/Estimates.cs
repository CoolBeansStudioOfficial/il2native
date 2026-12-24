using Canopy.Parallel;

namespace Canopy;

/// <summary>What a run is expected to take on one device.</summary>
/// <param name="Device">The device's name.</param>
/// <param name="Time">From giving the inputs to having the outputs.</param>
/// <param name="Memory">The bytes that the run's tables and outputs take together.</param>
/// <param name="IsMeasured">
/// Whether it comes from earlier runs. Otherwise it comes only from how many commands the program has and how much each looks
/// at, which can be wrong by several times.
/// </param>
public sealed record Estimate(string Device, TimeSpan Time, long Memory, bool IsMeasured);

/// <summary>What one run took, from which others are estimated.</summary>
sealed record Measurement(string Device, long InputSize, TimeSpan? Time, long Memory);

static class Estimates
{
    /// <summary>How fast a kind of device is, as measured on one computer.</summary>
    /// <param name="Start">What a run takes at least.</param>
    /// <param name="EachCommand">What a command takes that has nothing to do.</param>
    /// <param name="EachValue">What it takes to read or write one value.</param>
    /// <param name="EachByte">What it takes to bring one byte to the device.</param>
    sealed record Speed(double Start, double EachCommand, double EachValue, double EachByte);

    /// <summary>How often the commands of a repeat are expected to run, and how much of each table they then see together.</summary>
    const int UsualRounds = 16, UsualShare = 1;

    /// <summary>How many bytes of memory a run takes for each byte of its input, if nothing is known.</summary>
    const int UsualGrowth = 6;

    static Speed SpeedOf(Device device) => device switch
    {
        { IsScalar: true } => new(0, 0, 40, 0),
        { Backend: Backend.Cuda } => new(300_000, 4_000, 0.05, 0.12),
        { Backend: Backend.WebGpu } => new(1_000_000, 6_000, 0.05, 0.3),
        _ when device == Device.SingleCore => new(0, 500, 0.8, 0),
        _ => new(20_000, 8_000, 0.3, 0),
    };

    public static Estimate Of(Device device, Schedule schedule, InputColumns input, IEnumerable<Measurement> past)
    {
        var size = SizeOf(input);
        var known = past.Where(p => p.Device == device.Name && p.InputSize > 0).ToList();
        // Runs that ended without room tell of memory only.
        var timed = known.Where(k => k.Time is not null).Select(k => (k.InputSize, Time: k.Time!.Value)).ToList();
        var memory = known.Count > 0 ? (long)(known.Max(k => k.Memory / (double)k.InputSize) * size) : UsualGrowth * size;
        if (timed.Count > 0) return new(device.Name, Measured(size, timed), memory, true);

        var speed = SpeedOf(device);
        var rows = input.Tables.Select(t => (long)t.Rows).Append(0).Max();
        var nanoseconds = speed.Start + size * speed.EachByte + schedule.Commands.Sum(c => c is Loop loop ? loop.Body.Sum(b => Of(b, UsualRounds, UsualShare)) : Of(c, 1, 1));
        return new(device.Name, TimeSpan.FromMicroseconds(nanoseconds / 1000), memory, known.Count > 0);

        double Of(Command command, int times, int share) =>
            times * speed.EachCommand + share * (double)rows * Liveness.ColumnsOf(command).Distinct().Count() * speed.EachValue;
    }

    /// <summary>
    /// The line through what earlier runs took that misses them by the least. With runs of one size only, time is taken to
    /// grow with the input.
    /// </summary>
    static TimeSpan Measured(long size, List<(long InputSize, TimeSpan Time)> known)
    {
        var (sizes, times) = (known.Average(k => (double)k.InputSize), known.Average(k => k.Time.TotalMilliseconds));
        var spread = known.Sum(k => (k.InputSize - sizes) * (k.InputSize - sizes));
        var slope = spread == 0 ? times / sizes : Math.Max(known.Sum(k => (k.InputSize - sizes) * (k.Time.TotalMilliseconds - times)) / spread, 0);
        var time = Math.Max(times + slope * (size - sizes), known.Min(k => k.Time.TotalMilliseconds) * Math.Min(1, size / (double)known.Min(k => k.InputSize)));
        return TimeSpan.FromMilliseconds(time);
    }

    public static long SizeOf(InputColumns input) =>
        input.Tables.Sum(t => Enumerable.Range(0, t.Count).Sum(i => (long)t.Rows * (t[i] switch { long[] => 8, byte[] => 1, _ => 4 }))) + (input.Bytes?.Length ?? 0);
}
