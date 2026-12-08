// il2native: one hole of a composite format the compiler's format lowering (IL/Ir/Importer.cs, LowerFormat) turns into a
// string.Concat piece. The lowering calls Of<T> only for a hole whose argument the whole program's facts prove null or a
// boxed T, T an integer primitive or char, with no provider and no alignment or item format: there string.Format writes
// the value through ISpanFormattable.TryFormat with an empty format and a null provider, which is T.ToString() (the
// current culture's negative sign for a negative integer), and nothing for null. Nothing else calls it.
// docs/SIZE-HELLO.md section 3, cause 4.

namespace Il2Native.Runtime
{
    internal static class FormatHole
    {
        public static string? Of<T>(object? value) where T : struct => value == null ? null : ((T)value).ToString();
    }
}
