using System.ComponentModel;

namespace Canopy.Scalar;

/// <summary>What generated code makes a pipeline's outputs from.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class Results
{
    readonly Store store;
    readonly IReadOnlyDictionary<string, byte[]> written;

    internal Results(Store store, IReadOnlyDictionary<string, byte[]> written) => (this.store, this.written) = (store, written);

    public ResultTable<T> Result<T>() where T : struct, ITable<T> => new(store.Facts<T>());

    public ReadOnlyMemory<byte> Written(string rule) => written[rule];
}
