using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// How what a table or a value holds is stored: which of its leaves get a column of their own, and what kind of column that is.

/// <summary>A leaf of a column of a table, or of a value of a type.</summary>
/// <param name="Of">Which column or type.</param>
/// <param name="Place">Its place among the leaves.</param>
/// <param name="FitsByte">Whether a byte holds every value that its declaration allows.</param>
/// <param name="IsOfReference">Whether it says that there is a row to refer to.</param>
/// <param name="IsOfWhole">Whether that is said of all there is to store, and not of a part of it.</param>
/// <param name="IsInput">Whether only the host writes it: the column is one of an input table.</param>
/// <param name="IsText">Whether it is the bytes of texts.</param>
/// <param name="IsTotal">Whether it is what is added up for a fact.</param>
[Table] public readonly partial record struct StoredLeaf(int Of, int Place, Primitive Kind, bool FitsByte, bool IsOfReference, bool IsOfWhole, bool IsInput, bool IsText, bool IsTotal);

/// <summary>A leaf that has no column: a missing reference is -1. In a column of an input table that is so wherever it is.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasNoColumn(Ref<StoredLeaf> Leaf);

[Fact(Combine.Sum)] public readonly partial record struct LeftOutBefore(Ref<StoredLeaf> Leaf, long Number);

/// <summary>The column that a leaf is stored in, and what kind it is.</summary>
[Fact(Combine.Only)] public readonly partial record struct ColumnOfLeaf(Ref<StoredLeaf> Leaf, int Place, Stored As);

[Stage(Reads = [typeof(StoredLeaf)])]
public static class ColumnChoosing
{
    [Rule]
    static Facts<HasNoColumn> References(Table<StoredLeaf> leaves) => from leaf in leaves.Rows where leaf.IsOfReference && (leaf.IsInput || leaf.IsOfWhole) select new HasNoColumn(leaf);

    [Rule]
    static Facts<LeftOutBefore> Before(Table<HasNoColumn> without, Table<StoredLeaf> leaves) =>
        from one in without join leaf in leaves.Rows on one.Leaf.Of equals leaf.Of where one.Leaf.Place < leaf.Place select new LeftOutBefore(leaf, 1);

    static bool IsWide(Primitive kind) => kind is Primitive.I64 or Primitive.U64 or Primitive.F64;

    // Totals keep 64 bits, and are narrowed when they are read. A byte is for what only the host writes: see TableCode.IsNarrow.
    static Stored As(Ref<StoredLeaf> leaf) =>
        leaf.IsText ? Stored.Text : leaf.IsTotal || IsWide(leaf.Kind) ? Stored.Wide : TableCode.IsNarrow(leaf.IsInput, leaf.FitsByte) ? Stored.Small : Stored.Narrow;

    [Rule]
    static Facts<ColumnOfLeaf> Columns(Table<StoredLeaf> leaves) => from leaf in leaves.Rows where !leaf.HasNoColumn select new ColumnOfLeaf(leaf, leaf.Place - (int)leaf.LeftOutBefore, As(leaf));
}

/// <summary>Says how columns are stored.</summary>
[Pipeline(Inputs = [typeof(StoredLeaf)], Stages = [typeof(ColumnChoosing)], Outputs = [typeof(ColumnOfLeaf)])]
public static partial class ColumnStoring;
