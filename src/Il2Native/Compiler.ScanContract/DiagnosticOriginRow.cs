namespace Il2Native.Compiler.Resident;

// Publication data for humans, never an input to analysis or emission.
// Two checked UTF-8 name ranges are followed by the optional freeze witness.
internal static class DiagnosticOriginRow
{
    internal const int Names = 2, NameWidth = 6;
    internal const int CallSite = 6, RequestedAssembly = 7, RequestedToken = 8, Shape = 9, Selected = 10, Width = 11;
}
