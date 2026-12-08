namespace Il2Native.IL.Tests;

/// <summary>Shift 2, arena 4b step 4 (Lower/LocalGroups.cs): the runtime's link and unlink of a local store (Rt.ArenaLinkLocal,
/// ArenaUnlinkLocal) are ArenaLinkWith and ArenaUnlinkWith, which are ArenaLink's and ArenaUnlinkOld's bodies line for line plus
/// the lines marked "// (local)". The two stay separate functions (a call from one into the other cost the benchmarks 3%), so this
/// holds them in step: a change to one that the other lacks fails here.</summary>
static class LocalGroupChecks
{
    public static void Run(Checks c)
    {
        c.Section("groups: the local store's link and unlink are ArenaLink's and ArenaUnlinkOld's bodies (Runtime.cs)");
        var file = Path.Combine(EndToEnd.RepoRoot, "src", "Il2Native", "Upstream", "System.Private.CoreLib", "Boundary", "Runtime.cs");
        var text = File.ReadAllText(file);
        Same(c, text, "public static int ArenaLink(int val, int container, int slot)", "static int ArenaLinkWith(int val, int container, int slot, bool local)");
        Same(c, text, "static void ArenaUnlinkOld(int old, int container, int slot)", "static void ArenaUnlinkWith(int old, int container, int slot, bool local)");
    }

    static void Same(Checks c, string text, string original, string withLocal)
    {
        var a = Body(text, original);
        var b = Body(text, withLocal)?.Where(l => !l.Contains("// (local)")).ToList();
        if (a == null || b == null) { c.True($"{withLocal}: both bodies found", false); return; }
        int diff = 0;
        while (diff < Math.Min(a.Count, b.Count) && a[diff] == b[diff]) diff++;
        bool same = a.Count == b.Count && diff == a.Count;
        c.True($"{withLocal} is {original}'s body plus its (local) lines" + (same ? "" : $" (first difference at line {diff + 1}: \"{(diff < a.Count ? a[diff].Trim() : "")}\" against \"{(diff < b.Count ? b[diff].Trim() : "")}\")"), same);
    }

    /// <summary>The lines of the method body after the signature (its braces matched), or null.</summary>
    static List<string>? Body(string text, string signature)
    {
        int i = text.IndexOf(signature + "\n", StringComparison.Ordinal);
        if (i < 0) i = text.IndexOf(signature + "\r\n", StringComparison.Ordinal);
        if (i < 0) return null;
        int open = text.IndexOf('{', i + signature.Length);
        int depth = 0, k = open;
        for (; k < text.Length; k++)
        {
            if (text[k] == '{') depth++;
            else if (text[k] == '}' && --depth == 0) break;
        }
        return text[(open + 1)..k].Replace("\r\n", "\n").Split('\n').ToList();
    }
}
