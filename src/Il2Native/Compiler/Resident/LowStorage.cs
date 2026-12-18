namespace Il2Native.Compiler.Resident;

// Low IR carries an explicit scalar normalization, not the CLI element
// type that justified it. A backend maps these operations to its carriers.
internal static class LowStorage
{
    internal const uint Identity = 0, Truncate8Zero = 1, Truncate8Signed = 2,
        Truncate16Zero = 3, Truncate16Signed = 4, RoundToSingle = 5, Double = 6,
        UnsignedWide = 7, NoValue = 8, Reference = 9;
}
