using System.Diagnostics;
using System.Text;
using Il2Native.Wasm;

namespace Il2Native.IL.Tests;

/// <summary>The module's debug and custom sections, read back from the bytes of a compile through the library API
/// (Il2NativeCompiler.Compile, as the command line and the package call it):
/// <list type="bullet">
/// <item>SPEC 4.2: the name section names the program's functions by their .NET frame names; the source map (v3) maps
/// every mapped code offset of a program method's function to a line of that method's source, and each statement line
/// of the methods to code; the sourceMappingURL section names the map when asked for;</item>
/// <item>SPEC 11.1.1: the version section records the compiler and ABI versions; the host runs a module of its ABI and
/// refuses one that says another (the section's text changed in place: the rule broken, the module refused).</item>
/// </list></summary>
static class ModuleSectionChecks
{
    const string Program = """
        using System;
        using System.Runtime.CompilerServices;

        static class P
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            static int Twice(int x)
            {
                int y = x * 2;                         // twice: first
                return y + (x & 1);                    // twice: second
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static string Label(int v)
            {
                if (v > 10) return "big " + v;         // label: first
                return "small " + v;                   // label: second
            }

            static void Main(string[] args)
            {
                int n = args.Length + 7;               // main: first
                Console.WriteLine(Label(Twice(n)));    // main: second
            }
        }
        """;

    public static void Run(Checks c)
    {
        c.Section("module sections: the name section and source map (SPEC 4.2), the version section (SPEC 11.1.1)");
        var fw = RuntimePrograms.Dir();
        if (fw == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }
        var dir = Path.Combine(Build.Dir, "sections");
        var refs = Directory.GetFiles(fw, "*.dll");
        byte[] payload = [0, 255, 128, 13, 10, 0];
        Microsoft.CodeAnalysis.ResourceDescription Resource(string logicalName, byte[] content) =>
            new(logicalName, () => new MemoryStream(content, writable: false), isPublic: true);
        var dll = Build.Compile("sections", [Program], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray(), dir: dir,
            resources: [Resource("il2native.section:my.payload", payload), Resource("il2native.section:il2native.version", [9])]);
        var absentInput = new CompileOptions
        {
            MainAssembly = Path.Combine(dir, "does-not-exist.dll"), Framework = fw, Assemblies = []
        };
        var incompatible = Il2NativeCompiler.Compile(absentInput, new Il2Native.Wasm.WasmTarget("invalid-host-abi"));
        c.True("the selected backend rejects incompatible configuration before the front end opens input",
            !incompatible.Success && incompatible.Diagnostics.Single().Id == "IL2N0005");
        var invalidMemory = Il2NativeCompiler.Compile(absentInput, new Il2Native.Wasm.WasmTarget(maxMemoryPages: 65537));
        c.True("the selected WASM writer owns physical memory limits and rejects invalid limits before import",
            !invalidMemory.Success && invalidMemory.Diagnostics.Single().Id == "IL2N0006");
        var wrongWidth = Il2NativeCompiler.Compile(absentInput,
            new WasmTarget(features: new(Memory64: WasmFeaturePolicy.Required)));
        c.True("the backend reports required memory64 against this wasm32 profile before import",
            !wrongWidth.Success && wrongWidth.Diagnostics.Single().Id == "IL2N0007" &&
            wrongWidth.Diagnostics.Single().Message.Contains("memory64"));
        var blank = new Il2Native.IL.Ir.LowModule { MemoryShared = false };
        var mutableInput = new Il2Native.IL.Ir.LowModule { RequiredMemoryBytes = 32 };
        var handedOff = mutableInput.ForEncoding();
        mutableInput.AddFunction("not in the published module", new([], []));
        mutableInput.Files.Add("not in the published source map");
        mutableInput.RequiredMemoryBytes = 64;
        c.True("later edits cannot change the published module's membership, source files or layout",
            handedOff.Functions.IsEmpty && handedOff.Files.IsEmpty && handedOff.RequiredMemoryBytes == 32);
        var required = new WasmTarget(features: new(Exceptions: WasmFeaturePolicy.Required, BulkMemory: WasmFeaturePolicy.Required));
        var unused = required.Compile(blank.ForEncoding(), new());
        c.True("unused required capabilities are a host contract, not invented operations",
            unused.Diagnostics.Count == 0 && FeatureText(Parse(unused.Bytes)) ==
                "host js\nwidth 32\nrequired exceptions,bulk-memory\nused \n");
        var forbidden = new WasmTarget(features: new(Threads: WasmFeaturePolicy.Forbidden));
        var shared = new Il2Native.IL.Ir.LowModule { MemoryShared = true };
        var blocked = forbidden.Compile(shared.ForEncoding(), new() { SourceMapUrl = "not-published" });
        c.True("the backend identifies a forbidden feature's witness and publishes nothing",
            blocked.Bytes.Length == 0 && blocked.SourceMap == null && blocked.Diagnostics.Single().Id == "IL2N0007" &&
            blocked.Diagnostics.Single().Message.Contains("shared memory import"));
        var permissible = forbidden.Compile(blank.ForEncoding(), new());
        c.True("a feature that is forbidden but absent does not block emission",
            permissible.Diagnostics.Count == 0 && FeatureText(Parse(permissible.Bytes)) ==
                "host js\nwidth 32\nrequired \nused \n");
        var result = Il2NativeCompiler.Compile(new CompileOptions { MainAssembly = dll, Framework = fw, Assemblies = [], Checked = EndToEnd.s_checked, SourceMapUrl = "sections.wasm.map" },
            new Il2Native.Wasm.WasmTarget(maxMemoryPages: 32768));
        if (!result.Success) { c.True("the program compiles: " + string.Join("; ", result.Diagnostics), false); return; }
        var wasm = result.Module;
        var mod = Parse(wasm);
        var contract = FeatureText(mod);
        c.True("the public artifact records resolved ABI and width, and actual emitted exception and bulk-memory use",
            contract.StartsWith("host js\nwidth 32\nrequired \nused ", StringComparison.Ordinal) &&
            contract.Split('\n')[3]["used ".Length..].Split(',').Contains("exceptions") &&
            contract.Split('\n')[3]["used ".Length..].Split(',').Contains("bulk-memory"));
        c.True("the writer applies its configured maximum to the binary import", mod.Memory is (256, 32768));
        var oversized = new Il2Native.Wasm.WasmTarget(maxMemoryPages: 256).Compile(
            new Il2Native.IL.Ir.LowModule { RequiredMemoryBytes = 256L * 65536 + 1 }.ForEncoding(),
            new Il2Native.IL.Ir.BackEndOptions { SourceMapUrl = "must-not-be-published" });
        c.True("the writer rejects a layout one byte above the maximum without publishing bytes",
            oversized.Bytes.Length == 0 && oversized.SourceMap == null && oversized.Files.Count == 0 &&
            oversized.Diagnostics.Single().Id == "IL2N0006" &&
            oversized.Diagnostics.Single().Message.Contains("257 memory pages"));
        c.True("an authored section preserves binary payload bytes",
            mod.Custom.TryGetValue("my.payload", out var bytes) && bytes.AsSpan().SequenceEqual(payload));
        c.True("the WASM writer reports a reserved section at its originating assembly",
            result.Diagnostics.Count(d => d.Id == "IL2N0002" && d.Severity == DiagnosticSeverity.Warning &&
                d.Assembly == "sections" && d.Message.Contains("il2native.section:il2native.version")) == 1);

        // the name section
        string? NameOf(string prefix) => mod.Names.Values.FirstOrDefault(n => n.StartsWith(prefix, StringComparison.Ordinal));
        c.Info("named: " + string.Join(" | ", mod.Names.Values.Where(n => n.StartsWith("P.")).Order(StringComparer.Ordinal)));
        c.True("the name section names Main by its frame name", NameOf("P.Main(") == "P.Main(String[] args)");
        // (Twice is small: the middle end may inline it, NoInlining or not; its frames then come from the inline section)
        c.True("the name section names Twice by its frame name, or Twice was inlined", NameOf("P.Twice(") is null or "P.Twice(Int32 x)");
        c.True("the name section names Label by its frame name", NameOf("P.Label(") == "P.Label(Int32 v)");

        // the source map: each mapped offset inside a program method's function is a line of that method
        var map = System.Text.Json.JsonDocument.Parse(result.SourceMap ?? "{}").RootElement;
        c.True("the source map is version 3", map.TryGetProperty("version", out var v) && v.GetInt32() == 3);
        var sources = map.TryGetProperty("sources", out var s) ? s.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
        int file = sources.FindIndex(x => x.EndsWith("sections0.cs"));
        c.True("the program's source file is among the map's sources", file >= 0);
        var segs = Mappings(map.TryGetProperty("mappings", out var m) ? m.GetString()! : "");
        var lines = Program.Split('\n');
        int Line(string marker) => Array.FindIndex(lines, l => l.Contains(marker)) + 1;
        var ranges = new Dictionary<string, (int From, int To)>
        {
            ["P.Twice("] = (Line("static int Twice"), Line("twice: second") + 1),
            ["P.Label("] = (Line("static string Label"), Line("label: second") + 1),
            ["P.Main("] = (Line("static void Main"), Line("main: second") + 1),
        };
        (int Index, int Start, int Size)? FunctionOf(string prefix) => mod.Functions.Where(f => mod.Names.TryGetValue(f.Index, out var nm) && nm.StartsWith(prefix, StringComparison.Ordinal)).Select(f => ((int, int, int)?)f).FirstOrDefault();
        // (the lines of a method inlined into a function are that function's too)
        var inlined = ranges.Where(r => FunctionOf(r.Key) == null).Select(r => r.Value).ToList();
        foreach (var (prefix, (from, to)) in ranges)
        {
            if (FunctionOf(prefix) is not { } fn) { if (prefix != "P.Twice(") c.True($"{prefix}: its function is in the code section", false); continue; }
            var inside = segs.Where(g => g.Offset >= fn.Start && g.Offset < fn.Start + fn.Size && g.File >= 0).ToList();
            bool Own(int line) => line >= from && line <= to || inlined.Any(r => line >= r.From && line <= r.To);
            var wrong = inside.Where(g => g.File != file || !Own(g.Line)).Select(g => $"{g.Offset:X}->{g.File}:{g.Line}").ToList();
            c.True($"{prefix}: {inside.Count} mapped offsets in its function, every one a line of the method or of one inlined into it ({from}-{to})" + (wrong.Count > 0 ? ": " + string.Join(", ", wrong) : ""), inside.Count > 0 && wrong.Count == 0);
        }
        foreach (var marker in new[] { "twice: first", "twice: second", "label: first", "label: second", "main: first", "main: second" })
            c.True($"the line of \"{marker}\" has code mapped to it", segs.Any(g => g.File == file && g.Line == Line(marker)));
        c.True("the sourceMappingURL section names the map", mod.Custom.TryGetValue("sourceMappingURL", out var url) && Encoding.UTF8.GetString(url) == "sections.wasm.map");

        // the version section, and the host's check of it
        var version = mod.Custom.TryGetValue("il2native.version", out var vb) ? Encoding.UTF8.GetString(vb) : "";
        c.True($"the version section records the compiler and ABI versions ({version.Replace("\n", "\\n")})",
            System.Text.RegularExpressions.Regex.IsMatch(version, @"^il2native \S+\nabi " + Il2Native.Wasm.WasmArtifactSections.AbiVersion + "\n$"));
        Directory.CreateDirectory(dir);
        var good = Path.Combine(dir, "sections.wasm");
        File.WriteAllBytes(good, wasm);
        var (code, output) = RunHost(good);
        c.True($"the host runs a module of its ABI (exit {code}: {output.Trim()})", code == 0 && output.Trim() == "big 15");
        // (the same module saying ABI 9: the digit changed in place, so the section keeps its length)
        var bad = (byte[])wasm.Clone();
        var at = IndexOf(bad, Encoding.UTF8.GetBytes("\nabi " + Il2Native.Wasm.WasmArtifactSections.AbiVersion + "\n"));
        if (at < 0 || Il2Native.Wasm.WasmArtifactSections.AbiVersion > 9) { c.True("the version section's ABI line is found", false); return; }
        bad[at + 5] = (byte)'9';
        var badFile = Path.Combine(dir, "sections_abi9.wasm");
        File.WriteAllBytes(badFile, bad);
        var (code2, output2) = RunHost(badFile);
        c.True($"rule broken (the module says ABI 9): the host refuses it (exit {code2})", code2 != 0 && output2.Contains("understands il2native ABI") && !output2.Contains("big 15"));
    }

    static string FeatureText(Module module) =>
        module.Custom.TryGetValue("il2native.features", out var data) ? Encoding.UTF8.GetString(data) : "";

    static (int Code, string Output) RunHost(string wasm)
    {
        var psi = new ProcessStartInfo("node", [Path.Combine(EndToEnd.RepoRoot, "host", "run.mjs"), wasm]) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000)) { p.Kill(); return (-1, "timed out"); }
        return (p.ExitCode, (o.Result + e.Result).Replace("\r\n", "\n"));
    }

    static int IndexOf(byte[] hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Length; i++)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    // ------------------------------------------------------------------ the module, read back

    sealed class Module
    {
        public readonly Dictionary<int, string> Names = [];
        public readonly List<(int Index, int Start, int Size)> Functions = [];
        public readonly Dictionary<string, byte[]> Custom = [];
        public (uint Minimum, uint? Maximum)? Memory;
    }

    static Module Parse(byte[] b)
    {
        var mod = new Module();
        int p = 8, imported = 0;
        uint U32(ref int at) { uint r = 0; int sh = 0; byte x; do { x = b[at++]; r |= (uint)(x & 0x7F) << sh; sh += 7; } while ((x & 0x80) != 0); return r; }
        string Name(ref int at) { int n = (int)U32(ref at); var s = Encoding.UTF8.GetString(b, at, n); at += n; return s; }
        while (p < b.Length)
        {
            byte id = b[p++];
            int size = (int)U32(ref p);
            int start = p, end = p + size;
            switch (id)
            {
                case 0:
                {
                    var name = Name(ref p);
                    if (name == "name")
                        while (p < end)
                        {
                            byte sub = b[p++];
                            int sz = (int)U32(ref p), subEnd = p + sz;
                            if (sub == 1) { int n = (int)U32(ref p); for (int i = 0; i < n; i++) { int ix = (int)U32(ref p); mod.Names[ix] = Name(ref p); } }
                            p = subEnd;
                        }
                    else mod.Custom[name] = b[p..end];
                    break;
                }
                case 2:
                {
                    int n = (int)U32(ref p);
                    for (int i = 0; i < n; i++)
                    {
                        Name(ref p); Name(ref p);
                        byte kind = b[p++];
                        switch (kind)
                        {
                            case 0: U32(ref p); imported++; break;                                        // function: type index
                            case 1: p++; { byte fl = b[p++]; U32(ref p); if ((fl & 1) != 0) U32(ref p); } break; // table
                            case 2:
                            {
                                byte fl = b[p++];
                                uint minimum = U32(ref p);
                                mod.Memory = (minimum, (fl & 1) != 0 ? U32(ref p) : null);
                                break;
                            }
                            case 3: p += 2; break;                                                             // global
                            case 4: p++; U32(ref p); break;                                                    // tag
                        }
                    }
                    break;
                }
                case 10:
                {
                    int n = (int)U32(ref p);
                    for (int i = 0; i < n; i++)
                    {
                        int fs = (int)U32(ref p);
                        mod.Functions.Add((imported + i, p, fs));
                        p += fs;
                    }
                    break;
                }
            }
            p = end;
        }
        return mod;
    }

    /// <summary>Source Map v3's one line of segments, decoded: (generated column = module offset, source, line from 1).</summary>
    static List<(int Offset, int File, int Line)> Mappings(string mappings)
    {
        const string B64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var r = new List<(int, int, int)>();
        int off = 0, file = 0, line = 0;
        foreach (var seg in mappings.Split(','))
        {
            if (seg.Length == 0) continue;
            var vals = new List<int>();
            int i = 0;
            while (i < seg.Length)
            {
                int v = 0, sh = 0, d;
                do { d = B64.IndexOf(seg[i++]); v |= (d & 31) << sh; sh += 5; } while ((d & 32) != 0);
                vals.Add((v & 1) != 0 ? -(v >> 1) : v >> 1);
            }
            off += vals[0];
            if (vals.Count >= 3) { file += vals[1]; line += vals[2]; r.Add((off, file, line + 1)); }
            else r.Add((off, -1, 0));
        }
        return r;
    }
}
