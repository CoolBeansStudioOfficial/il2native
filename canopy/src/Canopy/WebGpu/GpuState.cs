namespace Canopy.WebGpu;

/// <summary>Where things are in the state buffer, in words. After these come row counts, columns and the list of used places.</summary>
static class GpuState
{
    /// <summary>0 while all is well, or <see cref="NoRoom"/>, <see cref="Broken"/> or <see cref="NoRounds"/>.</summary>
    public const int Failure = 0;

    /// <summary>Whether the loop being run has ended, so that the rounds left do nothing.</summary>
    public const int Ended = 1;

    public const int Used = 2;
    public const int Most = 3;
    public const int Room = 4;

    /// <summary>How many columns have a place, and where the list of them begins, in the order of their places.</summary>
    public const int Placed = 5;
    public const int Places = 8;

    /// <summary>The words that were missing, or which promise was broken.</summary>
    public const int Detail = 6;

    /// <summary>Whether the outputs fit in the result.</summary>
    public const int Published = 7;

    /// <summary>Where row counts begin. The generator's <c>WgslKernels</c> has the same number.</summary>
    public const int FirstCount = 16;

    public const uint NoRoom = 1;
    public const uint Broken = 2;
    public const uint NoRounds = 3;
}
