using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Canopy.Scalar;

/// <summary>What the properties Canopy generates are made of.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Access
{
    /// <summary>The row a reference refers to.</summary>
    public static T Load<T>(this Ref<T> row) where T : struct =>
        row.Store.Rows<T>()[row.Index];

    /// <summary>The fact with a key, if there is one.</summary>
    public static bool Find<K, F>(Ref<K> row, F key, out F fact) where K : struct where F : struct, ITable<F> =>
        row.Store.Facts<F>().TryFind(key, out fact);

    /// <summary>The set with a key. It is empty if no rule produced a member.</summary>
    public static Set<V> FindSet<K, F, V>(Ref<K> row, F key, Func<F, V> member, Func<Ref<K>, IEnumerable<V>>? everything)
        where K : struct where F : struct, ITable<F> where V : notnull =>
        row.Store.Facts<F>().Find(key, member, everything is null ? null : () => everything(row));

    /// <summary>How deep a row is nested.</summary>
    public static int Nesting<T>(Ref<T> row) where T : struct, ITable<T> => T.Info.NestingOf!(row.Load());

    /// <summary>The nesting of a row that refers to this one.</summary>
    public static int Inside<T>(Ref<T>? row) where T : struct, ITable<T> => row is null ? 0 : Nesting(row) + 1;

    /// <summary>Every row of a table, reached through a row of another.</summary>
    public static IEnumerable<Ref<T>> AllRows<K, T>(Ref<K> through) where K : struct where T : struct
    {
        var store = through.Store;
        return Enumerable.Range(0, store.Rows<T>().Count).Select(i => new Ref<T>(store, i));
    }

    public static int Compare<T>(Ref<T>? left, Ref<T>? right) where T : struct => Comparer<Ref<T>?>.Default.Compare(left, right);

    internal static ReadOnlyMemory<byte> Slice(Range<byte> bytes) =>
        bytes.Count == 0
            ? default
            : CollectionsMarshal.AsSpan(bytes.Store!.Rows<byte>().List).Slice(bytes.Start, bytes.Count).ToArray();
}
