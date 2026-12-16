#nullable enable
// M4 PROBE (throwaway branch m4-probe): per-job census and normalised body hashes. IL2NATIVE_M4=<dir>.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

public sealed partial class IlCompiler
{
    internal static readonly string? M4Dir = Environment.GetEnvironmentVariable("IL2NATIVE_M4") is { Length: > 0 } d ? d : null;
    /// <summary>Levels: 0 exact (with positions), 1 no positions, 2 type args positional, 3 + constants masked, 4 + all types canonical
    /// (calls by (def, canonical inst)), 5 + shape only (types "T", calls by method name only, no inline frames).</summary>
    internal const int M4L = 6;
    internal sealed class M4Rec
    {
        public readonly ulong[] H = new ulong[3 * M4L];
        public int IlSize = -1, HNodes, HBlocks, HInl, LNodes, LBlocks, LCalls, LScopes, LRc, PNodes, PBlocks, PCalls, PRc;
        public long Shape, Plan, Code, Import;
        public string Status = "";
        public string? Kind;
    }
    internal M4Rec?[]? _m4;
    static HashSet<int>? s_m4Text;
    internal readonly ConcurrentDictionary<object, (string Table, object Key)> _m4Keys = new(ReferenceEqualityComparer.Instance);
    static readonly ConcurrentDictionary<string, string> s_m4Known = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, string> s_m4KnownOwner = new(StringComparer.Ordinal);
    static void M4Know(TypeDesc t) { var k = t.ToString()!; if (s_m4Known.TryAdd(k, M4Canon(t))) s_m4KnownOwner.TryAdd(k, t is InstantiatedType it ? it.GetTypeDefinition().ToString() + "<" + string.Join(",", M4Ts(it.Instantiation).Select(M4Canon)) + ">" : k); }
    readonly ConcurrentDictionary<(object, int), string> _m4Sym = new();
    static readonly ConditionalWeakTable<object, object> s_m4Ids = new();
    static int s_m4NextId;

    static string M4Id(object o) => "#" + s_m4Ids.GetValue(o, _ => System.Threading.Interlocked.Increment(ref s_m4NextId));

    internal void M4Start(int count)
    {
        if (M4Dir == null) return;
        _m4 = new M4Rec?[count];
        var tf = System.IO.Path.Combine(M4Dir, "text-slots.txt");
        if (System.IO.File.Exists(tf)) s_m4Text = new HashSet<int>(System.IO.File.ReadAllLines(tf).Where(l => l.Length > 0).Select(int.Parse));
    }

    internal M4Rec? M4Of(LowFunction f) => _m4 != null && f.JobSlot >= 0 && f.JobSlot < _m4.Length ? (_m4[f.JobSlot] ??= new M4Rec()) : null;

    /// <summary>In a job: the specialised high body before the job's passes.</summary>
    internal void M4High(MethodDesc m, LowFunction f, Il2Native.IL.Memory.ImportedMethod u)
    {
        if (M4Of(f) is not { } r || u.Flat is not { } b) return;
        try { r.IlSize = u.Il?.GetILBytes().Length ?? -1; } catch { }
        var ctx = M4Ctx(m);
        for (int l = 0; l < M4L; l++) r.H[l] = M4Hash(b, l, ctx, true, null);
        r.HNodes = b.NodeCount; r.HBlocks = b.Blocks.Count;
        int inl = 0; foreach (var blk in b.Blocks) foreach (var n in blk.Code) if (n.Inl != null) inl++;
        r.HInl = inl;
        if (s_m4Text != null && s_m4Text.Contains(f.JobSlot)) M4Text(b, f.JobSlot, "a", ctx, true);
    }

    internal void M4Join(LowJob j)
    {
        if (_m4 == null) return;
        foreach (var (k, st) in j.Stands) if (j.Real.TryGetValue(st, out var real)) _m4Keys.TryAdd(real, ("stand", k));
    }

    void M4Tables()
    {
        foreach (var t in _types.ToList()) M4Know(t);
        foreach (var fi in typeof(IlCompiler).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
        {
            if (fi.Name.StartsWith("_m4")) continue;
            object? v;
            try { v = fi.GetValue(this); } catch { continue; }
            if (v is not IDictionary d) continue;
            try
            {
                foreach (DictionaryEntry e in d)
                    if (e.Value is { } val && val is not string && !val.GetType().IsValueType && (val is LowFunction || val is IAddress || val.GetType().Name.StartsWith("Low")))
                        _m4Keys.TryAdd(val, (fi.Name, e.Key));
            }
            catch { }
        }
    }

    sealed class M4Ctx0
    {
        public TypeDesc[] Args = [];
        public (string S, string P)[] Names = [];
        public readonly Dictionary<(object, int), string> Cache = new();
    }

    M4Ctx0 M4Ctx(MethodDesc m)
    {
        var args = new List<TypeDesc>();
        foreach (var t in m.OwningType.Instantiation) args.Add(t);
        foreach (var t in m.Instantiation) args.Add(t);
        var c = new M4Ctx0 { Args = args.ToArray() };
        c.Names = args.Select((t, i) => (t.ToString()!, "!" + i)).OrderByDescending(x => x.Item1.Length).ToArray();
        return c;
    }

    static List<TypeDesc> M4Ts(Instantiation inst) { var l = new List<TypeDesc>(); foreach (var t in inst) l.Add(t); return l; }

    internal static string M4Canon(TypeDesc t) => t switch
    {
        ArrayType => "__Canon",
        ByRefType br => M4Canon(br.ParameterType) + "&",
        PointerType p => M4Canon(p.ParameterType) + "*",
        _ when !t.IsValueType && !t.IsPointer && !t.IsFunctionPointer && !t.IsGenericParameter && !t.IsByRef => "__Canon",
        InstantiatedType it => it.GetTypeDefinition().ToString() + "<" + string.Join(",", M4Ts(it.Instantiation).Select(M4Canon)) + ">",
        _ => t.ToString()!,
    };

    /// <summary>The canonical class key of a method: its definition and its instantiation's canonical form.</summary>
    internal static string M4ClassKey(MethodDesc m)
    {
        var def = m.GetTypicalMethodDefinition();
        var sb = new StringBuilder(def.ToString());
        sb.Append(" |");
        foreach (var t in m.OwningType.Instantiation) sb.Append(' ').Append(M4Canon(t));
        sb.Append(" |");
        foreach (var t in m.Instantiation) sb.Append(' ').Append(M4Canon(t));
        return sb.ToString();
    }

    string M4Type(TypeDesc t, int l, M4Ctx0 c)
    {
        if (l <= 1) { M4Know(t); return t.ToString()!; }
        if (l == 5) return "T";
        if (l >= 4) return M4Canon(t);
        for (int i = 0; i < c.Args.Length; i++) if (c.Args[i] == t) return "!" + i;
        return t switch
        {
            InstantiatedType it => it.GetTypeDefinition().ToString() + "<" + string.Join(",", M4Ts(it.Instantiation).Select(x => M4Type(x, l, c))) + ">",
            ArrayType at => M4Type(at.ElementType, l, c) + "[" + at.Rank + "]",
            ByRefType br => M4Type(br.ParameterType, l, c) + "&",
            PointerType p => M4Type(p.ParameterType, l, c) + "*",
            _ => t.ToString()!,
        };
    }

    string M4Method(MethodDesc m, int l, M4Ctx0 c)
    {
        if (l <= 1) return m.ToString()!;
        if (l == 5) return "M:" + m.GetName();
        var def = m.GetTypicalMethodDefinition().ToString()!;
        var sb = new StringBuilder(def).Append('{');
        foreach (var t in m.OwningType.Instantiation) sb.Append(M4Type(t, l, c)).Append(',');
        sb.Append('|');
        foreach (var t in m.Instantiation) sb.Append(M4Type(t, l, c)).Append(',');
        return sb.Append('}').ToString();
    }

    string M4Name(string s, int l, M4Ctx0 c)
    {
        if (l <= 1) return s;
        if (l == 2 || l == 3) { foreach (var (a, p) in c.Names) if (a.Length > 0) s = s.Replace(a, p, StringComparison.Ordinal); return s; }
        if (l == 4) return M4CanonName(s);
        // (5: generic arguments dropped)
        var sb = new StringBuilder(); int depth = 0;
        foreach (char ch in s) { if (ch == '<') depth++; else if (ch == '>') { if (depth > 0) depth--; } else if (depth == 0) sb.Append(ch); }
        return sb.ToString();
    }

    static readonly ConcurrentDictionary<string, string> s_m4CanonNames = new(StringComparer.Ordinal);
    static string M4CanonName(string s) => s_m4CanonNames.GetOrAdd(s, static s =>
    {
        var look = s_m4Known.GetAlternateLookup<ReadOnlySpan<char>>(); var lookOwner = s_m4KnownOwner.GetAlternateLookup<ReadOnlySpan<char>>();
        var sb = new StringBuilder();
        int i = 0;
        while (i < s.Length)
        {
            bool start = i == 0 || " <,(&*|".IndexOf(s[i - 1]) >= 0;
            if (start)
            {
                int found = -1; string? rep = null;
                for (int j = s.Length; j > i; j--)
                {
                    if (j < s.Length && " ,>)]&*[(:.|".IndexOf(s[j]) < 0) continue;
                    if (look.TryGetValue(s.AsSpan(i, j - i), out var r)) { found = j; rep = j < s.Length && s[j] == '.' && lookOwner.TryGetValue(s.AsSpan(i, j - i), out var ro) ? ro : r; break; }
                }
                if (found > 0) { sb.Append(rep); i = found; continue; }
            }
            sb.Append(s[i]); i++;
        }
        // (a method's parameter list dropped: the method is named by its owner and name)
        var o = new StringBuilder(); int depth = 0;
        for (int k = 0; k < sb.Length; k++)
        {
            char ch = sb[k];
            if (ch == '(' && k > 0 && (char.IsLetterOrDigit(sb[k - 1]) || sb[k - 1] is '_' or '>' or '`')) { depth++; o.Append("(..)"); continue; }
            if (depth > 0) { if (ch == '(') depth++; else if (ch == ')') depth--; continue; }
            o.Append(ch);
        }
        return o.ToString();
    });

    string M4Key(object? k, int l, M4Ctx0 c) => k switch
    {
        null => "null",
        TypeDesc t => M4Type(t, l, c),
        MethodDesc m => M4Method(m, l, c),
        FieldDesc fd => M4Type(fd.OwningType, l, c) + "::" + fd.GetName(),
        string s => M4Name(s, l, c),
        Il2Native.IL.Memory.Variant v => v.Suffix,
        ITuple tu => "(" + string.Join(",", Enumerable.Range(0, tu.Length).Select(i => M4Key(tu[i], l, c))) + ")",
        LowFunction lf => M4Fn(lf, l, c),
        _ when k.GetType().IsPrimitive || k.GetType().IsEnum => k.ToString()!,
        _ => k.GetType().Name,
    };

    string M4Fn(LowFunction f, int l, M4Ctx0 c)
    {
        if (f.JobSlot >= 0 && f.JobSlot < _jobs.Count)
        {
            var (m, _) = _jobs[f.JobSlot];
            return "J:" + M4Method(m, l, c) + (f.Variant is Il2Native.IL.Memory.Variant v ? (l == 5 ? "" : v.Suffix) : "");
        }
        if (l <= 1) return "F:" + f.Name;
        if (_m4Keys.TryGetValue(f, out var key)) return "K:" + key.Table + ":" + M4Key(key.Key, l, c);
        return "N:" + M4Name(f.Name, l, c);
    }

    string M4Sym(object? x, int l, M4Ctx0 c)
    {
        if (x == null) return "";
        if (c.Cache.TryGetValue((x, l), out var s)) return s;
        s = x switch
        {
            TypeDesc t => "t:" + M4Type(t, l, c),
            MethodDesc m => "m:" + M4Method(m, l, c),
            FieldDesc fd => "f:" + M4Type(fd.OwningType, l, c) + "::" + fd.GetName(),
            string str => "s:" + str,
            LowFunction lf => M4Fn(lf, l, c),
            TypeIdRef tr => "tid:" + (tr.Id >= 0 && tr.Id < _types.Count ? M4Type(_types[tr.Id], l, c) : tr.Id.ToString()),
            InlineFrame fr => l == 5 ? "inl" : "inl:" + M4Method(fr.Method, l, c) + (l <= 0 ? "@" + fr.CallILOffset : "") + (fr.Parent != null ? "<" + M4Sym(fr.Parent, l, c) : ""),
            int[] ia => "ia:" + (l >= 3 ? ia.Length.ToString() : string.Join(",", ia)),
            _ => M4Other(x, l, c),
        };
        c.Cache[(x, l)] = s;
        return s;
    }

    string M4Other(object x, int l, M4Ctx0 c)
    {
        if (l >= 2 && _m4Keys.TryGetValue(x, out var key)) return "K:" + key.Table + ":" + (l == 5 ? "" : M4Key(key.Key, l, c));
        if (x.GetType().IsPrimitive || x.GetType().IsEnum) return x.ToString()!;
        var name = x.GetType().GetField("Name")?.GetValue(x) as string ?? x.GetType().GetProperty("Name")?.GetValue(x) as string;
        if (l <= 1) return x.GetType().Name + (name != null ? ":" + name : "") + M4Id(x);
        if (name != null) return x.GetType().Name + ":" + M4Name(name, l, c);
        return x.GetType().Name + (l >= 4 ? "" : M4Id(x));
    }

    static bool M4MemOp(LOp op) => op >= LOp.I32Load && op <= LOp.I32AtomicRmw16CmpxchgU;

    /// <summary>A body's hash at a level (high: the import's stage; low otherwise). sb: the text, when wanted.</summary>
    ulong M4Hash(FBody b, int l, M4Ctx0 c, bool high, StringBuilder? sb)
    {
        ulong h = 14695981039346656037UL;
        void Tok(string s)
        {
            foreach (char ch in s) { h ^= ch; h *= 1099511628211UL; }
            h ^= 0x1F; h *= 1099511628211UL;
            sb?.Append(s).Append(' ');
        }
        void TokI(long v) => Tok(v.ToString());
        var place = new Dictionary<int, int>();
        var bix = new Dictionary<int, int>();
        int k = 0;
        foreach (var a in b.Args) place[a.Ix] = k++;
        for (int i = 0; i < b.Blocks.Count; i++) bix[b.Blocks[i].Ix] = i;
        foreach (var blk in b.Blocks) { foreach (var n in blk.Phis) place[n.Ix] = k++; foreach (var n in blk.Code) place[n.Ix] = k++; }
        var rix = new Dictionary<int, int>();
        for (int i = 0; i < b.Regions.Count; i++) rix[b.Regions[i].Ix] = i;
        Tok("args"); TokI(b.Args.Count);
        Tok("vars"); TokI(b.Vars.Count);
        for (int i = 0; i < b.Vars.Count; i++)
        {
            var v = b.Vars[i];
            Tok(v.Kind.ToString());
            if (high) { object? vt = null; try { vt = v.Type; } catch { } Tok(M4Sym(vt, l, c)); }
        }
        sb?.Append('\n');
        foreach (var r in b.Regions)
        {
            Tok("region"); Tok(r.Kind.ToString()); TokI(r.Parent.IsNull ? -1 : rix.GetValueOrDefault(r.Parent.Ix, -2)); TokI(r.Try.IsNull ? -1 : rix.GetValueOrDefault(r.Try.Ix, -2));
            if (high) { object? ct = null; try { ct = r.CatchType; } catch { } Tok(M4Sym(ct, l, c)); }
            else { object? tg = null; try { tg = r.Tag; } catch { } Tok(tg == null ? "" : tg.GetType().Name + (l <= 3 ? tg.ToString() : "")); }
            sb?.Append('\n');
        }
        foreach (var blk in b.Blocks)
        {
            Tok("B" + bix[blk.Ix]); TokI(blk.Region.IsNull ? -1 : rix.GetValueOrDefault(blk.Region.Ix, -2));
            Tok("->"); foreach (var s in blk.Succs) TokI(bix.GetValueOrDefault(s.Ix, -1));
            sb?.Append('\n');
            foreach (var n in blk.Phis) Node(n);
            foreach (var n in blk.Code) Node(n);
        }
        return h;

        void Node(FNode n)
        {
            sb?.Append("  ");
            Tok((high ? "" : "") + (n.Op == Opc.Lo ? n.L.ToString() : n.Op.ToString()));
            Tok(n.Kind.ToString()); TokI(n.Sub);
            if (n.Ovf || n.Unsigned || n.Volatile) Tok((n.Ovf ? "o" : "") + (n.Unsigned ? "u" : "") + (n.Volatile ? "v" : ""));
            object? x = n.X;
            bool isConst = n.Op == Opc.Const;
            bool mem = !high && n.Op == Opc.Lo && M4MemOp(n.L);
            if (l <= 1 || x == null)
            {
                if (l >= 3 && (isConst || mem)) Tok("#"); else if (l >= 2 && x != null) { } else TokI(n.I);
                if (l >= 3 && isConst) { } else if (n.D != 0) Tok(BitConverter.DoubleToInt64Bits(n.D).ToString());
            }
            if (x != null) Tok(M4Sym(x, l, c));
            if (high)
            {
                TypeDesc? t = null; try { t = n.Type; } catch { }
                if (t != null) Tok(M4Sym(t, l, c));
                InlineFrame? fr = null; try { fr = n.Inl; } catch { }
                if (fr != null && l < 5) Tok(M4Sym(fr, l, c));
                if (l == 0) TokI(n.ILOffset);
            }
            else if (l == 0) { TokI(n.Pos); TokI(n.Scope); }
            Tok("(");
            foreach (var a in n.A) TokI(a.IsNull ? -1 : place.GetValueOrDefault(a.Ix, -2));
            Tok(")");
            sb?.Append('\n');
        }
    }

    void M4Text(FBody b, int slot, string stage, M4Ctx0 c, bool high)
    {
        if (M4Dir == null) return;
        var dir = System.IO.Path.Combine(M4Dir, "text");
        System.IO.Directory.CreateDirectory(dir);
        foreach (int l in new[] { 1, 4, 5 })
        {
            var sb = new StringBuilder();
            M4Hash(b, l, c, high, sb);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, $"{slot}.{stage}.L{l}.txt"), sb.ToString());
        }
    }

    static (int Nodes, int Blocks, int Calls, int Scopes, int Rc) M4Feat(FBody b)
    {
        int nodes = 0, calls = 0, rc = 0; var scopes = new HashSet<int>();
        foreach (var blk in b.Blocks)
            foreach (var n in blk.Code)
            {
                nodes++;
                if (n.Scope != 0) scopes.Add(n.Scope);
                if (n.X is LowFunction lf && n.Op != Opc.Const)
                {
                    calls++;
                    var nm = lf.Name;
                    if (nm.Contains("etain", StringComparison.Ordinal) || nm.Contains("elease", StringComparison.Ordinal) || nm.Contains("estroy", StringComparison.Ordinal)) rc++;
                }
            }
        return (nodes, b.Blocks.Count, calls, scopes.Count, rc);
    }

    /// <summary>After the join: the low bodies of the jobs that ran.</summary>
    internal void M4Low(LowJob?[] jobs)
    {
        if (_m4 == null) return;
        M4Tables();
        System.Threading.Tasks.Parallel.For(0, jobs.Length, i =>
        {
            if (jobs[i] is not { } j || j.F.Body is not { } b) return;
            var r = _m4[i] ??= new M4Rec();
            var c = M4Ctx(j.M);
            for (int l = 0; l < M4L; l++) r.H[M4L + l] = M4Hash(b, l, c, false, null);
            (r.LNodes, r.LBlocks, r.LCalls, r.LScopes, r.LRc) = M4Feat(b);
            if (s_m4Text != null && s_m4Text.Contains(i)) M4Text(b, i, "b", c, false);
        });
    }

    /// <summary>After the low passes: each slot's function's state and its body's hashes; the TSV written.</summary>
    internal void M4Passes()
    {
        if (_m4 == null || M4Dir == null) return;
        M4Tables();
        var live = Module.Reachable();
        var index = new Dictionary<LowFunction, int>();
        for (int i = 0; i < Module.Functions.Count; i++) index[Module.Functions[i]] = i;
        System.Threading.Tasks.Parallel.For(0, _jobs.Count, i =>
        {
            var r = _m4[i]; if (r == null) return;
            var (m, f) = _jobs[i];
            string st = f.ForwardTo is { } to ? "fwd:" + (to.JobSlot >= 0 ? to.JobSlot.ToString() : "x") : f.Dead ? "dead" : index.TryGetValue(f, out int k) && !live[k] ? "unreached" : "live";
            r.Status = st;
            if (st == "live" && f.Body is { } b)
            {
                var c = M4Ctx(m);
                for (int l = 0; l < M4L; l++) r.H[2 * M4L + l] = M4Hash(b, l, c, false, null);
                (r.PNodes, r.PBlocks, r.PCalls, _, r.PRc) = M4Feat(b);
                if (s_m4Text != null && s_m4Text.Contains(i)) M4Text(b, i, "c", c, false);
            }
        });
        var sb = new StringBuilder();
        sb.Append("slot\tvariant\tmethod\tdef\tclasskey\towner\tminst\tns\til\thnodes\thblocks\thinl\tlnodes\tlblocks\tlcalls\tlscopes\tlrc\tpnodes\tpblocks\tpcalls\tprc\tstatus\tticks\tshape\tplan\tcode\tlowerticks");
        for (int s = 0; s < 3; s++) for (int l = 0; l < M4L; l++) sb.Append($"\t{"abc"[s]}{l}");
        sb.Append('\n');
        double ms(long t) => t * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        for (int i = 0; i < _jobs.Count; i++)
        {
            var r = _m4[i]; if (r == null) continue;
            var (m, f) = _jobs[i];
            var jt = JobTimes != null && i < JobTimes.Length ? JobTimes[i].Ticks : 0;
            string ns = (m.OwningType is MetadataType mty ? mty.GetNamespace() : "");
            sb.Append(i).Append('\t').Append(f.Variant is Il2Native.IL.Memory.Variant v ? v.Suffix : "").Append('\t')
              .Append(Clean(m.ToString())).Append('\t').Append(Clean(m.GetTypicalMethodDefinition().ToString())).Append('\t').Append(Clean(M4ClassKey(m))).Append('\t')
              .Append(Clean(string.Join(",", M4Ts(m.OwningType.Instantiation).Select(t => t.ToString())))).Append('\t').Append(Clean(string.Join(",", M4Ts(m.Instantiation).Select(t => t.ToString())))).Append('\t').Append(ns).Append('\t')
              .Append(r.IlSize).Append('\t').Append(r.HNodes).Append('\t').Append(r.HBlocks).Append('\t').Append(r.HInl).Append('\t')
              .Append(r.LNodes).Append('\t').Append(r.LBlocks).Append('\t').Append(r.LCalls).Append('\t').Append(r.LScopes).Append('\t').Append(r.LRc).Append('\t')
              .Append(r.PNodes).Append('\t').Append(r.PBlocks).Append('\t').Append(r.PCalls).Append('\t').Append(r.PRc).Append('\t')
              .Append(r.Status).Append('\t').Append(ms(jt).ToString("F4")).Append('\t').Append(ms(r.Shape).ToString("F4")).Append('\t').Append(ms(r.Plan).ToString("F4")).Append('\t').Append(ms(r.Code).ToString("F4")).Append('\t').Append(ms(f.LowerTicks).ToString("F4"));
            for (int s = 0; s < 3 * M4L; s++) sb.Append('\t').Append(r.H[s].ToString("x16"));
            sb.Append('\n');
        }
        System.IO.File.WriteAllText(System.IO.Path.Combine(M4Dir, "jobs.tsv"), sb.ToString());
        // (every slot, run or not)
        var sl = new StringBuilder("slot\tvariant\tran\tlowered\tmethod\n");
        for (int i = 0; i < _jobs.Count; i++)
        {
            var (m, f) = _jobs[i];
            sl.Append(i).Append('\t').Append(f.Variant is Il2Native.IL.Memory.Variant v ? v.Suffix : "").Append('\t').Append(_jobRan != null && _jobRan[i] ? 1 : 0).Append('\t').Append(f.LowerTicks > 0 ? 1 : 0).Append('\t').Append(Clean(m.ToString())).Append('\n');
        }
        System.IO.File.WriteAllText(System.IO.Path.Combine(M4Dir, "slots.tsv"), sl.ToString());
        static string Clean(string? s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ');
    }

    /// <summary>The engine's method nodes: each one's state and whether it is a job (written by CompileClosed).</summary>
    internal void M4Engine(Il2Native.IL.Reach.Dataflow.Result r, Il2Native.IL.Reach.Dataflow.MethodSource src)
    {
        if (M4Dir == null) return;
        var jobOf = new Dictionary<MethodDesc, int>();
        for (int i = 0; i < _jobs.Count; i++) if (_jobs[i].F.Variant == null) jobOf.TryAdd(_jobs[i].M, i);
        var sb = new StringBuilder("method\tdef\tclasskey\tns\tlive\tevals\tevalms\treason\tjob\tran\tlowered\tfn\n");
        foreach (var n in r.Nodes)
        {
            if (n is not Il2Native.IL.Reach.Dataflow.MethodNode mn) continue;
            var m = mn.Method;
            bool live = r.IsLive(mn);
            int ev = src.EvaluationsOf.GetValueOrDefault(m);
            long et = Il2Native.IL.Reach.Dataflow.MethodSource.M4Ticks.GetValueOrDefault(m);
            string reason = Il2Native.IL.Reach.Dataflow.MethodSource.M4Reason.GetValueOrDefault(m) ?? "";
            int job = jobOf.TryGetValue(m, out int j) ? j : -1;
            string fn = _functions.TryGetValue(m, out var f) ? (f.IsImport ? "import" : f.ForwardTo != null ? "fwd" : f.JobSlot >= 0 ? "job" : f.Body == null ? "nobody" : "made") : "none";
            string ns = (m.OwningType is MetadataType mty ? mty.GetNamespace() : "");
            sb.Append(Clean(m.ToString())).Append('\t').Append(Clean(m.GetTypicalMethodDefinition().ToString())).Append('\t').Append(Clean(M4ClassKey(m))).Append('\t').Append(ns).Append('\t')
              .Append(live ? 1 : 0).Append('\t').Append(ev).Append('\t').Append((et * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F4")).Append('\t').Append(reason).Append('\t')
              .Append(job).Append('\t').Append(job >= 0 && _jobRan != null && _jobRan[job] ? 1 : 0).Append('\t').Append(job >= 0 && _jobs[job].F.LowerTicks > 0 ? 1 : 0).Append('\t').Append(fn).Append('\n');
        }
        System.IO.File.WriteAllText(System.IO.Path.Combine(M4Dir, "engine.tsv"), sb.ToString());
        static string Clean(string? s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ');
    }
}
