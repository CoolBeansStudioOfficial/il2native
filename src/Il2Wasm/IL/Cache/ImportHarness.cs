#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Lower;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Cache;

/// <summary>Shift 1 piece 5's proof that import is thread-safe before shift 6's engine calls it on several threads
/// (docs/design/SHIFT-1.md 3.4, 4.6): after a compile, every method the solution holds is imported again through the
/// compiler's own reach entry (IReachHost.Import: the IL, the importer, the constant propagation, the import with its
/// facts, the summary and its edges), once serially and then in batches through <see cref="ParallelImportExecutor"/>,
/// and each method's result is compared as text (the body's dump, the summary and the import facts by reflection over
/// every field). The compile's own import cache is set aside while it runs (its read log is one field shared by every
/// import: a per-import log is shift 6's, SHIFT-6.md 3.7).</summary>
public static class ImportHarness
{
    public sealed record Result(int Methods, int Workers, double SerialMs, double ParallelMs, IReadOnlyList<string> Differences);

    /// <summary>Compiles with <paramref name="compile"/>, keeping the compiler of the encoded round and the methods it lowered
    /// (FunctionLowering.Observer), then checks their imports.</summary>
    public static Result Check(Func<byte[]> compile, int workers, int repeats = 1)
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
            SerialImportExecutor.Instance.Run(Enumerable.Range(0, methods.Length).ToArray(), i => serial[i] = Text(host.Import(methods[i])));
            double serialMs = sw.Elapsed.TotalMilliseconds;
            var diffs = new List<string>();
            double parMs = 0;
            using var ex = new ParallelImportExecutor(workers);
            for (int r = 0; r < repeats; r++)
            {
                var par = new string?[methods.Length];
                sw.Restart();
                ex.Run(Enumerable.Range(0, methods.Length).ToArray(), i => par[i] = Text(host.Import(methods[i])));
                parMs = r == 0 ? sw.Elapsed.TotalMilliseconds : Math.Min(parMs, sw.Elapsed.TotalMilliseconds);
                for (int i = 0; i < methods.Length; i++)
                    if (par[i] != serial[i]) diffs.Add($"{methods[i]}: {FirstDifference(serial[i], par[i])}");
            }
            return new Result(methods.Length, ex.WorkerCount, serialMs, parMs, diffs);
        }
        finally { c.Facts.Cache = keep; }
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
            .Append(" at ").Append(string.Join(" < ", (u.Error.SourceException.StackTrace ?? "").Split('\n').Take(6).Select(l => l.Trim()))).Append('\n');
        if (u.Body != null) sb.Append(u.Body.Dump()).Append('\n');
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
            return s_fields[t] = all.OrderBy(x => x.DeclaringType!.FullName, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
        }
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
