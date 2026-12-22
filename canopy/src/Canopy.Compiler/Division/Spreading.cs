namespace Canopy.Compiler.Division;

/// <summary>A fact that is one bit for each row while it spreads.</summary>
/// <param name="Rows">How many rows could have it.</param>
/// <param name="Next">On a graphics card: two columns of bits that take turns, what became known in this round and in the last.</param>
sealed record Spreading(int Rows, int Known, IReadOnlyList<int> Next, IReadOnlyList<Waiting> Uses);

/// <summary>Rows that wait for a fact.</summary>
/// <param name="Start">Where those that wait for each row begin, or -1 if each waits for the row with its own number.</param>
/// <param name="Members">Their numbers, or what to mark at once. For rows that wait for their own number, -1 or what to mark.</param>
/// <param name="Target">The bits to mark at once, or -1 if the body decides.</param>
sealed record Waiting(int Start, int Members, int Target, Action<KernelWriter>? Body);
