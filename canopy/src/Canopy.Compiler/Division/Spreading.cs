namespace Canopy.Compiler.Division;

/// <summary>A fact that is one bit for each row while it spreads, and for each row one word if it has a value.</summary>
/// <param name="Rows">How many rows could have it.</param>
/// <param name="Words">Where the best value of each row is so far, or -1 if there are no values.</param>
/// <param name="IsSmallest">Whether the smallest word is the best.</param>
/// <param name="Next">On a graphics card: two columns of bits that take turns, what became known in this round and in the last.</param>
sealed record Spreading(int Rows, int Known, IReadOnlyList<int> Next, IReadOnlyList<Waiting> Uses, int Words = -1, bool IsSmallest = false)
{
    /// <summary>
    /// Links between facts that others wait for, along which a row can learn from one far away. Values may change on their way, so
    /// there are none if a fact has any.
    /// </summary>
    public static IReadOnlyList<(int From, int Start, int Members, int To)> LinksOf(IReadOnlyList<Spreading> facts) =>
        facts.Any(f => f.Words >= 0)
            ? []
            : [.. facts.SelectMany((f, from) => f.Uses.Where(u => u.Target >= 0 && u.Members >= 0).Select(u => (from, u.Start, u.Members, To: facts.ToList().FindIndex(t => t.Known == u.Target))))
                .Where(l => facts[l.To].Uses.Count > 0)];
}

/// <summary>Rows that wait for a fact.</summary>
/// <param name="Start">Where those that wait for each row begin, or -1 if each waits for the row with its own number.</param>
/// <param name="Members">Their numbers, or what to mark at once. For rows that wait for their own number, -1 or what to mark.</param>
/// <param name="Target">The bits to mark at once, or -1 if the body decides.</param>
/// <param name="IsOnlyWait">Whether they wait for nothing else, so that it does not matter who sees what first.</param>
sealed record Waiting(int Start, int Members, int Target, Action<KernelWriter>? Body, bool IsOnlyWait);

/// <summary>A rule each of whose rows waits for one row only, and changes a value on its way in one of the ways that can be put together.</summary>
/// <param name="From">The bits of what it waits for.</param>
/// <param name="To">The bits of what it gives.</param>
/// <param name="Rows">How many rows it has.</param>
/// <param name="Members">Where they are listed by what they wait for, or -1 if each waits for its own number.</param>
/// <param name="Link">The row that each waits for, the one that it gives something or -1, and three words that say what it does to a value.</param>
sealed record Passing(int From, int To, int Rows, int Members, Func<KernelWriter, IReadOnlyList<Leaf>> Link);
