#nullable enable
using System.Text;
using Il2Native.IL.Ir;

namespace Il2Native.Wasm;

/// <summary>The module's debug information (SPEC 4.2), from the low module's source files, positions and inlined
/// calls and from where the encoder put each instruction:
/// - il2native.frames: which functions are frames a trace shows (those that can be on the stack when one is taken),
///   the library's frame names, and the functions that lend their lines to the stub that called them;
/// - il2native.lines: code offset to file and line;
/// - il2native.inline: for a call or a throw in inlined code, the frames a trace shows there besides the function's own;
/// - the source map (Source Map v3, columns are byte offsets in the module).
/// The host reads the sections when a trace is taken (host/engine.mjs).</summary>
internal static class WasmDebugSections
{
    /// <summary>The functions that can be on the stack when a trace is taken: those that call the host's capture_stack
    /// or stack_depth, and their callers at any depth (through the table: every function that calls indirectly).</summary>
    static HashSet<WasmFunction> FramesSeenByTraces(List<WasmFunction> fns)
    {
        var callers = new Dictionary<WasmFunction, List<WasmFunction>>();
        var indirect = new List<WasmFunction>();
        var inTable = new HashSet<WasmFunction>();
        var targets = new List<WasmFunction>();
        foreach (var f in fns)
            foreach (var ins in f.Body)
            {
                if (ins.Op == Op.CallIndirect) indirect.Add(f);
                else if (ins.Op == Op.Call && ins.Ref is WasmFunction g)
                {
                    if (!callers.TryGetValue(g, out var l)) callers[g] = l = [];
                    l.Add(f);
                    if (g.IsImport && (g.Name.Contains("CaptureStack") || g.Name.Contains("StackDepth"))) targets.Add(f);
                }
                else if (ins.Op == Op.I32Const && ins.Ref is WasmFunction t) inTable.Add(t);
            }
        foreach (var f in fns) if (f.TableRoot) inTable.Add(f);
        var seen = new HashSet<WasmFunction>();
        var work = new Stack<WasmFunction>();
        void Mark(WasmFunction f)
        {
            if (!seen.Add(f)) return;
            work.Push(f);
            if (inTable.Contains(f) && indirect.Count > 0) { var cs = indirect.ToList(); indirect.Clear(); foreach (var c in cs) Mark(c); }
        }
        foreach (var t in targets) Mark(t);
        while (work.Count > 0)
            if (callers.TryGetValue(work.Pop(), out var cs)) foreach (var c in cs) Mark(c);
        return seen;
    }

    static readonly bool s_noLibraryLineFix = System.Environment.GetEnvironmentVariable("IL2NATIVE_NO_INLINED_LIBRARY_LINES_FIX") == "1";

    static string JsonQuote(string s) => "\"" + System.Text.Json.JsonEncodedText.Encode(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s))).ToString() + "\"";

    static string BuildSourceMap(List<(int off, int file, int line)> entries, IReadOnlyList<string> files)
    {
        const string B64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var sb = new StringBuilder();
        void Vlq(int v)
        {
            uint x = v < 0 ? ((uint)(-v) << 1) | 1 : (uint)v << 1;
            do { uint d = x & 31; x >>= 5; if (x != 0) d |= 32; sb.Append(B64[(int)d]); } while (x != 0);
        }
        int lastOff = 0, lastFile = 0, lastLine = 0;
        bool first = true;
        foreach (var (off, file, line) in entries)
        {
            if (!first) sb.Append(',');
            first = false;
            Vlq(off - lastOff); lastOff = off;
            if (file < 0) continue; // (code without a line from here: a segment with no source)
            Vlq(file - lastFile); lastFile = file;
            Vlq(line - 1 - lastLine); lastLine = line - 1;
            Vlq(0);
        }
        var json = new StringBuilder("{\"version\":3,\"sources\":[");
        for (int i = 0; i < files.Count; i++) { if (i > 0) json.Append(','); json.Append(JsonQuote(files[i].Replace('\\', '/'))); }
        json.Append("],\"names\":[],\"mappings\":\"").Append(sb).Append("\"}");
        return json.ToString();
    }

    /// <summary>The encoded module with the lines, frames and inline sections after it, and its source map.</summary>
    public static byte[] With(WasmModule.Encoded enc, LowModuleView low, WasmModule w, out string sourceMap)
    {
        IReadOnlyList<string> files = low.Files;
        var positions = low.Positions;
        var fr = new Writer();
        int nfn = enc.FunctionOrder.Count == 0 ? 0 : enc.FunctionOrder.Max(f => f.Index) + 1;
        fr.U32(nfn);
        var bits = new byte[(nfn + 7) / 8];
        var onStack = FramesSeenByTraces(enc.FunctionOrder);
        foreach (var f in enc.FunctionOrder) if (f.FrameName != null && onStack.Contains(f)) bits[f.Index >> 3] |= (byte)(1 << (f.Index & 7));
        fr.Bytes(bits);
        var strings = new List<string>();
        var stringIndex = new Dictionary<string, int>();
        int Str(string s) { if (!stringIndex.TryGetValue(s, out int i)) { i = strings.Count; strings.Add(s); stringIndex[s] = i; } return i; }
        var framesW = new Writer();
        var libFrames = enc.FunctionOrder.Where(f => f.FrameName != null && !f.ProgramCode && onStack.Contains(f)).ToList();
        framesW.U32(libFrames.Count);
        foreach (var f in libFrames)
        {
            framesW.U32(f.Index);
            var name = f.FrameName!;
            int paren = name.IndexOf('(');
            int gen = name.IndexOf('[');
            int head = paren < 0 ? -1 : name.LastIndexOf('.', gen >= 0 && gen < paren ? gen : paren - 1);
            if (paren < 0 || head < 0 || !name.EndsWith(')')) { framesW.U32(0); framesW.U32(Str(name)); continue; }
            var ps = name[(paren + 1)..^1];
            var parts = ps.Length == 0 ? [] : ps.Split(", ");
            if (parts.Any(p => p.LastIndexOf(' ') <= 0)) { framesW.U32(0); framesW.U32(Str(name)); continue; }
            framesW.U32(parts.Length + 1);
            framesW.U32(Str(name[..head])); framesW.U32(Str(name[(head + 1)..paren]));
            foreach (var p in parts) { int sp = p.LastIndexOf(' '); framesW.U32(Str(p[..sp])); framesW.U32(Str(p[(sp + 1)..])); }
        }
        fr.U32(strings.Count); foreach (var s in strings) fr.Name(s);
        fr.Bytes(framesW.ToArray());
        var lenders = enc.FunctionOrder.Where(f => f.LendsLines).Select(f => f.Index).Order().ToList();
        if (lenders.Count > 0) { fr.U32(lenders.Count); int last = 0; foreach (var i in lenders) { fr.U32(i - last); last = i; } }
        // lines: (offset delta, line delta << 1 | file changes, the file when it changes); a position of none (-1
        // as the file count) where the program's code gives way to code without lines
        var entries = new List<(int off, int file, int line)>();
        foreach (var l in enc.Lines.OrderBy(l => l.Offset))
        {
            if (l.Pos < 0 || l.Pos >= positions.Length) { if (entries.Count > 0 && entries[^1].file != -1) entries.Add((l.Offset, -1, 0)); continue; }
            var p = positions[l.Pos];
            if (entries.Count > 0 && entries[^1].file == p.File && entries[^1].line == p.Line) continue;
            entries.Add((l.Offset, p.File, p.Line));
        }
        // (a call or a throw whose innermost frame is library code inlined into program code has no line of its own: the library
        // has none, and the offset would otherwise read the program's line around it, so a trace showed "List`1.get_Item(Int32
        // index) in Program.cs:line 8". A position of none at that offset, the program's back after it. IL2NATIVE_NO_INLINED_LIBRARY_LINES_FIX=1: not)
        if (!s_noLibraryLineFix && enc.Inlines.Count > 0)
        {
            var none = new SortedSet<int>();
            foreach (var x in enc.Inlines) if (x.Scope > 0 && x.Scope < w.InlineScopes.Count && !w.InlineScopes[x.Scope].fn.ProgramCode) none.Add(x.Offset);
            if (none.Count > 0)
            {
                var merged = new List<(int off, int file, int line)>(entries.Count + 2 * none.Count);
                int k = 0;
                (int off, int file, int line) cur = (0, -1, 0);
                foreach (int off in none)
                {
                    while (k < entries.Count && entries[k].off <= off) { cur = entries[k]; merged.Add(entries[k]); k++; }
                    if (cur.file < 0) continue;
                    if (merged.Count > 0 && merged[^1].off == off) merged[^1] = (off, -1, 0); else merged.Add((off, -1, 0));
                    // (the program's place again after it, unless the next byte starts a place of its own or is another such offset)
                    if (!(k < entries.Count && entries[k].off == off + 1) && !none.Contains(off + 1)) merged.Add((off + 1, cur.file, cur.line));
                }
                while (k < entries.Count) merged.Add(entries[k++]);
                entries = merged;
            }
        }
        sourceMap = BuildSourceMap(entries, files);
        var lt = new Writer();
        lt.U32(files.Count); foreach (var f in files) lt.Name(f);
        lt.U32(entries.Count);
        int lastOff = 0, lastFile = -1, lastLine = 0;
        foreach (var (off, file, line) in entries)
        {
            lt.U32(off - lastOff);
            bool fileChanges = file != lastFile;
            lt.S32(((line - lastLine) << 1) | (fileChanges ? 1 : 0));
            if (fileChanges) lt.U32(file < 0 ? files.Count : file);
            lastOff = off; lastFile = file; lastLine = line;
        }
        var o = new Writer();
        o.Bytes(enc.Bytes);
        var sec = new Writer(); sec.Name("il2native.lines"); sec.Bytes(lt.ToArray());
        o.Byte(0); o.U32(sec.Length); o.Bytes(sec.ToArray());
        var frRaw = fr.ToArray();
        var frPacked = DataCompression.Compress(frRaw);
        var fsec = new Writer(); fsec.Name("il2native.frames");
        if (frPacked.Length + 8 < frRaw.Length) { fsec.Byte(1); fsec.U32(frRaw.Length); fsec.Bytes(frPacked); }
        else { fsec.Byte(0); fsec.Bytes(frRaw); }
        o.Byte(0); o.U32(fsec.Length); o.Bytes(fsec.ToArray());
        // inlined calls: for a call or a throw in inlined code, the frames a trace shows there besides the function's
        // own (names; the files; the scopes: parent + 1 or 0, name, file + 1 or 0, line of the call; then (offset
        // delta, scope + 1) in offset order). The scopes are the encoder's: the low module's, and those its inliner made.
        if (enc.Inlines.Count > 0)
        {
            var scopeIds = new Dictionary<int, int>();
            var rows = new List<(int parent, int name, int file, int line)>();
            var inNames = new List<string>(); var inNameIx = new Dictionary<string, int>();
            int ScopeId(int s)
            {
                if (s == 0) return -1;
                if (scopeIds.TryGetValue(s, out int id)) return id;
                var (parent, fn, pos) = w.InlineScopes[s];
                int pid = ScopeId(parent);
                string nm = fn.FrameName ?? fn.Name;
                if (!inNameIx.TryGetValue(nm, out int ni)) { ni = inNames.Count; inNames.Add(nm); inNameIx[nm] = ni; }
                int fi = -1, line = 0;
                if (pos >= 0 && pos < positions.Length) { fi = positions[pos].File; line = positions[pos].Line; }
                rows.Add((pid, ni, fi, line));
                return scopeIds[s] = rows.Count - 1;
            }
            var ents = enc.Inlines.OrderBy(x => x.Offset).Select(x => (x.Offset, id: ScopeId(x.Scope))).ToList();
            var iw = new Writer();
            iw.U32(inNames.Count); foreach (var s in inNames) iw.Name(s);
            iw.U32(files.Count); foreach (var s in files) iw.Name(s);
            iw.U32(rows.Count);
            foreach (var (parent, name, file, line) in rows) { iw.U32(parent + 1); iw.U32(name); iw.U32(file + 1); iw.U32(line); }
            iw.U32(ents.Count);
            int lastAt = 0;
            foreach (var (off, id) in ents) { iw.U32(off - lastAt); iw.U32(id + 1); lastAt = off; }
            var iRaw = iw.ToArray();
            var iPacked = DataCompression.Compress(iRaw);
            var isec = new Writer(); isec.Name("il2native.inline");
            if (iPacked.Length + 8 < iRaw.Length) { isec.Byte(1); isec.U32(iRaw.Length); isec.Bytes(iPacked); }
            else { isec.Byte(0); isec.Bytes(iRaw); }
            o.Byte(0); o.U32(isec.Length); o.Bytes(isec.ToArray());
        }
        return o.ToArray();
    }
}
