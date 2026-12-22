using Canopy.Parallel;

namespace Canopy;

/// <summary>What is known about how good a method is.</summary>
public enum Standing
{
    /// <summary>No method can do with less than a constant factor of its work.</summary>
    Proven,

    /// <summary>Whether there is a better one is an open question.</summary>
    BestKnown,

    /// <summary>A better one is known, and Canopy does not have it yet.</summary>
    Improvable,
}

/// <summary>One kind of operation that a run was made of, and how close it is to the least work that could do it.</summary>
/// <param name="Name">The operation.</param>
/// <param name="Times">How many of them the program has. Those in a repeat count once.</param>
/// <param name="Least">The least that any method has to do.</param>
/// <param name="Method">What this one does.</param>
public sealed record Operation(string Name, int Times, string Least, string Method, Standing Standing);

static class Limits
{
    const string EachRow = "look at each row once, because any of them could change the result";

    public static IReadOnlyList<Operation> Of(Schedule schedule, bool isGpu) =>
        [.. All(schedule.Commands).Select(c => (Name: c.GetType().Name, Limit: Of(c, isGpu))).Where(c => c.Limit is not null).GroupBy(c => c)
            .Select(g => new Operation(g.Key.Name, g.Count(), g.Key.Limit!.Value.Least, g.Key.Limit.Value.Method, g.Key.Limit.Value.Standing))
            .OrderByDescending(o => o.Standing).ThenBy(o => o.Name, StringComparer.Ordinal)];

    static IEnumerable<Command> All(IEnumerable<Command> commands) => commands.SelectMany(c => c is Loop loop ? All(loop.Body).Prepend(c) : [c]);

    /// <summary>The limit of a command, or null for one that only keeps books.</summary>
    public static (string Least, string Method, Standing Standing)? Of(Command command, bool isGpu) => command switch
    {
        Along => (EachRow, "one pass on one core, and on several a second one that first finds what is carried to each core's rows", Standing.Proven),
        Fold => (EachRow, "two passes, each for every state at once, and one step for each 1,024 rows shared by 256 threads", Standing.Proven),
        Apply or Count or Mark => (EachRow, "one look at each row", Standing.Proven),
        Produce => ("look at each row and each match once", "one loop inside another. Joins happen in the order the rule gives, which is not always the best", Standing.BestKnown),
        Emplace => ("read each row and write each result once", "a total of how many each row makes, and then every one in its place. The rows themselves are gone over twice", Standing.Proven),
        Update => (EachRow, "each row is changed once, on a climb of 32 steps on average", Standing.Proven),
        Keep or Expand or Take or Concat or Scatter or Pick or Unpack or WriteBytes => ("read each row and write each result once", "a total of the sizes, and then every row in its place", Standing.Proven),
        Divide or GroupTotal or RunningTotal => (EachRow, "a total, combined up a tree", Standing.Proven),
        Gather => (EachRow, "a count for each key, a total of the counts, and every row in its place", Standing.Proven),
        Prefer => ("go on with each fact once, when its value is final", "the best of what waits first, in parts large enough for all cores. How few rounds could do without more work is an open problem", Standing.BestKnown),
        Chain or Merge => (EachRow, "a look in a hash table for each row, which takes a constant number of steps on average", Standing.Proven),
        Climb => (EachRow, "each row is solved once. Several cores gain nothing on one long chain", Standing.Proven),
        Rise => (EachRow, "each row is solved once, and handed to its parent. Trying all states has shown that the order of children does not matter", Standing.Proven),
        Ascend => (EachRow, "each row is solved once, after its children. Several cores gain nothing on one long chain", Standing.Proven),
        Walk => (EachRow, "each row is marked once, by whichever core comes first", Standing.Proven),
        Collapse when !isGpu => ("look at each row and each link once", "rounds on every core, and one walk through whatever is left", Standing.BestKnown),
        Collapse => ("look at each row and each link once", "every link in every round until nobody learns more, as ECL-SCC does it. No method with less work is known to be faster on a graphics card", Standing.BestKnown),
        Sort => (EachRow, "a pass for each digit in which the words differ. Few rows are merged instead, which is faster for them", Standing.Proven),
        Push => ("look at each row once for each fact it waits for", "exactly that, over all rounds together", Standing.Proven),
        Loop { Rounds: not Rounds.Waits } => (EachRow, "each round doubles the distance for one row of 32 picked at random, so all rounds together take less than one step for each row", Standing.Proven),
        Loop => ("as many rounds as facts must wait for each other", "one round for each step of the longest wait. How few rounds could do without more work is an open problem", Standing.BestKnown),
        _ => null,
    };
}
