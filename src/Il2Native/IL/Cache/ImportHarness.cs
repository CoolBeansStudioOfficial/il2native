#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using Il2Native.IL.Ir;
using Il2Native.IL.Lower;
using Il2Native.IL.Memory;
using Internal.TypeSystem;

namespace Il2Native.IL.Cache;

/// <summary>Shift 1 piece 5's proof that import is thread-safe before shift 6's engine calls it on several threads
/// (docs/design/SHIFT-1.md 3.4, 4.6): after a compile, every method the solution holds is imported again through the
/// compiler's own reach entry (IReachHost.Import: the IL, the importer, the constant propagation, the import with its
/// facts, the summary and its edges), once serially and then in batches through <see cref="ParallelImportExecutor"/>,
/// and each method's result is compared as text (the body's dump, the summary and the import facts by reflection over
/// every field). The compile's own import cache is set aside while it runs (its read log is one field shared by every
/// import: a per-import log is shift 6's, SHIFT-6.md 3.7).</summary>
public static class ImportHarness
{
    public sealed record Result(int Methods, int Workers, double SerialMs, double ParallelMs, IReadOnlyList<string> Differences)
    {
        /// <summary>The longest single import of the parallel run (a batch takes at least that long).</summary>
        public string Longest { get; init; } = "";
    }

    /// <summary>Compiles with <paramref name="compile"/>, keeping the compiler of the encoded round and the methods it lowered
    /// (FunctionLowering.Observer), then checks their imports.</summary>
    public static Result Check(Func<byte[]> compile, int workers, int repeats = 1, Action<MethodDesc[]>? lowered = null)
    {
        IlCompiler? last = null;
        var methods = new List<MethodDesc>();
        var seen = new HashSet<MethodDesc>();
        FunctionLowering.Observer = (c, m) =>
        {
            if (c != last) { last = c; methods.Clear(); seen.Clear(); }
            if (seen.Add(m)) methods.Add(m);
        };
        try { compile(); }
        finally { FunctionLowering.Observer = null; }
        if (last == null) throw new InvalidOperationException("nothing was lowered");
        lowered?.Invoke(methods.ToArray());
        return Check(last, methods.ToArray(), workers, repeats);
    }

    public static Result Check(IlCompiler c, MethodDesc[] methods, int workers, int repeats)
    {
        var host = (IReachHost)c;
        var keep = c.Facts.Cache;
        c.Facts.Cache = null;
        try
        {
            var serial = new string?[methods.Length];
            var sw = Stopwatch.StartNew();
            SerialImportExecutor.Instance.Run(Indices(methods.Length), i => serial[i] = Text(host.Import(methods[i])));
            double serialMs = sw.Elapsed.TotalMilliseconds;
            var diffs = new List<string>();
            double parMs = 0;
            using var ex = new ParallelImportExecutor(workers);
            for (int r = 0; r < repeats; r++)
            {
                var par = new string?[methods.Length];
                sw.Restart();
                ex.Run(Indices(methods.Length), i => par[i] = Text(host.Import(methods[i])));
                parMs = r == 0 ? sw.Elapsed.TotalMilliseconds : Math.Min(parMs, sw.Elapsed.TotalMilliseconds);
                for (int i = 0; i < methods.Length; i++)
                    if (par[i] != serial[i]) diffs.Add($"{methods[i]}: {FirstDifference(serial[i], par[i])}");
            }
            return new Result(methods.Length, ex.WorkerCount, serialMs, parMs, diffs);
        }
        finally { c.Facts.Cache = keep; }
    }

    /// <summary>The cold pass: the methods mapped into two fresh compilers of the same inputs (fresh type systems, so nothing
    /// is loaded, resolved, substituted or evaluated yet), imported with no facts (a first round's imports), in one
    /// through the executor first and in the other serially; the two results compared. This is the state shift 6's
    /// engine starts its first batch in, and the one in which lazy loading (IlContext.Load, Substitutions.Load) and
    /// the PureCalls memo are filled by whichever thread comes first. Methods the mapper cannot name in another context
    /// (compiler-made methods) are skipped and counted.</summary>
    public static (Result Result, int Skipped) CheckCold(MethodDesc[] methods, Func<IlCompiler> fresh, int workers)
    {
        var cp = fresh(); var cs = fresh();
        var mp = new List<MethodDesc>(); var ms = new List<MethodDesc>();
        int skipped = 0;
        foreach (var m in methods)
        {
            var a = Map(m, cp.Context); var b = Map(m, cs.Context);
            if (a == null || b == null) { skipped++; continue; }
            mp.Add(a); ms.Add(b);
        }
        var hp = (IReachHost)cp; var hs = (IReachHost)cs;
        var par = new string?[mp.Count]; var ser = new string?[ms.Count];
        var sw = Stopwatch.StartNew();
        var itemMs = new double[mp.Count];
        using (var ex = new ParallelImportExecutor(workers))
            ex.Run(Indices(mp.Count), i => { var t = Stopwatch.StartNew(); par[i] = Text(hp.Import(mp[i])); itemMs[i] = t.Elapsed.TotalMilliseconds; });
        double parMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        SerialImportExecutor.Instance.Run(Indices(ms.Count), i => ser[i] = Text(hs.Import(ms[i])));
        double serMs = sw.Elapsed.TotalMilliseconds;
        var diffs = new List<string>();
        for (int i = 0; i < mp.Count; i++) if (par[i] != ser[i]) diffs.Add($"{ms[i]}: {FirstDifference(ser[i], par[i])}");
        int top = -1; double itemSum = 0;
        for (int i = 0; i < itemMs.Length; i++) { itemSum += itemMs[i]; if (top < 0 || itemMs[i] > itemMs[top]) top = i; }
        var longest = top < 0 ? "" : $"{itemMs[top]:F0} ms {mp[top]}; sum of items {itemSum:F0} ms";
        return (new Result(mp.Count, workers, serMs, parMs, diffs) { Longest = longest }, skipped);
    }

    /// <summary>A method of one type system named in another of the same inputs (module + token, instantiations mapped), or
    /// null for one with no metadata identity.</summary>
    static MethodDesc? Map(MethodDesc m, TypeSystemContext to)
    {
        switch (m)
        {
            case Internal.TypeSystem.Ecma.EcmaMethod em:
                return ModuleIn(em.Module, to)?.GetMethod(em.Handle);
            case InstantiatedMethod im:
                return Map(im.GetMethodDefinition(), to) is { } def && MapInst(im.Instantiation, to) is { } inst ? to.GetInstantiatedMethod(def, inst) : null;
            case MethodForInstantiatedType mt:
                return Map(mt.GetTypicalMethodDefinition(), to) is { } td && Map(mt.OwningType, to) is InstantiatedType it ? to.GetMethodForInstantiatedType(td, it) : null;
            default:
                return null;
        }
    }

    static Internal.TypeSystem.Ecma.EcmaModule? ModuleIn(Internal.TypeSystem.Ecma.EcmaModule m, TypeSystemContext to) =>
        to is Il2Native.IL.Types.IlContext ic && m.Assembly.GetName().Name is { } n ? ic.Load(n, throwIfNotFound: false) : null;

    static Instantiation? MapInst(Instantiation inst, TypeSystemContext to)
    {
        var a = new TypeDesc[inst.Length];
        for (int i = 0; i < a.Length; i++) if ((a[i] = Map(inst[i], to)!) == null) return null;
        return new Instantiation(a);
    }

    static TypeDesc? Map(TypeDesc t, TypeSystemContext to)
    {
        switch (t)
        {
            case Internal.TypeSystem.Ecma.EcmaType et: return ModuleIn(et.Module, to)?.GetType(et.Handle);
            case InstantiatedType it: return Map(it.GetTypeDefinition(), to) is MetadataType d && MapInst(it.Instantiation, to) is { } inst ? to.GetInstantiatedType(d, inst) : null;
            case ArrayType at: return Map(at.ElementType, to) is { } e ? (at.IsSzArray ? to.GetArrayType(e) : to.GetArrayType(e, at.Rank)) : null;
            case ByRefType bt: return Map(bt.ParameterType, to) is { } p ? to.GetByRefType(p) : null;
            case PointerType pt: return Map(pt.ParameterType, to) is { } q ? to.GetPointerType(q) : null;
            case CanonType: return to.CanonType;
            case UniversalCanonType: return to.UniversalCanonType;
            case SignatureTypeVariable sv: return to.GetSignatureVariable(sv.Index, false);
            case SignatureMethodVariable smv: return to.GetSignatureVariable(smv.Index, true);
            default: return null;
        }
    }

    static string FirstDifference(string? a, string? b)
    {
        a ??= "(null)"; b ??= "(null)";
        int i = 0;
        while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
        int from = Math.Max(0, a.LastIndexOf('\n', Math.Max(0, i - 1)) + 1);
        string Line(string s) { int e = s.IndexOf('\n', from); return s.Substring(Math.Min(from, s.Length), (e < 0 ? s.Length : e) - Math.Min(from, s.Length)); }
        return $"serial `{Line(a)}` vs parallel `{Line(b)}`";
    }

    /// <summary>An import's result as stable text.</summary>
    public static string? Text(ImportedMethod? u)
    {
        if (u == null) return null;
        var sb = new StringBuilder();
        sb.Append("substituted ").Append(u.Substituted).Append('\n');
        if (u.Error != null) sb.Append("error ").Append(u.ErrorBeforeImport).Append(' ').Append(u.Error.SourceException.GetType().FullName).Append(": ").Append(u.Error.SourceException.Message)
            .Append(" at ").Append(StackHead(u.Error.SourceException.StackTrace)).Append('\n');
        if (u.Body != null)
        {
            sb.Append(u.Body.Dump()).Append('\n');
            // (every node's I, which the dump shows only for constants and variables: a shared-code node's is an RdRegistry
            // index, numbered in first-registration order)
            foreach (var b in u.Body.Blocks) foreach (var n in b.Code) if (n.I != 0) sb.Append('v').Append(n.Id).Append(".I=").Append(n.I).Append(' ');
            sb.Append('\n');
        }
        sb.Append("facts ");
        Dump(sb, u.Facts, 0, new HashSet<object>(ReferenceEqualityComparer.Instance));
        sb.Append("\nsummary ");
        Dump(sb, u.Summary, 0, new HashSet<object>(ReferenceEqualityComparer.Instance));
        return sb.ToString();
    }

    static readonly Dictionary<Type, FieldInfo[]> s_fields = new();

    static FieldInfo[] Fields(Type t)
    {
        lock (s_fields)
        {
            if (s_fields.TryGetValue(t, out var f)) return f;
            var all = new List<FieldInfo>();
            for (var x = t; x != null && x != typeof(object) && x != typeof(ValueType); x = x.BaseType)
                all.AddRange(x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            // (by declaring type, then name: a type's fields have distinct names, so the order is total)
            all.Sort(static (a, b) => string.CompareOrdinal(a.DeclaringType!.FullName, b.DeclaringType!.FullName) is var c && c != 0 ? c : string.CompareOrdinal(a.Name, b.Name));
            return s_fields[t] = all.ToArray();
        }
    }

    /// <summary>0 to n - 1 (a loop, not LINQ: LinqChecks).</summary>
    static int[] Indices(int n)
    {
        var r = new int[n];
        for (int i = 0; i < n; i++) r[i] = i;
        return r;
    }

    /// <summary>A stack trace's first six lines, trimmed, joined by " &lt; ".</summary>
    static string StackHead(string? trace)
    {
        var lines = (trace ?? "").Split('\n');
        var sb = new StringBuilder();
        for (int i = 0; i < lines.Length && i < 6; i++) { if (i > 0) sb.Append(" < "); sb.Append(lines[i].Trim()); }
        return sb.ToString();
    }

    static void Dump(StringBuilder sb, object? o, int depth, HashSet<object> seen)
    {
        switch (o)
        {
            case null: sb.Append("null"); return;
            case string s: sb.Append('"').Append(s).Append('"'); return;
            case Node n: sb.Append('v').Append(n.Id); return;
            case Block b: sb.Append('b').Append(b.Id); return;
            case TypeSystemEntity e: sb.Append(e.ToString()); return;
            case Delegate: sb.Append("fn"); return;
            case Type t: sb.Append(t.FullName); return;
        }
        var type = o.GetType();
        if (type.IsPrimitive || type.IsEnum || o is decimal) { sb.Append(Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture)); return; }
        if (depth > 12) { sb.Append('…'); return; }
        if (!type.IsValueType && !seen.Add(o)) { sb.Append("@seen"); return; }
        if (o is IEnumerable en)
        {
            sb.Append('[');
            bool first = true;
            foreach (var item in en) { if (!first) sb.Append(", "); first = false; Dump(sb, item, depth + 1, seen); }
            sb.Append(']');
            return;
        }
        sb.Append(type.Name).Append('{');
        foreach (var f in Fields(type))
        {
            sb.Append(f.Name).Append('=');
            Dump(sb, f.GetValue(o), depth + 1, seen);
            sb.Append(' ');
        }
        sb.Append('}');
    }
}
