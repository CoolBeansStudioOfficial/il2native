namespace Canopy.Cuda;

/// <summary>
/// Where things are in the state of a run on CUDA, in 64-bit numbers. After these come row counts, then for each column its
/// address and its bytes, then what only commands need.
/// </summary>
static class CudaState
{
    /// <summary>0 while all is well, or <see cref="NoRoom"/> or <see cref="Broken"/>.</summary>
    public const int Failure = 0;

    /// <summary>Whether the loop being run has ended, so that the rest of its round does nothing.</summary>
    public const int Ended = 1;

    /// <summary>In bytes: what is in use, the most that was, and what there is.</summary>
    public const int Used = 2, Most = 3, Room = 4;

    /// <summary>How many columns have a place. The list of them, in the order of their places, is behind everything else.</summary>
    public const int Placed = 5;

    /// <summary>The bytes that would have been enough, or which promise was broken.</summary>
    public const int Detail = 6;

    /// <summary>Where the heap begins.</summary>
    public const int Heap = 7;

    /// <summary>Where kernels find what they may use, if they look first. See <see cref="CudaChecks"/>.</summary>
    public const int Regions = 8;

    /// <summary>When the last preparation began and of which rule it was.</summary>
    public const int Last = 9, LastRule = 10;

    /// <summary>Not zero if the run takes the time of each rule. Without it, preparations note none.</summary>
    public const int Timed = 13;

    /// <summary>When the first preparation began.</summary>
    public const int First = 15;

    /// <summary>A number that no chain of tiles had before. It goes on from run to run.</summary>
    public const int Epoch = 11;

    /// <summary>How many epochs the steps since the last preparation have.</summary>
    public const int Epochs = 14;

    /// <summary>How many tiles the status has room for.</summary>
    public const int Tiles = 12;

    /// <summary>Where row counts begin. The generator's <c>CudaKernels</c> has the same number.</summary>
    public const int FirstCount = 16;

    public const ulong NoRoom = 1, Broken = 2;

    /// <summary>What a tile's status can hold of the epoch. All statuses are cleared before that runs out.</summary>
    public const ulong MostEpochs = 1 << 22;

    /// <summary>Every column begins at a multiple of so many bytes.</summary>
    public const int Alignment = 16;
}
