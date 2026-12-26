namespace Canopy;

/// <summary>
/// What a card has refused, and what may still be asked of it. A card cannot say how much memory it will give: it says no, and on
/// some the device is lost with that. So the smallest refusal is kept by the device, which outlives its sessions, and a run after it
/// asks for less, but for more than the run before had.
/// </summary>
static class Refusals
{
    /// <summary>How far apart what a run had and what was refused are when there is nothing left to try between them.</summary>
    const long Nothing = 1L << 25;

    /// <summary>
    /// The most that a run may ask of a card that refused so much, if the run before had so much: half of what was refused, or, where
    /// that is no more than it had, halfway between the two. Null if nothing lies between them, so the card cannot hold the run.
    /// All in bytes. A run that is new has had nothing.
    /// </summary>
    public static long? MostToAsk(long refused, long had, long needed)
    {
        var half = refused / 2;
        var most = half > had ? half : had + (refused - had) / 2;
        return refused - had <= Math.Max(Nothing, had / 8) || needed >= refused ? null : most;
    }
}
