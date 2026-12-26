using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

/// <summary>
/// The numbers that decide how steps are put into kernels where nothing can be proven (section 3.4 of CANOPY.md), for one kind of
/// device. They are measured on real programs and recorded in Division/Measured.txt, which says where and how.
/// </summary>
/// <param name="ColumnsPerLoop">The most columns that a loop over rows on the CPU writes where nothing is carried along.</param>
/// <param name="SharedPartLines">From how many lines on a part that several kernels have is written once.</param>
[Table] public readonly partial record struct Chosen(Target Target, int ColumnsPerLoop, int SharedPartLines);
